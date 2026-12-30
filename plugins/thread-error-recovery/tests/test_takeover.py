import sqlite3
import time
from contextlib import closing
from uuid import uuid4

from support import Harness, Peer, TIMEOUT


class TakeoverTests(Harness):
    def test_version_handoff(self):
        # Numeric version order must win independently of installation names.
        previous = self.install("previous", "0.1.9")
        current = self.install("current", "0.1.10")
        launch = self.home / "launch"
        launch.mkdir()
        first = self.start(previous, launch)
        old = self.accept()
        old_pid = self.status(first)["pid"]
        launch.rmdir()  # The live client must release its inherited working directory.
        successor = self.start(previous)
        self.assertEqual(self.status(successor)["pid"], old_pid)
        first.kill()
        first.wait(TIMEOUT)
        self.assertEqual(self.status(successor)["pid"], old_pid)
        self.assert_standby()

        self.thread, self.failure, self.compaction, self.barrier = (str(uuid4()) for _ in range(4))
        self.accepted = False
        self.notify(old, self.thread)
        self.serve(old, "pending")

        state = self.home / "state" / "plugins" / "thread-error-recovery"
        database, = state.glob("watcher-*.sqlite")

        def check_watcher_state():
            self.assertFalse(list(state.glob("watcher-*.json")))
            with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as db:
                expected = [(self.thread, self.failure)]
                self.assertEqual(db.execute("SELECT thread, failure FROM pending").fetchall(), expected)
                self.assertEqual(db.execute("SELECT thread, turn FROM recent").fetchall(), expected)

        check_watcher_state()
        self.assertEqual(self.status(successor)["statistics"]["total"], 1)
        self.assertEqual(self.control(successor, "resetStats")["statistics"]["total"], 0)
        check_watcher_state()

        upgraded = self.start(current)
        new = self.accept()
        upgraded_state = self.status(upgraded)
        self.assertNotEqual(upgraded_state["pid"], old_pid)
        self.assertEqual(upgraded_state["version"], "0.1.10")
        self.assertEqual(self.status(successor)["pid"], upgraded_state["pid"])
        check_watcher_state()
        # The new listener must resume the pending check without another notification.
        self.serve(new, "completed")

        late = self.start(previous)
        self.assertEqual(self.status(late)["pid"], upgraded_state["pid"])
        self.assert_standby()
        self.notify(new, self.thread)
        self.notify(new, self.thread)
        self.serve(new, "duplicate")
        self.ping(upgraded)

    @staticmethod
    def notify(peer: Peer, thread: str):
        peer.send({"method": "thread/status/changed", "params": {
            "threadId": thread, "status": {"type": "systemError"},
        }})

    def serve(self, peer: Peer, stage: str):
        deadline = time.monotonic() + TIMEOUT
        while True:
            self.assertLess(time.monotonic(), deadline, f"Timed out in {stage} stage")
            request = peer.receive()
            params = request["params"]
            thread = params["threadId"]
            method = request["method"]
            done = stage == "duplicate" and thread == self.barrier and method == "thread/read"
            if not done:
                self.assertEqual(thread, self.thread)
            if method == "thread/read":
                status = "idle" if stage == "completed" else "systemError"
                result = {"thread": {"id": thread, "source": "vscode", "ephemeral": done,
                                     "status": {"type": status}}}
            elif method == "thread/turns/list":
                # Keep the repeated failure fresh so the startup cutoff cannot mask lost state.
                now = int(time.time())
                turns = []
                if self.accepted and stage != "duplicate":
                    done = stage == "pending"
                    items = [{"type": "contextCompaction", "id": self.compaction}]
                    turns.append({
                        "id": self.compaction, "status": "inProgress" if done else "completed",
                        "completedAt": None if done else now,
                        "items": items if params.get("itemsView") == "full" else [],
                    })
                turns.append({
                    "id": self.failure, "status": "failed", "completedAt": now,
                    "error": {"codexErrorInfo": "cyberPolicy"},
                    "items": [{"type": "userMessage", "content": [{"type": "text", "text": "test"}]}],
                })
                result = {"data": turns[:params["limit"]]}
            elif method == "thread/compact/start":
                self.assertEqual(stage, "pending")
                self.assertFalse(self.accepted, "Repeated compaction")
                self.accepted = True
                result = {}
            elif method == "turn/start":
                self.assertEqual(stage, "completed", "Early or repeated report")
                self.assertTrue(self.accepted)
                done = True
                result = {"turn": {"id": str(uuid4())}}
            else:
                self.fail(f"Unexpected RPC: {method}")
            peer.send({"id": request["id"], "result": result})
            if done:
                return
            if stage == "duplicate" and method == "thread/turns/list":
                # An unrelated notification proves processing advanced past the duplicate.
                self.notify(peer, self.barrier)
