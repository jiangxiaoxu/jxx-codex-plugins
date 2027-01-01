#!/usr/bin/env python3
"""Delete archived local root threads through the official Codex CLI."""

import argparse
from contextlib import closing
from dataclasses import dataclass
from datetime import datetime
import heapq
import io
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tomllib
import uuid


def is_subagent(source, thread_source):
    if thread_source == 'subagent':
        return True
    parsed = json.loads(source) if source.startswith(('{', '"')) else source
    return parsed == 'subagent' or (isinstance(parsed, dict) and 'subagent' in parsed)


def root_threads(connection, archived):
    children = {
        row[0] for row in connection.execute(
            "SELECT child_thread_id FROM thread_spawn_edges"
        )
    }
    roots = []
    for thread_id, source, thread_source in connection.execute(
        "SELECT id, source, thread_source FROM threads WHERE archived = ? ORDER BY id",
        (int(archived),),
    ):
        if thread_id in children or is_subagent(source, thread_source):
            continue
        roots.append(str(uuid.UUID(thread_id)))
    return roots


def archived_targets(connection, identifiers):
    targets = {str(identifier) for identifier in identifiers}
    for target in sorted(targets):
        row = connection.execute('SELECT archived FROM threads WHERE id = ?', (target,)).fetchone()
        if not row or not row[0]:
            raise RuntimeError(f'Selected thread must exist and be archived: {target}')
    roots = [root for root in root_threads(connection, True) if root in targets]
    if len(roots) != len(targets):
        # An explicitly selected root may already cover a child. Never add its parent implicitly.
        uncovered = targets.difference(deletion_groups(roots, connection))
        if uncovered:
            raise RuntimeError('Cannot delete a subagent without its selected archived root: ' +
                               ', '.join(sorted(uncovered)))
    return roots


def rollout_id_from_name(name):
    if name.endswith('.zst'):
        name = name[:-4]
    if not name.startswith('rollout-') or not name.endswith('.jsonl'):
        return None
    core = name[8:-6]
    try:
        datetime.strptime(core[:19], '%Y-%m-%dT%H-%M-%S')
        if core[19:20] != '-':
            return None
        ids = core[20:].split('_')
        if len(ids) not in (1, 2):
            return None
        for identifier in ids:
            uuid.UUID(identifier)
        return str(uuid.UUID(ids[-1]))
    except ValueError:
        return None


def rollout_metadata(path):
    if path.name.endswith('.zst'):
        try:
            import zstandard
        except ImportError as error:
            raise RuntimeError('Compressed rollouts require the Python zstandard package') from error
        try:
            with path.open('rb') as compressed:
                with zstandard.ZstdDecompressor().stream_reader(compressed) as reader:
                    with io.TextIOWrapper(reader, encoding='utf-8') as lines:
                        return session_metadata(lines)
        except (OSError, UnicodeError, zstandard.ZstdError):
            return None
    try:
        with path.open(encoding='utf-8') as lines:
            return session_metadata(lines)
    except (OSError, UnicodeError):
        return None


def session_metadata(lines):
    for line in lines:
        try:
            item = json.loads(line)
            if not isinstance(item, dict):
                continue
            if item.get('type') in ('response_item', 'inter_agent_communication'):
                return None
            if item.get('type') != 'session_meta':
                continue
            payload = item['payload']
            thread_id = str(uuid.UUID(payload['id']))
            base = payload.get('history_base')
            base_id = str(uuid.UUID(base['thread_id'])) if base else None
            attached_parent = payload.get('forked_from_id') if payload.get('attached_thread') is True else None
            attached_parent = str(uuid.UUID(attached_parent)) if attached_parent else None
            return thread_id, base_id, attached_parent
        except (ValueError, KeyError, TypeError, AttributeError):
            continue
    return None


def deletion_groups(ids, connection):
    children = {}
    for parent, child in connection.execute(
        'SELECT parent_thread_id, child_thread_id FROM thread_spawn_edges'
    ):
        children.setdefault(parent, []).append(child)
    subtrees = {}
    for root in ids:
        members = set()
        pending = [root]
        while pending:
            thread = pending.pop()
            if thread in members:
                continue
            members.add(thread)
            pending.extend(children.get(thread, []))
        subtrees[root] = members
    nested = {target for root, members in subtrees.items()
              for target in ids if target != root and target in members}
    group = {thread: root for root, members in subtrees.items()
             if root not in nested for thread in members}
    return group


def scan_rollouts(codex_home):
    # history_base refers to immutable rollout IDs, not logical forked_from_id.
    rollouts = {}
    for directory in ('sessions', 'archived_sessions'):
        for path in (codex_home / directory).rglob('rollout-*.jsonl*'):
            rollout_id = rollout_id_from_name(path.name)
            if rollout_id is None or rollout_id in rollouts:
                continue
            metadata = rollout_metadata(path)
            if metadata:
                rollouts[rollout_id] = metadata
    return rollouts


def thread_references(connection, codex_home):
    """Yield (referrer, target, kind), resolving history_base by immutable rollout ID."""
    rollouts = scan_rollouts(codex_home)
    for thread_id, base_id, attached_parent in rollouts.values():
        if base_id in rollouts:
            yield thread_id, rollouts[base_id][0], '外部历史引用'
        if attached_parent:
            yield thread_id, attached_parent, 'attached chat'
    # Codex also checks saved attachments whose rollout no longer exists.
    for child, parent in connection.execute(
        'SELECT id, attached_thread_parent_id FROM threads WHERE attached_thread_parent_id IS NOT NULL'
    ):
        yield child, parent, 'attached chat'


@dataclass
class DeletionPlan:
    ordered: list[str]
    members: dict[str, set[str]]
    # A referrer's deletion must finish before its referenced groups may be deleted.
    dependents: dict[str, set[str]]
    blocked: dict[str, set[str]]

    def retain_dependencies(self, roots):
        """A retained referrer also protects every group it still depends on."""
        pending = sorted(roots)
        while pending:
            source = pending.pop()
            for target in sorted(self.dependents[source]):
                if target not in self.blocked:
                    self.blocked[target] = {f'保留组 {source} 仍引用该组'}
                    pending.append(target)

    def report_if_skipped(self, root):
        if root not in self.blocked:
            return False
        reason = ', '.join(sorted(self.blocked[root]))
        print(f'SKIPPED {root}: {reason}', file=sys.stderr, flush=True)
        return True


def deletion_plan(ids, connection, codex_home, protected_ids):
    group = deletion_groups(ids, connection)
    protected_groups = {group[thread_id] for thread_id in protected_ids if thread_id in group}
    ids = [thread_id for thread_id in ids
           if group.get(thread_id) == thread_id and thread_id not in protected_groups]
    if not ids:
        return DeletionPlan([], {}, {}, {})

    members = {root: set() for root in ids}
    for member, root in group.items():
        if root in members:
            members[root].add(member)
    dependencies = {root: set() for root in ids}
    blocked = {}
    for thread_id, target, relation in thread_references(connection, codex_home):
        referenced_group = group.get(target)
        if referenced_group not in dependencies:
            continue
        referring_group = group.get(thread_id)
        if referring_group not in dependencies:
            blocked.setdefault(referenced_group, set()).add(f'{relation} {thread_id} -> {target}')
        elif referring_group != referenced_group:
            dependencies[referenced_group].add(referring_group)
    dependents = {root: set() for root in ids}
    for root, prerequisites in dependencies.items():
        for prerequisite in prerequisites:
            dependents[prerequisite].add(root)
    ready = [root for root in ids if not dependencies[root]]
    heapq.heapify(ready)
    ordered = []
    while ready:
        root = heapq.heappop(ready)
        ordered.append(root)
        for dependent in dependents[root]:
            dependencies[dependent].remove(root)
            if not dependencies[dependent]:
                heapq.heappush(ready, dependent)
    # Any unresolved cycle is left to the CLI's authoritative reference check.
    ordered.extend(root for root in ids if dependencies[root])
    plan = DeletionPlan(ordered, members, dependents, blocked)
    plan.retain_dependencies(blocked)
    return plan


def reference_diagnostics(thread_id, database, codex_home):
    try:
        with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
            group = deletion_groups([thread_id], connection)
            blockers = {}
            for referring_thread, target, relation in thread_references(connection, codex_home):
                if target in group and referring_thread not in group:
                    blockers.setdefault((referring_thread, relation), set()).add(target)
            diagnostics = []
            for blocker, relation in sorted(blockers):
                row = connection.execute(
                    "SELECT archived, COALESCE(NULLIF(name, ''), title), thread_source, source "
                    'FROM threads WHERE id = ?',
                    (blocker,),
                ).fetchone()
                if row:
                    archived, title, thread_source, source = row
                    status = '已归档' if archived else '未归档'
                    has_parent = connection.execute(
                        'SELECT 1 FROM thread_spawn_edges WHERE child_thread_id = ?',
                        (blocker,),
                    ).fetchone()
                    kind = '子代理线程' if has_parent or is_subagent(source, thread_source) else '主线程'
                    details = f'{status}{kind}, 标题={json.dumps(title or "", ensure_ascii=False)}'
                else:
                    details = '状态未知, 数据库中无该线程记录'
                targets = ', '.join(sorted(blockers[(blocker, relation)]))
                diagnostics.append(
                    f'  检测到{relation}: {blocker}, {details}; 阻塞待删除线程 {targets}.'
                )
            return diagnostics
    except (OSError, ValueError, RuntimeError, sqlite3.Error) as error:
        return [f'  无法读取历史引用诊断: {error}']


def state_database(sqlite_home):
    # codex-rs/state/src/sqlite.rs: STATE_DB_FILENAME = "state_5.sqlite".
    path = sqlite_home / 'state_5.sqlite'
    if not path.is_file():
        raise RuntimeError(f'State database not found: {path}')
    return path


def sqlite_directory(codex_home, override):
    if override:
        return override.expanduser().resolve()
    config_path = codex_home / 'config.toml'
    config = tomllib.loads(config_path.read_text(encoding='utf-8')) if config_path.exists() else {}
    configured = config.get('sqlite_home')
    if configured:
        path = Path(configured).expanduser()
        return (path if path.is_absolute() else codex_home / path).resolve()
    environment_path = os.environ.get('CODEX_SQLITE_HOME', '').strip()
    return Path(environment_path).expanduser().resolve() if environment_path else codex_home


def codex_command():
    if os.name == 'nt':
        executable = shutil.which('codex.exe')
        if executable:
            return [executable]
        script = next((str(Path(directory) / 'codex.ps1')
                       for directory in os.get_exec_path()
                       if (Path(directory) / 'codex.ps1').is_file()), None)
        powershell = shutil.which('pwsh') or shutil.which('powershell')
        if script and powershell:
            return [powershell, '-NoLogo', '-NoProfile', '-File', script]
        raise RuntimeError('codex.exe or codex.ps1 with PowerShell is required on PATH')
    executable = shutil.which('codex')
    if not executable:
        raise RuntimeError('codex is not on PATH')
    return [executable]


def archived_group_unchanged(database, root, expected_members):
    # Read the root and descendants in one snapshot, releasing it before the CLI runs.
    with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
        connection.execute('BEGIN')
        row = connection.execute(
            'SELECT source, thread_source FROM threads WHERE id = ? AND archived = 1 '
            'AND NOT EXISTS (SELECT 1 FROM thread_spawn_edges WHERE child_thread_id = threads.id)',
            (root,),
        ).fetchone()
        if not row or is_subagent(*row):
            return False
        members = connection.execute('''
            WITH RECURSIVE subtree(id) AS (
                SELECT ?
                UNION
                SELECT child_thread_id FROM thread_spawn_edges
                JOIN subtree ON parent_thread_id = subtree.id
            )
            SELECT id FROM subtree
        ''', (root,))
        return {member for (member,) in members} == expected_members


def delete_roots(plan, command, environment, database, codex_home):
    failures = 0
    total = len(plan.ordered)
    next_progress = 5
    for processed, thread_id in enumerate(plan.ordered, start=1):
        try:
            if thread_id not in plan.blocked and not archived_group_unchanged(
                    database, thread_id, plan.members[thread_id]):
                plan.blocked[thread_id] = {'已归档主线程状态或子代理范围已变化'}
                plan.retain_dependencies([thread_id])
            if plan.report_if_skipped(thread_id):
                continue
            result = subprocess.run(
                [*command, 'delete', '--force', thread_id],
                env=environment, stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                text=True, encoding='utf-8', errors='replace',
                check=False,
            )
            if result.returncode != 0:
                reason = '\n'.join(
                    part.strip() for part in (result.stderr, result.stdout) if part.strip()
                ) or 'CLI returned no diagnostic output'
                print(f'FAILED {thread_id} (exit {result.returncode}): {reason}',
                      file=sys.stderr, flush=True)
                for detail in reference_diagnostics(thread_id, database, codex_home):
                    print(detail, file=sys.stderr, flush=True)
                failures += 1
                plan.retain_dependencies([thread_id])
        except (OSError, ValueError, sqlite3.Error) as error:
            print(f'FAILED {thread_id}: {error}', file=sys.stderr, flush=True)
            failures += 1
            plan.retain_dependencies([thread_id])
        finally:
            if processed * 100 >= total * next_progress:
                print(f'已处理 {processed}/{total} ({processed / total:.1%}).', flush=True)
                next_progress = (processed * 100 // (total * 5) + 1) * 5
    return failures


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--codex-home', type=Path,
                        default=Path(os.environ.get('CODEX_HOME', Path.home() / '.codex')))
    parser.add_argument('--dry-run', action='store_true',
                        help='Print eligible root UUIDs to stdout and skipped groups to stderr')
    parser.add_argument('--sqlite-home', type=Path,
                        help='SQLite directory; overrides user config and CODEX_SQLITE_HOME')
    parser.add_argument('--thread-id', type=uuid.UUID, action='append', default=[],
                        help='Only process this archived root thread; repeat for multiple targets')
    parser.add_argument('--exclude-thread-id', type=uuid.UUID, action='append', default=[],
                        help='Preserve this thread and any deletion group containing it; repeat as needed')
    args = parser.parse_args()
    try:
        codex_home = args.codex_home.expanduser().resolve()
        sqlite_home = sqlite_directory(codex_home, args.sqlite_home)
        database = state_database(sqlite_home)
        protected_ids = {str(identifier) for identifier in args.exclude_thread_id}
        current_thread = os.environ.get('CODEX_THREAD_ID', '').strip()
        if not current_thread:
            raise RuntimeError('CODEX_THREAD_ID is required; run this skill in the current Codex thread')
        protected_ids.add(str(uuid.UUID(current_thread)))
        with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
            ids = archived_targets(connection, args.thread_id) if args.thread_id else root_threads(connection, True)
            plan = deletion_plan(ids, connection, codex_home, protected_ids)
        if args.dry_run or len(plan.blocked) == len(plan.ordered):
            for thread_id in plan.ordered:
                if not plan.report_if_skipped(thread_id):
                    print(thread_id)
            return 0
        command = [*codex_command(), '-c',
                   'sqlite_home=' + json.dumps(str(sqlite_home), ensure_ascii=False)]
        environment = dict(os.environ, CODEX_HOME=str(codex_home))
        return 1 if delete_roots(plan, command, environment, database, codex_home) else 0
    except (OSError, ValueError, sqlite3.Error, RuntimeError) as error:
        print(f'FAILED setup: {error}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8', errors='backslashreplace')
    sys.stderr.reconfigure(encoding='utf-8', errors='backslashreplace')
    sys.exit(main())
