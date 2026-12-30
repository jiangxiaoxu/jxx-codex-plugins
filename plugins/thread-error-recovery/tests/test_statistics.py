import select
import time
from uuid import uuid4

from support import Harness, TIMEOUT


class StatisticsTests(Harness):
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
        self.assertEqual((agent["threadId"], agent["kind"], agent["name"]), (child, "subagent", "Ada"))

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
        self.accept()
        counts(self.status(client)["statistics"], 0, 0, 0)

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
