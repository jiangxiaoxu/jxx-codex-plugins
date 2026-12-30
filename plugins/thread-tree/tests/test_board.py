"""Read local Codex boards for the current, unarchived root threads."""

from contextlib import closing
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest

from host import Host, snapshot
from test_index import add_thread, create_index, spawn, uid

BOARD = "agent_message_board_1.sqlite"


def create_board(directory: Path) -> sqlite3.Connection:
    db = sqlite3.connect(directory / BOARD)
    db.executescript("""
        CREATE TABLE deleted_boards (board TEXT PRIMARY KEY NOT NULL);
        CREATE TABLE channels (
            board TEXT NOT NULL, name TEXT NOT NULL, description TEXT, PRIMARY KEY (board, name)
        );
        CREATE TABLE posts (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, board TEXT NOT NULL, id TEXT NOT NULL,
            channel TEXT NOT NULL, root TEXT NOT NULL, author TEXT NOT NULL, timestamp INTEGER NOT NULL,
            payload TEXT NOT NULL, UNIQUE (board, id)
        );
        CREATE INDEX posts_board_timestamp ON posts (board, timestamp, seq);
    """)
    return db


def add_channel(db, board, name="dev", description=None):
    db.execute("INSERT INTO channels VALUES (?, ?, ?)", (board, name, description))


def add_post(db, board, id, text, *, thread=None, channel="dev", author="/root", stamp=1700000000000000):
    payload = json.dumps({"text": text}, ensure_ascii=False)
    db.execute("INSERT INTO posts (board, id, channel, root, author, timestamp, payload) VALUES (?, ?, ?, ?, ?, ?, ?)",
               (board, id, channel, thread or id, author, stamp, payload))


class BoardTests(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.directory = self.home / "index 目录"
        self.root = uid(1)
        with closing(create_index(self.directory)) as db:
            add_thread(db, self.root)
            db.commit()

    def read_board(self):
        return snapshot(self.home, self.directory)["structuredContent"]["board"]

    def test_only_visible_roots_and_original_text(self):
        other, archived, deleted, child, absent = map(uid, range(2, 7))
        with closing(create_index(self.home)) as db:
            add_thread(db, absent)
            db.commit()
        with closing(sqlite3.connect(self.directory / "state_5.sqlite")) as db:
            add_thread(db, other)
            add_thread(db, archived, archived=1)
            add_thread(db, deleted)
            spawn(db, self.root, child, agent_path="/root/review")
            db.commit()
        text = '  原文 <b>Mixed Case</b>\r\n"\u0000🙂  '
        with closing(create_board(self.directory)) as db:
            add_channel(db, self.root, description="讨论区")
            add_channel(db, self.root, "empty")
            add_post(db, self.root, uid(10), text, stamp=1700000000123456)
            add_post(db, self.root, uid(11), "Reply", thread=uid(10), author="/root/review", stamp=1700000000123999)
            add_channel(db, other)
            add_post(db, other, uid(10), "Other", author="/root/no_longer_active")
            for board in (archived, deleted, child, absent):
                add_channel(db, board)
                add_post(db, board, uid(10), "Excluded")
            db.execute("INSERT INTO deleted_boards VALUES (?)", (deleted,))
            db.commit()

        board = self.read_board()
        self.assertEqual(board["state"], "ok")
        self.assertNotIn("optOuts", board)
        self.assertCountEqual(board["channels"], [
            {"rootId": self.root, "name": "dev", "description": "讨论区"},
            {"rootId": self.root, "name": "empty", "description": ""},
            {"rootId": other, "name": "dev", "description": ""},
        ])
        self.assertEqual(len(board["posts"]), 3)
        parent, reply = [p for p in board["posts"] if p["rootId"] == self.root]
        self.assertEqual(parent, {
            "rootId": self.root, "channel": "dev", "id": uid(10), "threadId": uid(10),
            "author": "/root", "createdAt": 1700000000123, "text": text,
        })
        self.assertEqual(reply, {**parent, "author": "/root/review", "id": uid(11), "text": "Reply"})
        post, = [p for p in board["posts"] if p["rootId"] == other]
        self.assertEqual(post["author"], "/root/no_longer_active")
        self.assertEqual(post["text"], "Other")

    def test_refresh_sees_commits_and_releases_board(self):
        path = self.directory / BOARD
        with Host(self.home, self.directory) as host:
            def read():
                data = host.snapshot()["structuredContent"]
                self.assertEqual([r["id"] for r in data["roots"]], [self.root])
                return data["board"]

            self.assertEqual(read(), {"state": "missing", "channels": [], "posts": []})
            self.assertFalse(path.exists())
            path.write_bytes(b"not a SQLite database")
            self.assertEqual(read(), {"state": "unavailable", "channels": [], "posts": []})
            path.rename(self.directory / "broken.sqlite")
            with closing(create_board(self.directory)) as db:
                db.execute("PRAGMA journal_mode=WAL")
                add_channel(db, self.root)
                db.commit()
                add_post(db, self.root, uid(11), "Committed next")
                self.assertEqual(read()["posts"], [])
                db.commit()
                self.assertEqual(read()["posts"][0]["text"], "Committed next")
            moved = path.rename(self.directory / "moved.sqlite")
            self.assertEqual(read()["state"], "missing")
            moved.rename(path)
            with closing(sqlite3.connect(self.directory / "state_5.sqlite")) as index:
                index.execute("UPDATE threads SET archived=1")
                index.commit()
            data = host.snapshot()["structuredContent"]
            self.assertEqual(data["roots"], [])
            self.assertEqual(data["board"], {"state": "ok", "channels": [], "posts": []})

    def test_subscriptions_by_agent_and_authors_with_reused_paths(self):
        first, second, reader, deleted, archived = map(uid, range(2, 7))
        with closing(sqlite3.connect(self.directory / "state_5.sqlite")) as db:
            spawn(db, self.root, first, agent_path="/root/worker")
            spawn(db, self.root, second, agent_path="/root/worker")
            spawn(db, second, reader, agent_path="/root/worker/reader")
            add_thread(db, deleted)
            add_thread(db, archived, archived=1)
            db.commit()
        with closing(create_board(self.directory)) as db:
            db.executescript("""
                ALTER TABLE posts ADD COLUMN request_id TEXT;
                CREATE TABLE subscriptions (board TEXT, target TEXT, agent TEXT, PRIMARY KEY (board, target, agent));
                CREATE TABLE subscription_opt_outs (board TEXT, target TEXT, agent TEXT);
            """)
            db.execute("INSERT INTO deleted_boards VALUES (?)", (deleted,))
            add_channel(db, self.root)
            add_channel(db, self.root, "docs")
            requests = [first + ":opaque", second + ":opaque", first + "-wrong", "x" * 36 + ":bad", None]
            for i, request in enumerate(requests, 10):
                add_post(db, self.root, uid(i), "Post", author="/root/worker")
                db.execute("UPDATE posts SET request_id = ? WHERE id = ?", (request, uid(i)))
            channel = json.dumps({"Channel": "dev"})
            thread = json.dumps({"Thread": uid(10)})
            db.executemany("INSERT INTO subscriptions VALUES (?, ?, ?)", [
                (self.root, channel, self.root), (self.root, thread, self.root),
                (self.root, thread, second), (self.root, json.dumps({"Thread": uid(11)}), second),
                (self.root, channel, reader), (self.root, json.dumps({"Channel": "docs"}), reader),
                (self.root, '{"Channel":"dev"}', reader),  # Same target, different JSON spacing.
                (self.root, "{", reader), (self.root, '{"Thread":"invalid"}', reader),
                (self.root, '{"Other":"dev"}', first), (self.root, channel, "/root/worker"),
                (deleted, channel, deleted), (archived, thread, archived), (second, thread, second),
            ])
            db.executemany("INSERT INTO subscription_opt_outs VALUES (?, ?, ?)", [
                (self.root, channel, first), (self.root, thread, first),
                (archived, thread, archived), (deleted, channel, deleted),
            ])
            db.commit()
            board = self.read_board()
            self.assertEqual(board["state"], "ok")
            self.assertEqual([p.get("authorId") for p in board["posts"]], [first, second, None, None, None])
            self.assertNotIn("opaque", json.dumps(board))
            self.assertCountEqual(board["subscriptions"], [
                {"rootId": self.root, "agentId": self.root, "channels": ["dev"], "threads": [uid(10)]},
                {"rootId": self.root, "agentId": second, "channels": [], "threads": [uid(10), uid(11)]},
                {"rootId": self.root, "agentId": reader, "channels": ["dev", "docs"], "threads": []},
            ])
            expected_opt_outs = [
                {"rootId": self.root, "agentId": first, "channels": ["dev"], "threads": [uid(10)]},
            ]
            self.assertEqual(board["optOuts"], expected_opt_outs)
            db.execute("DELETE FROM subscriptions")
            db.commit()
            self.assertEqual(self.read_board()["subscriptions"], [])
            db.execute("ALTER TABLE subscriptions RENAME COLUMN target TO unknown")
            db.commit()
            board = self.read_board()
            self.assertIsNone(board.get("subscriptions"))
            self.assertEqual(board["optOuts"], expected_opt_outs)
            self.assertEqual(board["state"], "ok")
            self.assertEqual(len(board["posts"]), 5)

    def test_channel_creation_metadata_is_optional(self):
        with closing(create_board(self.directory)) as db:
            add_channel(db, self.root)
            add_channel(db, self.root, "empty")
            db.executescript("""
                ALTER TABLE channels ADD COLUMN timestamp INTEGER;
                ALTER TABLE channels ADD COLUMN author TEXT;
                UPDATE channels SET timestamp=1700000000123999, author='/root/review' WHERE name='dev';
            """)
        created, empty = self.read_board()["channels"]
        self.assertEqual(created["createdAt"], 1700000000123)
        self.assertEqual(created["author"], "/root/review")
        self.assertNotIn("createdAt", empty)
        self.assertNotIn("author", empty)

    def test_named_notification_paths_only_for_valid_discussions(self):
        named = ["/root", "/root/review/worker"]
        requests = [
            json.dumps({"agents_to_notify": named, "text": "private field", "request_id": "private field"}),
            '{"agents_to_notify":[]}',
            '["append", {"agents_to_notify":[]}]',
            '["other", {}]', '["append"]', '["append", null]',
            '{"agents_to_notify":["/root", 1]}',
            '{"agents_to_notify":["relative"]}',
            '{}', '{', None,
        ]
        with closing(create_board(self.directory)) as db:
            db.execute("ALTER TABLE posts ADD COLUMN request TEXT")
            add_channel(db, self.root)
            for i, request in enumerate(requests):
                add_post(db, self.root, uid(i), "Visible text")
                db.execute("UPDATE posts SET request = ? WHERE id = ?", (request, uid(i)))
            db.commit()
        board = self.read_board()
        self.assertEqual(board["state"], "ok")
        self.assertNotIn("private field", json.dumps(board))
        first, second, *others = board["posts"]
        self.assertEqual(first["notifiedPaths"], named)
        self.assertEqual(second["notifiedPaths"], [])
        self.assertEqual(len(others), len(requests) - 2)
        self.assertTrue(all("notifiedPaths" not in post for post in others))
        self.assertIs(others[0]["silent"], True)
        self.assertTrue(all("silent" not in post for post in [first, second, *others[1:]]))

    def test_bad_rows_do_not_hide_intact_discussions(self):
        with closing(create_board(self.directory)) as db:
            add_channel(db, self.root)
            add_channel(db, self.root, "different")
            add_post(db, self.root, uid(10), "Parent")
            add_post(db, self.root, uid(11), "Earlier clock", thread=uid(10), stamp=1699999999999999)
            add_post(db, self.root, uid(12), "Cross-channel", thread=uid(10), channel="different")
            add_post(db, self.root, uid(13), "Orphan", thread=uid(19))
            add_post(db, self.root, uid(14), "Unknown channel", channel="missing")
            add_post(db, self.root, uid(15), "Invalid payload")
            db.execute("UPDATE posts SET payload = '{' WHERE id = ?", (uid(15),))
            add_post(db, self.root, uid(16), {"not": "a string"})
            add_post(db, self.root, uid(17), "Relative author", author="dev")
            add_post(db, self.root, uid(18), "Same time", thread=uid(10))
            add_post(db, self.root, uid(19), "Invalid date", stamp=2**63 - 1)
            # A damaged export may have lost the unique (board, id) constraint.
            db.executescript("""
                ALTER TABLE posts RENAME TO original;
                CREATE TABLE posts AS SELECT * FROM original UNION ALL SELECT * FROM original WHERE seq = 1;
            """)
        board = self.read_board()
        self.assertEqual(board["state"], "partial")
        self.assertEqual([post["text"] for post in board["posts"]], ["Earlier clock", "Parent", "Same time"])

    def test_large_board_keeps_every_reply_in_order(self):
        with closing(create_board(self.directory)) as db:
            add_channel(db, self.root)
            db.execute("ALTER TABLE channels DROP COLUMN description")
            for number in range(3500):
                add_post(db, self.root, uid(number), "正文" * 80, thread=uid(0))
            db.commit()
        board = self.read_board()
        self.assertEqual(board["state"], "ok")
        self.assertEqual(board["channels"][0]["description"], "")
        self.assertEqual([p["id"] for p in board["posts"]], [uid(n) for n in range(3500)])
