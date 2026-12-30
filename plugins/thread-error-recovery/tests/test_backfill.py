import base64
from contextlib import closing
import json
import sqlite3
import time
from uuid import uuid4

from support import Harness, TIMEOUT


# Zstandard-compressed JSONL with session_meta for NESTED and one task_complete
# with error.codex_error_info=cyber_policy at 1735689603. No Python codec needed.
NESTED = "01910000-0000-7000-8000-000000000003"
ARCHIVE = base64.b64decode(
    "KLUv/WAOABUFAAKJHh9gNdYBgAfbegOl6LbEEOTGURRh/UeMKL2jIlmDBj4BxJzzcrGm3T4uyNWGxnYHmOn1"
    "B6W/fo+PikORRUEIR2Kg9KiWGbBtLyBy5MY5vRYAqniAzsbGAkzM+UOVRKCqaiyGnv1B6YzqRip3VFxFdrY1"
    "g5DhUTo7Gf8EDwBlCM2Z+wImsBpcOVAAWyC1nugbqEDnCltxy4AJsIvS6FrLEw=="
)


class BackfillTests(Harness):
    def seed_history(self, root, child):
        old_root, turn, child_turn = str(uuid4()), str(uuid4()), str(uuid4())
        policy = '{"codexErrorInfo":"cyberPolicy"}'
        with closing(sqlite3.connect(self.home / "thread_history_1.sqlite")) as db:
            db.execute("CREATE TABLE thread_turns(thread_id TEXT, turn_id TEXT, completed_at INTEGER,"
                       " status TEXT, error_json TEXT)")
            db.executemany("INSERT INTO thread_turns VALUES(?,?,?,?,?)", [
                (old_root, turn, 1735689601, "failed", policy),
                (child, child_turn, 1735689602, "failed", policy),
                (child, str(uuid4()), 1735689604, "completed", policy),
                (child, str(uuid4()), 1735689605, "failed", '{"codexErrorInfo":"other","message":"cyberPolicy"}'),
            ])
            db.commit()
        with closing(sqlite3.connect(self.home / "state_5.sqlite")) as db:
            db.execute("CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, source TEXT,"
                       " agent_nickname TEXT, agent_path TEXT)")
            db.executemany("INSERT INTO threads VALUES(?,?,?,?,?)", [
                (root, "历史对话", "vscode", None, None),
                (child, None, "subagent", "Ada", "/root/ada"),
                (NESTED, None, "subagent", "Lin", "/root/ada/helper"),
            ])
            db.execute("CREATE TABLE thread_spawn_edges(parent_thread_id TEXT, child_thread_id TEXT)")
            db.executemany("INSERT INTO thread_spawn_edges VALUES(?,?)", [(root, child), (child, NESTED)])
            db.commit()

        sessions = self.home / "sessions" / "2025" / "01" / "01"
        sessions.mkdir(parents=True)
        rollout = sessions / f"rollout-2025-01-01T00-00-00-{root}.jsonl"
        # The old index ID and both copies of this completion refer to one turn.
        event = {"type": "event_msg", "timestamp": "2025-01-01T00:00:01Z",
                 "payload": {"type": "task_complete", "turn_id": turn,
                             "error": {"codex_error_info": "cyber_policy"}}}
        records = [
            {"type": "session_meta", "payload": {"id": root, "source": "vscode"}},
            event, event,
            {"type": "event_msg", "payload": {"type": "task_complete", "turn_id": str(uuid4()),
             "completed_at": 1735689606, "error": {"codex_error_info": "other", "message": "cyber_policy"}}},
        ]
        rollout.write_text("".join(json.dumps(r) + "\n" for r in records), encoding="utf-8")
        archive = self.home / "archived_sessions"
        archive.mkdir()
        (archive / f"rollout-2025-01-01T00-00-00-{NESTED}.jsonl.zst").write_bytes(ARCHIVE)
        return child_turn

    def backfill(self, client, expected="listening"):
        started = self.control(client, "backfill")
        self.assertIn(started["backfill"]["status"], ("running", "completed"), started)
        deadline = time.monotonic() + TIMEOUT
        while True:
            state = self.status(client, expected)
            progress = state["backfill"]
            if progress["status"] != "running":
                self.assertEqual(progress["status"], "completed", progress)
                return state
            self.assertLess(time.monotonic(), deadline, progress)
            time.sleep(0.05)

    def test_manual_backfill_deduplicates_and_never_replays(self):
        root, child = str(uuid4()), str(uuid4())
        self.seed_history(root, child)
        client = self.start()
        peer = self.accept()
        before = self.status(client)
        self.assertEqual(before["statistics"]["total"], 0)
        first = self.backfill(client)
        self.assertEqual(first["backfill"]["added"], 3, first)
        stats = first["statistics"]
        self.assertEqual([stats[k] for k in ("total", "main", "subagent", "unknown")], [3, 1, 2, 0])
        self.assertEqual([(r["threadId"], r["kind"], r["count"], r["lastAt"]) for r in stats["rows"]], [
            (NESTED, "subagent", 1, 1735689603000),
            (child, "subagent", 1, 1735689602000),
            (root, "main", 1, 1735689601000),
        ])
        for row in stats["rows"]:
            self.assertEqual((row["rootId"], row["chatName"]), (root, "历史对话"))
        nested = stats["rows"][0]
        self.assertEqual((nested["name"], nested["agentPath"]), ("Lin", "/root/ada/helper"))

        again = self.backfill(client)
        self.assertEqual(again["backfill"]["added"], 0)
        self.assertEqual(again["backfill"]["duplicates"], 3)
        self.assertEqual(again["statistics"], stats)
        self.assertEqual(again["pid"], before["pid"])
        self.assertEqual(again["history"], before["history"])
        self.control(client, "stop")
        peer.expect_closed()  # No reads, compaction or recovery requests on the wire.
        self.assertEqual(self.control(client, "resetStats")["statistics"]["total"], 0)
        self.assertEqual(self.status(client, "stopped")["statistics"]["rows"], [])
        restored = self.backfill(client, "stopped")
        self.assertEqual(restored["backfill"]["added"], 3)
        self.assertEqual(restored["statistics"]["rows"], stats["rows"])
        self.assert_standby()

    def test_upgrade_preserves_observed_turn(self):
        root, child = str(uuid4()), str(uuid4())
        turn = self.seed_history(root, child)
        client = self.start()
        peer = self.accept()
        self.status(client)
        self.control(client, "stop")
        peer.expect_closed()
        # Recreate the v1 layout and seed a failure already observed by the listener.
        database, = (self.home / "state" / "plugins" / "thread-error-recovery").glob("statistics-*.sqlite")
        with closing(sqlite3.connect(database)) as db:
            db.executescript("DROP TABLE backfill; PRAGMA user_version=1;")
            db.execute("INSERT INTO turns VALUES(?,?,?)", (child, turn, 1735689602999))
            db.execute("INSERT INTO threads(id,root,kind,count,last_at) VALUES(?,?,'subagent',1,?)",
                       (child, root, 1735689602999))
            db.commit()
        self.assertEqual(self.status(client, "stopped")["statistics"]["total"], 1)
        state = self.backfill(client, "stopped")
        self.assertEqual(state["backfill"]["added"], 2)
        self.assertEqual(state["backfill"]["duplicates"], 1)
        self.assertEqual(state["statistics"]["total"], 3)
        with closing(sqlite3.connect(database)) as db:
            self.assertEqual(db.execute("PRAGMA user_version").fetchone(), (2,))
            self.assertEqual(db.execute("PRAGMA quick_check").fetchall(), [("ok",)])

    def test_alias_when_archive_disappears_and_returns(self):
        root, child = str(uuid4()), str(uuid4())
        self.seed_history(root, child)
        rollout, = (self.home / "sessions").rglob("rollout-*.jsonl")
        hidden = rollout.with_suffix(".offline")
        rollout.rename(hidden)
        client = self.start()
        self.accept()
        first = self.backfill(client)
        self.assertEqual(first["statistics"]["unknown"], 1)
        hidden.rename(rollout)
        current = self.backfill(client)
        self.assertEqual(current["backfill"]["added"], 0)
        self.assertEqual(current["statistics"]["total"], 3)
        self.assertEqual(current["statistics"]["unknown"], 0)
        self.assertEqual(current["statistics"]["main"], 1)
        rollout.rename(hidden)
        repeated = self.backfill(client)
        self.assertEqual(repeated["statistics"], current["statistics"])
        self.assertEqual(repeated["backfill"]["added"], 0)

    def test_inherited_completion_not_counted_on_child(self):
        root, child = str(uuid4()), str(uuid4())
        self.seed_history(root, child)
        parent, = (self.home / "sessions").rglob("rollout-*.jsonl")
        event = json.loads(parent.read_text(encoding="utf-8").splitlines()[1])
        event["ordinal"] = 5
        header = {"type": "session_meta", "payload": {"id": child, "parent_thread_id": root,
                  "subagent_history_start_ordinal": 9}}
        records = [header, event]
        parent.with_name(f"rollout-{child}.jsonl").write_text(
            "".join(json.dumps(row) + "\n" for row in records), encoding="utf-8")
        with closing(sqlite3.connect(self.home / "thread_history_1.sqlite")) as index:
            index.execute("INSERT INTO thread_turns SELECT ?,turn_id,completed_at,status,error_json"
                          " FROM thread_turns WHERE completed_at=1735689601", (child,))
            index.commit()
        client = self.start()
        self.accept()
        result = self.backfill(client)
        self.assertEqual(result["statistics"]["total"], 3)
        self.assertEqual(result["statistics"]["main"], 1)
