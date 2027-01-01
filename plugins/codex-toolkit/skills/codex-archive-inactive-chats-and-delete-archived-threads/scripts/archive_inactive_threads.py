#!/usr/bin/env python3
"""Preview inactive Codex root threads, then archive an explicitly selected snapshot."""

import argparse
from contextlib import closing
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time
import uuid

from delete_archived_threads import codex_command, deletion_groups, root_threads
from delete_archived_threads import sqlite_directory, state_database


def preview(args, current_thread):
    if args.days <= 0:
        raise ValueError('--days must be a positive integer')
    codex_home = args.codex_home.expanduser().resolve()
    sqlite_home = sqlite_directory(codex_home, args.sqlite_home)
    database = state_database(sqlite_home)
    now_ms = int(time.time() * 1000)
    cutoff_ms = now_ms - args.days * 86_400_000
    candidates = []
    with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
        roots = root_threads(connection, False)
        groups = deletion_groups(roots, connection)
        rows = {row[0]: row for row in connection.execute(
            "SELECT id, COALESCE(NULLIF(name, ''), title), cwd, recency_at_ms, "
            'attached_thread_parent_id FROM threads'
        )}
        for root in roots:
            row = rows[root]
            if row[4] is not None:
                continue
            members = {member for member, owner in groups.items() if owner == root}
            if current_thread in members:
                continue
            if any(member not in rows or rows[member][3] <= 0 for member in members):
                continue
            activity = {member: rows[member][3] for member in sorted(members)}
            latest = max(activity.values())
            if latest >= cutoff_ms:
                continue
            candidates.append(dict(
                id=root, title=row[1] or '[无标题]', cwd=row[2],
                latest_interaction_ms=latest, members=activity,
            ))
    candidates.sort(key=lambda item: (item['cwd'].casefold(), item['latest_interaction_ms'], item['id']))
    plan = dict(
        version=1, codex_home=str(codex_home), sqlite_home=str(sqlite_home),
        created_at_ms=now_ms, cutoff_ms=cutoff_ms, days=args.days, threads=candidates,
    )
    args.output.write_text(json.dumps(plan, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'候选 {len(candidates)} 个主线程, 闲置超过 {args.days} 天. 计划: {args.output.resolve()}')
    for index, item in enumerate(candidates, 1):
        last = datetime.fromtimestamp(item['latest_interaction_ms'] / 1000, timezone.utc).isoformat()
        print(f"{index}. {json.dumps(item['title'], ensure_ascii=False)} | "
              f"cwd={json.dumps(item['cwd'], ensure_ascii=False)} | last_interaction={last} | "
              f"subagents={len(item['members']) - 1} | UUID={item['id']}")
    return 0


def archive_plan(args, current_thread):
    plan = json.loads(args.plan.read_text(encoding='utf-8-sig'))
    if plan['version'] != 1:
        raise ValueError('Unsupported archive plan version')
    selected = {str(identifier) for identifier in args.thread_id}
    candidates = {item['id']: item for item in plan['threads']}
    if selected - candidates.keys():
        raise ValueError('Selected UUIDs must belong to the reviewed preview: ' +
                         ', '.join(sorted(selected - candidates.keys())))
    codex_home = Path(plan['codex_home']).expanduser().resolve()
    sqlite_home = Path(plan['sqlite_home']).expanduser().resolve()
    database = state_database(sqlite_home)
    command = [*codex_command(), '-c',
               'sqlite_home=' + json.dumps(str(sqlite_home), ensure_ascii=False)]
    environment = dict(os.environ, CODEX_HOME=str(codex_home))
    archived = skipped = failures = 0
    for item in plan['threads']:
        root = item['id']
        if root not in selected:
            continue
        with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
            members = set(deletion_groups([root], connection))
            rows = {member: connection.execute(
                'SELECT archived, recency_at_ms FROM threads WHERE id = ?', (member,)
            ).fetchone() for member in members}
        reason = None
        if current_thread in members:
            reason = '包含当前线程'
        elif not rows.get(root) or rows[root][0]:
            reason = '线程已不存在或已归档'
        elif members != set(item['members']):
            reason = '子代理范围已变化, 需要重新预览'
        elif any(not row or row[1] != item['members'][member]
                 or row[1] <= 0 or row[1] >= plan['cutoff_ms']
                 for member, row in rows.items()):
            reason = '交互时间已变化或不再满足闲置期限'
        if reason:
            print(f'SKIPPED {root}: {reason}.', flush=True)
            skipped += 1
            continue
        try:
            result = subprocess.run(
                [*command, 'archive', root], env=environment, stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                text=True, encoding='utf-8', errors='replace', check=False,
            )
            if result.returncode:
                reason = '\n'.join(part.strip() for part in (result.stderr, result.stdout) if part.strip())
                print(f'FAILED {root} (exit {result.returncode}): {reason or "CLI returned no diagnostic output"}',
                      file=sys.stderr, flush=True)
                failures += 1
                continue
            with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True)) as connection:
                incomplete = [member for member in members if (row := connection.execute(
                    'SELECT archived FROM threads WHERE id = ?', (member,)
                ).fetchone()) and not row[0]]
            if incomplete:
                print(f'FAILED {root}: CLI returned success but members remain unarchived: ' +
                      ', '.join(sorted(incomplete)), file=sys.stderr, flush=True)
                failures += 1
            else:
                archived += 1
        except OSError as error:
            print(f'FAILED {root}: {error}', file=sys.stderr, flush=True)
            failures += 1
    print(f'归档 {archived} 组, 跳过 {skipped} 组, 失败 {failures} 组.', flush=True)
    return 1 if failures else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='action', required=True)
    inspect = commands.add_parser('preview', help='Read-only preview; never archives threads')
    inspect.add_argument('--days', type=int, default=14)
    inspect.add_argument('--output', type=Path, required=True, help='Save the reviewed snapshot as JSON')
    inspect.add_argument('--codex-home', type=Path,
                         default=Path(os.environ.get('CODEX_HOME', Path.home() / '.codex')))
    inspect.add_argument('--sqlite-home', type=Path)
    apply = commands.add_parser('archive', help='Archive only explicitly approved UUIDs from a preview')
    apply.add_argument('--plan', type=Path, required=True)
    apply.add_argument('--thread-id', type=uuid.UUID, action='append', required=True,
                       help='Approved root UUID; repeat for the remaining reviewed items')
    args = parser.parse_args()
    try:
        current = os.environ.get('CODEX_THREAD_ID', '').strip()
        if not current:
            raise RuntimeError('CODEX_THREAD_ID is required; run this skill in the current Codex thread')
        current = str(uuid.UUID(current))
        return preview(args, current) if args.action == 'preview' else archive_plan(args, current)
    except (OSError, ValueError, KeyError, TypeError, sqlite3.Error, RuntimeError) as error:
        print(f'FAILED setup: {error}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8', errors='backslashreplace')
    sys.stderr.reconfigure(encoding='utf-8', errors='backslashreplace')
    sys.exit(main())
