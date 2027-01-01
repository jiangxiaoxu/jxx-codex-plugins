"""Exercise maintenance commands against isolated state and a simulated CLI."""

from contextlib import redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

SCRIPTS = (Path(__file__).resolve().parents[1] / 'skills' /
           'codex-archive-inactive-chats-and-delete-archived-threads' / 'scripts')
sys.path.insert(0, str(SCRIPTS))
try:
    import delete_archived_threads as delete
    import archive_inactive_threads as archive
finally:
    sys.path.pop(0)

NOW = 1_800_000_000_000
DAY = 86_400_000


def identifier(number):
    return str(uuid.UUID(int=number))


class MaintenanceCommands(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='codex 测试 ')
        self.addCleanup(self.temporary.cleanup)
        self.home = Path(self.temporary.name)
        self.environment = {key: value for key, value in os.environ.items()
                            if not key.startswith('CODEX_')}
        self.environment.update(CODEX_HOME=str(self.home), PATH=str(self.home))
        self.database = self.home / 'state_5.sqlite'
        self.connection = sqlite3.connect(self.database)
        self.addCleanup(self.connection.close)
        self.connection.executescript('''
            CREATE TABLE threads (
                id TEXT PRIMARY KEY, source TEXT, thread_source TEXT,
                archived INTEGER, name TEXT DEFAULT '', title TEXT, cwd TEXT,
                recency_at_ms INTEGER, attached_thread_parent_id TEXT
            );
            CREATE TABLE thread_spawn_edges (parent_thread_id TEXT, child_thread_id TEXT);
        ''')
        self.current = identifier(999)
        self.record = self.home / 'calls.jsonl'
        self.behavior = self.home / 'behavior.json'
        self.behavior.write_text('{}', encoding='utf-8')
        self.stub = self.home / 'cli.py'
        self.stub.write_text('''
import json, os, pathlib, sqlite3, sys
home = pathlib.Path(__file__).parent
args = sys.argv[1:]
assert pathlib.Path(os.environ['CODEX_HOME']) == home
assert args[0] == '-c' and args[1].startswith('sqlite_home=')
assert pathlib.Path(json.loads(args[1].removeprefix('sqlite_home='))) == home
with (home / 'calls.jsonl').open('a', encoding='utf-8') as record:
    record.write(json.dumps(args) + '\\n')
behavior = json.loads((home / 'behavior.json').read_text(encoding='utf-8'))
if args[-1] in behavior.get('fail', []):
    sys.stderr.buffer.write('fixture failure 模拟错误 🧪'.encode('utf-8'))
    sys.exit(7)
if 'archive' in args:
    c = sqlite3.connect(home / 'state_5.sqlite')
    root = args[-1]
    members = [root] if behavior.get('partial') else [row[0] for row in c.execute(
        'WITH RECURSIVE s(id) AS (SELECT ? UNION SELECT child_thread_id FROM thread_spawn_edges JOIN s ON parent_thread_id=s.id) SELECT id FROM s', (root,))]
    c.executemany('UPDATE threads SET archived=1 WHERE id=?', [(member,) for member in members])
    c.commit()
    c.close()
''', encoding='utf-8')

    def thread(self, number, archived=False, days=20, parent=None, attached=None):
        thread = identifier(number)
        self.connection.execute(
            'INSERT INTO threads VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
            (thread, 'vscode', 'subagent' if parent else 'user', int(archived), '',
             f'Thread {number}', 'C:\\workspace', NOW - days * DAY,
             identifier(attached) if attached else None),
        )
        if parent:
            self.connection.execute('INSERT INTO thread_spawn_edges VALUES (?, ?)',
                                    (identifier(parent), thread))
        self.connection.commit()
        return thread

    def rollout(self, number, base=None, attached=None, rollout_id=None, compressed=False):
        directory = self.home / 'archived_sessions'
        directory.mkdir(exist_ok=True)
        filename = f'rollout-2026-01-01T00-00-00-{identifier(number)}'
        if rollout_id:
            filename += '_' + identifier(rollout_id)
        path = directory / (filename + '.jsonl')
        metadata = dict(id=identifier(number))
        if base:
            metadata['history_base'] = dict(thread_id=identifier(base))
        if attached:
            metadata.update(attached_thread=True, forked_from_id=identifier(attached))
        content = (json.dumps(dict(type='session_meta', payload=metadata)) + '\n').encode()
        if compressed:
            import zstandard
            path = path.with_suffix('.jsonl.zst')
            content = zstandard.ZstdCompressor().compress(content)
        path.write_bytes(content)

    def run_command(self, module, arguments, current=True):
        output = io.StringIO()
        error = io.StringIO()
        environment = self.environment.copy()
        if current:
            environment['CODEX_THREAD_ID'] = self.current
        with patch.dict(os.environ, environment, clear=True), \
                patch.object(sys, 'argv', ['maintenance', *arguments]), \
                patch.object(module, 'codex_command', return_value=[sys.executable, str(self.stub)]), \
                patch.object(archive.time, 'time', return_value=NOW / 1000), \
                redirect_stdout(output), redirect_stderr(error):
            code = module.main()
        return code, output.getvalue(), error.getvalue()

    def calls(self):
        if not self.record.exists():
            return []
        return [json.loads(line) for line in self.record.read_text(encoding='utf-8').splitlines()]

    def preview(self):
        plan = self.home / 'plan.json'
        code, _, error = self.run_command(archive, [
            'preview', '--codex-home', str(self.home), '--output', str(plan),
        ])
        self.assertEqual(code, 0, error)
        self.assertFalse(self.calls())
        return plan, json.loads(plan.read_text(encoding='utf-8'))

    def test_missing_current_identity_never_invokes_cli(self):
        target = self.thread(1, archived=True)
        preview = self.home / 'plan.json'
        for module, arguments in (
            (delete, ['--codex-home', str(self.home)]),
            (archive, ['preview', '--codex-home', str(self.home), '--output', str(preview)]),
        ):
            with self.subTest(command=module.__name__):
                code, _, _ = self.run_command(module, arguments, current=False)
                self.assertNotEqual(code, 0)
        self.assertFalse(self.calls())
        self.assertFalse(preview.exists())
        self.assertEqual(self.connection.execute('SELECT archived FROM threads WHERE id=?', (target,)).fetchone(), (1,))

    def test_redirected_preview_and_dry_run_without_utf8_mode(self):
        thread = self.thread(1, days=3650)
        title = '整理图像 🧪'
        self.connection.execute('UPDATE threads SET title=? WHERE id=?', (title, thread))
        self.connection.commit()
        self.thread(2, archived=True)
        self.thread(3)
        self.rollout(2)
        self.rollout(3, base=2)
        plan = self.home / '候选项.json'
        environment = dict(self.environment, CODEX_THREAD_ID=self.current)
        environment.pop('PYTHONUTF8', None)
        environment.pop('PYTHONIOENCODING', None)

        def run(script, *arguments):
            result = subprocess.run(
                [sys.executable, '-B', '-X', 'utf8=0', str(SCRIPTS / script), *arguments],
                cwd=self.home, env=environment, capture_output=True, encoding='utf-8',
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            return result

        for encoding in (None, 'cp1252'):
            with self.subTest(encoding=encoding):
                if encoding:
                    environment['PYTHONIOENCODING'] = encoding
                preview = run('archive_inactive_threads.py', 'preview', '--output', str(plan))
                self.assertIn(title, preview.stdout)
                self.assertIn(str(plan), preview.stdout)
                self.assertIn(title, plan.read_text(encoding='utf-8'))
                deletion = run('delete_archived_threads.py', '--dry-run')
                self.assertIn('外部历史引用', deletion.stderr)
                self.assertEqual(deletion.stdout, '')
        self.assertFalse(self.calls())

    def test_delete_orders_real_rollout_and_attached_dependencies_and_protects_current_group(self):
        for number in (1, 3, 4, 5):
            self.thread(number, archived=True)
        self.thread(2, archived=True, parent=1)
        self.current = self.thread(6, parent=5)
        self.rollout(2, rollout_id=20)
        self.rollout(3, base=20, compressed=True)
        self.rollout(4, attached=3)
        code, output, error = self.run_command(delete, ['--codex-home', str(self.home), '--dry-run'])
        self.assertEqual(code, 0, error)
        self.assertEqual(output.splitlines(), [identifier(4), identifier(3), identifier(1)])
        self.assertFalse(self.calls())

    def test_delete_rejects_child_without_selected_root_before_any_cli_call(self):
        other = self.thread(1, archived=True)
        root = self.thread(2, archived=True)
        child = self.thread(3, archived=True, parent=2)
        sibling = self.thread(4, parent=2)
        args = ['--thread-id', child]
        for current in (root, sibling, self.current):
            with self.subTest(current=current):
                self.current = current
                for selection in (args, [*args, '--thread-id', other]):
                    code, _, error = self.run_command(delete, selection)
                    self.assertEqual(code, 1, error)
                    self.assertIn(child, error)
                    self.assertFalse(self.calls())

    def test_delete_overlapping_selection_keeps_whole_group_protection(self):
        root = self.thread(1, archived=True)
        child = self.thread(2, archived=True, parent=1)
        sibling = self.thread(3, parent=1)
        args = ['--thread-id', child, '--thread-id', root]
        self.current = sibling
        code, _, error = self.run_command(delete, args)
        self.assertEqual(code, 0, error)
        self.assertFalse(self.calls())
        self.current = identifier(999)
        code, _, error = self.run_command(delete, args)
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-3:] for call in self.calls()], [['delete', '--force', root]])

    def test_external_attached_chat_skips_group_before_cli_and_continues(self):
        self.thread(1, archived=True)
        self.thread(2, archived=True)
        self.thread(3)
        self.rollout(1)
        self.rollout(3, attached=1)
        code, output, error = self.run_command(delete, ['--codex-home', str(self.home)])
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-3:] for call in self.calls()], [['delete', '--force', identifier(2)]])
        self.assertIn(f'SKIPPED {identifier(1)}', error)
        self.assertIn(identifier(3), error)
        self.assertIn('100.0%', output)

    def test_external_history_keeps_spawn_group_and_all_its_dependencies(self):
        self.thread(1, archived=True)
        self.thread(11, archived=True, parent=1)
        self.thread(2, archived=True)
        self.thread(3, archived=True)
        self.thread(4)
        self.thread(41, parent=4)
        self.thread(5, archived=True)
        self.rollout(11, rollout_id=111)
        self.rollout(41, base=111, compressed=True)
        self.rollout(1, base=2)
        self.rollout(2, attached=3)
        self.rollout(3)
        self.rollout(5, base=2)  # Deleting this referrer doesn't delete its base.
        args = ['--codex-home', str(self.home)]
        code, output, error = self.run_command(delete, [*args, '--dry-run'])
        self.assertEqual(code, 0, error)
        self.assertEqual(output.splitlines(), [identifier(5)])
        self.assertIn(identifier(41), error)
        self.assertFalse(self.calls())
        code, _, error = self.run_command(delete, args)
        self.assertEqual(code, 0, error)
        for n in (1, 2, 3):
            self.assertIn(f'SKIPPED {identifier(n)}', error)
        self.assertEqual([call[-3:] for call in self.calls()], [['delete', '--force', identifier(5)]])

    def test_referrer_outside_explicit_selection_blocks_even_if_archived(self):
        self.thread(1, archived=True)
        self.thread(2, archived=True, attached=1)  # State remains but rollout is gone.
        args = ['--codex-home', str(self.home), '--thread-id', identifier(1)]
        code, _, error = self.run_command(delete, args)
        self.assertEqual(code, 0, error)
        self.assertIn(f'SKIPPED {identifier(1)}', error)
        self.assertIn(identifier(2), error)
        self.assertFalse(self.calls())
        code, _, error = self.run_command(delete, [*args, '--thread-id', identifier(2)])
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(2), identifier(1)])

    def test_external_rollout_without_state_protects_whole_reference_cycle(self):
        self.thread(1, archived=True)
        self.thread(2, archived=True)
        self.rollout(1, base=2)
        self.rollout(2, base=1)
        self.rollout(3, base=2)  # No row in threads, but the reference still exists.
        (self.home / 'archived_sessions').rename(self.home / 'sessions')
        code, output, error = self.run_command(delete, ['--codex-home', str(self.home)])
        self.assertEqual(code, 0, error)
        self.assertEqual(output, '')
        for n in (1, 2):
            self.assertIn(f'SKIPPED {identifier(n)}', error)
        self.assertIn(identifier(3), error)
        self.assertFalse(self.calls())

    def test_protected_referrers_block_but_same_group_references_do_not(self):
        for n in (1, 2, 3, 4, 5):
            self.thread(n, archived=True)
        self.current = self.thread(21, parent=2)
        self.thread(51, parent=5, attached=5)
        self.rollout(1)
        self.rollout(21, base=1)
        self.rollout(3)
        self.rollout(4, base=3)
        self.rollout(5)
        self.rollout(51, base=5)
        code, _, error = self.run_command(delete, [
            '--codex-home', str(self.home), '--exclude-thread-id', identifier(4),
        ])
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(5)])

    def test_cli_failure_retains_dependencies_without_retry_and_continues(self):
        for n in (1, 2, 3):
            self.thread(n, archived=True)
        self.rollout(1)
        self.rollout(2, base=1)
        self.behavior.write_text(json.dumps(dict(fail=[identifier(2)])), encoding='utf-8')
        code, _, error = self.run_command(delete, ['--codex-home', str(self.home)])
        self.assertEqual(code, 1)
        self.assertIn(f'FAILED {identifier(2)} (exit 7): fixture failure 模拟错误 🧪', error)
        self.assertIn(f'SKIPPED {identifier(1)}', error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(2), identifier(3)])

    def test_delete_rechecks_pending_roots_and_preserves_their_dependencies(self):
        for number in range(1, 8):
            self.thread(number, archived=True)
        self.rollout(2, base=3)
        self.rollout(3)
        self.rollout(4, base=5)
        self.rollout(5)
        run_stub = subprocess.run

        def change_pending_groups(command, **kwargs):
            result = run_stub(command, **kwargs)
            if command[-1] == identifier(1):
                self.connection.execute('UPDATE threads SET archived=0 WHERE id=?', (identifier(2),))
                self.connection.execute("UPDATE threads SET thread_source='subagent' WHERE id=?",
                                        (identifier(6),))
                self.thread(41, parent=4)
            return result

        with patch.object(delete.subprocess, 'run', side_effect=change_pending_groups):
            code, output, error = self.run_command(delete, [])
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(1), identifier(7)])
        for number in (2, 3, 4, 5, 6):
            self.assertIn(f'SKIPPED {identifier(number)}', error)
        self.assertIn('7/7 (100.0%)', output)

    def test_preview_uses_whole_group_recency_and_strict_cutoff(self):
        self.thread(1)
        self.thread(11, days=15, parent=1)
        self.thread(2)
        self.thread(12, days=1, parent=2)
        self.thread(3, days=14)
        self.thread(4)
        self.current = self.thread(14, parent=4)
        self.thread(5, attached=1)
        _, plan = self.preview()
        self.assertEqual([item['id'] for item in plan['threads']], [identifier(1)])
        self.assertEqual(set(plan['threads'][0]['members']), {identifier(1), identifier(11)})

    def test_archive_respects_selected_subset_and_skips_new_activity_or_changed_subtree(self):
        for number in (1, 2, 3, 4):
            self.thread(number)
        path, _ = self.preview()
        self.connection.execute('UPDATE threads SET recency_at_ms=? WHERE id=?', (NOW, identifier(2)))
        self.connection.commit()
        self.thread(13, parent=3)
        code, _, error = self.run_command(archive, [
            'archive', '--plan', str(path), '--thread-id', identifier(1),
            '--thread-id', identifier(2), '--thread-id', identifier(3),
        ])
        self.assertEqual(code, 0, error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(1)])
        self.assertEqual(self.connection.execute('SELECT archived FROM threads WHERE id=?', (identifier(4),)).fetchone(), (0,))

    def test_archive_rejects_unreviewed_uuid_and_current_group(self):
        self.thread(1)
        self.thread(11, parent=1)
        path, _ = self.preview()
        code, _, _ = self.run_command(archive, [
            'archive', '--plan', str(path), '--thread-id', identifier(2),
        ])
        self.assertEqual(code, 1)
        self.current = identifier(11)
        code, _, _ = self.run_command(archive, [
            'archive', '--plan', str(path), '--thread-id', identifier(1),
        ])
        self.assertEqual(code, 0)
        self.assertFalse(self.calls())

    def test_archive_reports_partial_cascade_failure(self):
        self.thread(1)
        self.thread(11, parent=1)
        self.thread(2)
        path, _ = self.preview()
        self.behavior.write_text('{"partial": true}', encoding='utf-8')
        code, _, error = self.run_command(archive, [
            'archive', '--plan', str(path), '--thread-id', identifier(1), '--thread-id', identifier(2),
        ])
        self.assertEqual(code, 1)
        self.assertIn(identifier(11), error)
        self.assertEqual([call[-1] for call in self.calls()], [identifier(1), identifier(2)])
        self.assertEqual(self.connection.execute('SELECT archived FROM threads WHERE id=?', (identifier(2),)).fetchone(), (1,))


if __name__ == '__main__':
    unittest.main()
