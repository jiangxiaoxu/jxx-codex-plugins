"""Thread Tree snapshots from isolated Codex indexes."""

from contextlib import closing
import json
from pathlib import Path
import sqlite3
import tempfile
import time
import unittest
from uuid import UUID

from host import Host, snapshot


def create_index(home: Path) -> sqlite3.Connection:
    home.mkdir(exist_ok=True, parents=True)
    db = sqlite3.connect(home / "state_5.sqlite")
    db.executescript("""
        CREATE TABLE threads (
            id TEXT PRIMARY KEY, archived INTEGER NOT NULL DEFAULT 0,
            source TEXT NOT NULL DEFAULT 'vscode', thread_source TEXT DEFAULT 'user',
            attached_thread_parent_id TEXT, agent_path TEXT, agent_nickname TEXT, agent_role TEXT,
            model TEXT, cwd TEXT, name TEXT, title TEXT DEFAULT 'Title', preview TEXT DEFAULT 'Preview',
            first_user_message TEXT, rollout_path TEXT, created_at INTEGER DEFAULT 0, updated_at INTEGER DEFAULT 0,
            created_at_ms INTEGER, updated_at_ms INTEGER
        );
        CREATE TABLE thread_spawn_edges (
            parent_thread_id TEXT NOT NULL, child_thread_id TEXT PRIMARY KEY, status TEXT NOT NULL
        );
        CREATE TABLE backfill_state (id INTEGER PRIMARY KEY, status TEXT NOT NULL);
        INSERT INTO backfill_state VALUES (1, 'complete');
    """)
    return db


def add_thread(db, id: str, **overrides):
    row = {"id": id, **overrides}
    db.execute(f"INSERT INTO threads ({', '.join(row)}) VALUES ({', '.join('?' for _ in row)})", tuple(row.values()))


def spawn(db, parent, child, status="open", **fields):
    source = json.dumps({"subagent": {"thread_spawn": {"parent_thread_id": parent}}})
    add_thread(db, child, **{"source": source, "thread_source": "subagent", **fields})
    db.execute("INSERT INTO thread_spawn_edges VALUES (?, ?, ?)", (parent, child, status))


def uid(number):
    return str(UUID(int=number))


class IndexTests(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))

    def data(self, result):
        self.assertFalse(result.get("isError"), result.get("content"))
        return result["structuredContent"]

    def assert_error(self, result, key):
        self.assertTrue(result["isError"])
        self.assertIn(key, result["content"][0]["text"])
        self.assertNotIn("structuredContent", result)

    def test_hierarchy_uses_edges_and_preserves_all_roots(self):
        root, first, second, nested, fork, empty = map(uid, range(1, 7))
        with closing(create_index(self.home)) as db:
            add_thread(db, empty, source="exec", updated_at_ms="invalid", updated_at=2,
                       thread_source=None, title="", preview="A preview")
            add_thread(db, root, name="  主线程\n名称  ", cwd=r"E:\项目", title="Hidden title", created_at_ms=123, updated_at_ms=5001)
            add_thread(db, fork, source='{"custom":"chatgpt"}', thread_source=None, name=" ", title="Fork",
                       updated_at=4, first_user_message="Hidden input", rollout_path="Hidden path")
            spawn(db, root, second, "closed", agent_path="/root/second", source=f"subagent_thread_spawn_{root}_d1",
                  created_at_ms=2**63 - 1, created_at=3, updated_at_ms=4000)
            spawn(db, root, first, agent_path="/root/first", agent_role="worker", agent_nickname="Ada",
                  model="example", created_at_ms=1001, updated_at=2)
            # No agent_path, no thread_source and an earlier timestamp than its own parent.
            spawn(db, first, nested, thread_source=None, created_at_ms=1000, title="Hidden task")
            spawn(db, fork, uid(7), agent_path="/root/first")
            db.commit()

        path = self.home / "state_5.sqlite"
        before = path.read_bytes()
        stamp = time.time_ns() // 1_000_000
        data = self.data(snapshot(self.home))
        self.assertEqual(path.read_bytes(), before)
        self.assertEqual(list(self.home.iterdir()), [path])
        self.assertTrue(stamp <= data["capturedAt"] <= time.time_ns() // 1_000_000)
        self.assertEqual(data["roots"], [
            {"id": root, "title": "主线程 名称", "cwd": r"E:\项目", "createdAt": 123, "updatedAt": 5001, "agentCount": 3},
            {"id": fork, "title": "Fork", "cwd": "", "createdAt": 0, "updatedAt": 4000, "agentCount": 1},
            {"id": empty, "title": "A preview", "cwd": "", "createdAt": 0, "updatedAt": 2000, "agentCount": 0},
        ])
        agents = data["agents"]
        self.assertEqual([(a["id"], a["parentId"]) for a in agents],
                         [(first, root), (second, root), (nested, first), (uid(7), fork)])
        self.assertEqual(agents[0], {
            "id": first, "parentId": root, "path": "/root/first", "role": "worker", "nickname": "Ada",
            "model": "example", "createdAt": 1001, "updatedAt": 2000, "status": "open",
        })
        self.assertEqual((agents[1]["status"], agents[1]["createdAt"], agents[2]["path"]), ("closed", 3000, ""))
        self.assertNotIn("Hidden", json.dumps(data))

    def test_excludes_archived_internal_attached_orphaned_and_disconnected_threads(self):
        with closing(create_index(self.home)) as db:
            add_thread(db, uid(1), preview="", title="")
            spawn(db, uid(1), uid(2))
            add_thread(db, uid(3), archived=1)
            spawn(db, uid(3), uid(4))
            spawn(db, uid(1), uid(5), archived=1)
            spawn(db, uid(5), uid(6))
            spawn(db, uid(1), uid(7), attached_thread_parent_id=uid(1))
            spawn(db, uid(7), uid(8))
            spawn(db, uid(99), uid(9), source="vscode", thread_source="user")
            spawn(db, uid(11), uid(10))
            spawn(db, uid(10), uid(11))
            spawn(db, uid(1), uid(12), source='{"internal":"guardian"}')
            spawn(db, uid(1), uid(13), thread_source="guardian_review")
            for i, fields in enumerate([
                {"source": '{"subagent":{"thread_spawn":{}}}'}, {"source": "subagent_review"},
                {"source": '{"internal":"memory_consolidation"}'}, {"source": "internal_guardian"},
                {"thread_source": "subagent"}, {"thread_source": "memory_consolidation"},
                {"thread_source": "tui_side_chat"}, {"attached_thread_parent_id": uid(1)},
                {"agent_path": "/root/orphan"}, {"agent_role": "worker"}, {"agent_nickname": "Orphan"},
                {"source": "unknown", "thread_source": None}, {"title": " ", "preview": ""},
            ], 20):
                add_thread(db, uid(i), **fields)
            db.commit()

        data = self.data(snapshot(self.home))
        self.assertEqual([(r["id"], r["title"], r["agentCount"]) for r in data["roots"]], [(uid(1), uid(1), 1)])
        self.assertEqual([a["id"] for a in data["agents"]], [uid(2)])

    def test_agent_created_or_forked_chats_are_independent_roots(self):
        with closing(create_index(self.home)) as db:
            add_thread(db, uid(1), thread_source="agent_created_thread")
            spawn(db, uid(1), uid(2))
            add_thread(db, uid(3), thread_source="agent_forked_thread")
            add_thread(db, uid(4), thread_source="mcp_app_follow_up")
            add_thread(db, uid(5), thread_source="chatgpt_hidden")
            db.commit()
        data = self.data(snapshot(self.home))
        self.assertEqual([r["id"] for r in data["roots"]], [uid(4), uid(3), uid(1)])
        self.assertEqual([a["id"] for a in data["agents"]], [uid(2)])

    def test_refresh_opens_a_new_read_only_snapshot_and_observes_committed_wal(self):
        with closing(create_index(self.home)) as db, Host(self.home) as host:
            db.execute("PRAGMA journal_mode=WAL")
            add_thread(db, uid(1), title="x" * 198 + "🪴" * 300)
            db.commit()
            spawn(db, uid(1), uid(2))
            data = self.data(host.snapshot())
            self.assertEqual(data["roots"][0]["title"], "x" * 198 + "…")
            self.assertEqual(data["agents"], [])
            db.commit()
            self.assertEqual(self.data(host.snapshot())["roots"][0]["agentCount"], 1)
            db.execute("UPDATE threads SET archived=1 WHERE id=?", (uid(1),))
            db.commit()
            data = self.data(host.snapshot())
            self.assertEqual((data["roots"], data["agents"]), ([], []))

    def test_index_directory_precedence_and_config_errors(self):
        override = self.home / "环境"
        for number, directory in enumerate((self.home, override, self.home / "config index"), 1):
            with closing(create_index(directory)) as db:
                add_thread(db, uid(number))
                db.commit()

        config = self.home / "config.toml"
        self.assert_error(snapshot(self.home, "relative"), "CODEX_SQLITE_HOME")
        with Host(self.home, override) as host:
            self.assertEqual(self.data(host.snapshot())["roots"][0]["id"], uid(2))
            config.write_text("sqlite_home = 'config index'\n[experimental_thread_store]\ntype = 'local'", encoding="utf-8")
            self.assertEqual(self.data(host.snapshot())["roots"][0]["id"], uid(3))
            config.write_text("[experimental_thread_store]\ntype = 'remote'", encoding="utf-8")
            self.assert_error(host.snapshot(), "local")
            for invalid in ("sqlite_home = 7", "a.b = 1\na.b = 2", "[broken\nsecret='private'"):
                config.write_text(invalid, encoding="utf-8")
                result = host.snapshot()
                self.assert_error(result, "config.toml")
                self.assertNotIn("private", json.dumps(result))

    def test_incomplete_or_missing_spawn_index_is_not_an_empty_tree(self):
        with closing(create_index(self.home)) as db, Host(self.home) as host:
            db.execute("UPDATE backfill_state SET status='running'")
            db.commit()
            self.assert_error(host.snapshot(), "indexing")
            db.executescript("UPDATE backfill_state SET status='complete'; DROP TABLE thread_spawn_edges;")
            self.assert_error(host.snapshot(), "spawn")

    def test_deep_chain_and_optional_metadata(self):
        count = 2500
        with closing(sqlite3.connect(self.home / "state_5.sqlite")) as db:
            db.executescript("""
                CREATE TABLE threads (id TEXT PRIMARY KEY, archived INTEGER DEFAULT 0, source TEXT, title TEXT);
                CREATE TABLE thread_spawn_edges (parent_thread_id TEXT, child_thread_id TEXT PRIMARY KEY);
            """)
            add_thread(db, uid(0), source="cli", title="Deep tree")
            db.executemany("INSERT INTO threads (id, source) VALUES (?, 'subagent')",
                           ((uid(i),) for i in range(1, count + 1)))
            db.executemany("INSERT INTO thread_spawn_edges VALUES (?, ?)",
                           ((uid(i-1), uid(i)) for i in range(1, count + 1)))
            db.commit()
        data = self.data(snapshot(self.home))
        self.assertEqual(data["roots"][0]["agentCount"], count)
        self.assertEqual(len(data["agents"]), count)
        self.assertEqual(data["agents"][-1]["id"], uid(count))
        self.assertEqual(data["agents"][-1]["status"], "")
