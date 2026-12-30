import ctypes
import os
import select
import sqlite3
import time
from contextlib import closing
from uuid import uuid4

from support import Harness, TIMEOUT


class StatisticsTests(Harness):
    def statistics_path(self):
        session = ctypes.c_ulong()
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        if not kernel.ProcessIdToSessionId(os.getpid(), ctypes.byref(session)):
            raise ctypes.WinError(ctypes.get_last_error())
        return self.home / "state" / "plugins" / "thread-error-recovery" / f"statistics-{session.value}.sqlite"

    def test_unreadable_watcher_is_reported_and_preserved(self):
        stats = self.statistics_path()
        stats.parent.mkdir(parents=True, exist_ok=True)
        watcher = stats.with_name(stats.name.replace("statistics-", "watcher-"))
        content = b"unreadable database" * 64
        watcher.write_bytes(content)
        client = self.start()
        state = self.status(client, "disconnected")
        self.assertIn(watcher.name, state["message"])
        self.assertEqual(state["statistics"]["total"], 0)
        self.assertEqual(watcher.read_bytes(), content)

    def test_passive_counts_and_reset(self):
        client = self.start()
        peer = self.accept()
        initial = self.status(client)["statistics"]
        self.assertEqual(initial["total"], 0)
        self.assertEqual(initial["rows"], [])

        root, child = str(uuid4()), str(uuid4())
        threads = {
            root: {"id": root, "name": "测试对话", "source": "vscode"},
            child: {"id": child, "parentThreadId": root, "agentNickname": "Ada",
                    "source": {"subAgent": "review"}, "agentRole": "worker"},
        }

        def observe(thread, turn_id, *, status_only=False, code="cyberPolicy"):
            def skips(state):
                return sum(e["event"] == "skipped" and e["threadId"] == thread for e in state["history"])

            before = skips(self.status(client))
            turn = {"id": turn_id, "status": "failed", "error": {"codexErrorInfo": code},
                    "completedAt": int(time.time()), "items": []}
            if not status_only:
                completed = {"method": "turn/completed", "params": {"threadId": thread, "turn": turn}}
                peer.send(completed)
                peer.send(completed)
            peer.send({"method": "thread/status/changed",
                       "params": {"threadId": thread, "status": {"type": "systemError"}}})

            # Wait for this check to finish, including any parent metadata requests.
            deadline = time.monotonic() + TIMEOUT
            while True:
                self.assertLess(time.monotonic(), deadline)
                if not select.select([peer.sock], [], [], 0.1)[0]:
                    state = self.status(client)
                    if skips(state) > before:
                        return state["statistics"]
                    continue
                request = peer.receive()
                target = request["params"]["threadId"]
                if request["method"] == "thread/read":
                    result = {"thread": {**threads[target], "ephemeral": False, "threadSource": "user",
                                         "status": {"type": "systemError"}}}
                else:
                    self.assertEqual(request["method"], "thread/turns/list")
                    self.assertEqual(target, thread)
                    result = {"data": [turn], "nextCursor": None}
                peer.send({"id": request["id"], "result": result})

        def counts(stats, total, main, subagent):
            self.assertEqual([stats[k] for k in ("total", "main", "subagent", "unknown")],
                             [total, main, subagent, 0])

        child_turn = str(uuid4())
        first = observe(child, child_turn, status_only=True)
        counts(first, 1, 0, 1)
        database = self.statistics_path()
        self.assertFalse(database.with_suffix(".json").exists())
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as db:
            self.assertEqual(db.execute("PRAGMA quick_check").fetchall(), [("ok",)])
            self.assertGreater(db.execute("PRAGMA page_count").fetchone()[0], 1)

        index = self.home / "state_5.sqlite"
        with closing(sqlite3.connect(index)) as db:
            db.execute("CREATE TABLE threads(id TEXT PRIMARY KEY, name TEXT, agent_nickname TEXT, agent_path TEXT)")
            db.executemany("INSERT INTO threads VALUES(?,?,?,?)", [
                (root, "更新的聊天名", None, None), (child, None, "新名字", "/root/task")])
            db.commit()
        original = index.read_bytes()
        current, = self.status(client)["statistics"]["rows"]
        self.assertEqual((current["chatName"], current["name"], current["agentPath"]),
                         ("更新的聊天名", "新名字", "/root/task"))
        self.assertEqual(index.read_bytes(), original)
        index.rename(index.with_suffix(".offline"))
        self.assertEqual(self.status(client)["statistics"], first)
        stats = observe(root, str(uuid4()))
        counts(stats, 2, 1, 1)
        main, agent = stats["rows"]
        for row in (main, agent):
            self.assertEqual(row["rootId"], root)
            self.assertEqual(row["chatName"], "测试对话")
            self.assertEqual(row["count"], 1)
            self.assertGreaterEqual(row["lastAt"], stats["since"])
        self.assertGreaterEqual(main["lastAt"], agent["lastAt"])
        self.assertEqual((main["threadId"], main["kind"]), (root, "main"))
        self.assertEqual(main["name"], "测试对话")
        self.assertEqual((agent["threadId"], agent["kind"], agent["name"]), (child, "subagent", "Ada"))
        self.assertTrue(self.statistics_path().is_file())
        self.assertFalse(self.statistics_path().with_suffix(".json").exists())

        self.control(client, "restart")
        peer.expect_closed()
        peer = self.accept()
        self.assertEqual(self.status(client)["statistics"], stats)
        counts(observe(child, child_turn), 2, 1, 1)
        counts(observe(root, str(uuid4()), code="other"), 2, 1, 1)
        updated = observe(child, str(uuid4()))
        counts(updated, 3, 1, 2)
        self.assertEqual([(r["threadId"], r["count"]) for r in updated["rows"]], [(child, 2), (root, 1)])

        pid = self.status(client)["pid"]
        reset = self.control(client, "resetStats")
        self.assertEqual(reset["pid"], pid)
        counts(reset["statistics"], 0, 0, 0)
        self.assertGreater(reset["statistics"]["since"], stats["since"])
        self.assertEqual(reset["statistics"]["rows"], [])
        counts(observe(child, child_turn), 0, 0, 0)
        counts(observe(child, str(uuid4())), 1, 0, 1)
        self.control(client, "stop")
        peer.expect_closed()
        counts(self.status(client, "stopped")["statistics"], 1, 0, 1)
        self.assertEqual(self.control(client, "resetStats")["status"], "stopped")
        self.assert_standby()
        self.control(client, "start")
        peer = self.accept()
        counts(self.status(client)["statistics"], 0, 0, 0)

        nested = str(uuid4())
        threads[nested] = {"id": nested, "source": {"subAgent": {"thread_spawn": {
            "parent_thread_id": child, "agent_nickname": "嵌套助手", "agent_path": "/root/ada/helper",
        }}}}
        stats = observe(nested, str(uuid4()))
        counts(stats, 1, 0, 1)
        row, = stats["rows"]
        self.assertEqual((row["threadId"], row["name"]), (nested, "嵌套助手"))
        self.assertEqual(row["agentPath"], "/root/ada/helper")
        self.assertEqual((row["rootId"], row["chatName"]), (root, "测试对话"))

    def test_reset_during_status_check(self):
        client = self.start()
        peer = self.accept()
        thread = str(uuid4())
        peer.send({"method": "thread/status/changed",
                   "params": {"threadId": thread, "status": {"type": "systemError"}}})
        request = peer.receive()
        self.assertEqual(request["method"], "thread/read")
        self.control(client, "resetStats")
        peer.send({"id": request["id"], "result": {"thread": {
            "id": thread, "source": "vscode", "ephemeral": False, "status": {"type": "systemError"}}}})
        request = peer.receive()
        self.assertEqual(request["method"], "thread/turns/list")
        peer.send({"id": request["id"], "result": {"data": [{
            "id": str(uuid4()), "completedAt": int(time.time()), "status": "failed",
            "error": {"codexErrorInfo": "cyberPolicy"}, "items": []}]}})
        deadline = time.monotonic() + TIMEOUT
        while True:
            state = self.status(client)
            if any(event["event"] == "skipped" for event in state["history"]):
                self.assertEqual(state["statistics"]["total"], 0)
                break
            self.assertLess(time.monotonic(), deadline)
            time.sleep(0.05)
