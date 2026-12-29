import time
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
        self.accept()
        launch.rmdir()  # The live owner must release its inherited working directory.
        successor = self.start(previous)
        self.assert_standby()
        self.ping(first)
        self.ping(successor)

        first.kill()
        first.wait(TIMEOUT)
        old = self.accept()
        standby = self.start(previous)
        self.assert_standby()
        # Both processes started inside this installation. An updater must
        # be able to move it while they are alive and still handling requests.
        retired = previous.rename(self.home / "retired")
        self.ping(successor)
        self.ping(standby)

        # A failed upgrade probe must leave the existing connection usable.
        broken = self.start(current)
        self.accept(wrong_home=True)
        self.thread, self.failure, self.compaction, self.barrier = (str(uuid4()) for _ in range(4))
        self.accepted = False
        self.notify(old, self.thread)
        self.serve(old, "pending")
        broken.stdin.close()
        self.exit_process(broken, allow_errors=True)

        upgraded = self.start(current)
        new = self.accept()
        self.exit_process(successor)
        self.exit_process(standby)
        # The new listener must resume the pending check without another notification.
        self.serve(new, "completed")

        retired.rename(previous)
        late = self.start(previous)
        self.exit_process(late)
        self.assert_standby()
        self.notify(new, self.thread)
        self.notify(new, self.thread)
        self.serve(new, "duplicate")
        self.ping(upgraded)
        upgraded.stdin.close()
        self.exit_process(upgraded)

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
