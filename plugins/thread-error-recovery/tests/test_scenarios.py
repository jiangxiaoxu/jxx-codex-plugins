import time
import unittest
from dataclasses import dataclass, field
from unittest.mock import Mock, patch
from uuid import uuid4

from support import PLUGIN, Harness
from state import Check
from watcher import IDLE_WAIT_MS, PROMPT, Watcher


def new_id():
    return str(uuid4())


def user_message(text):
    return {"type": "userMessage", "content": [{"type": "text", "text": text, "text_elements": []}]}


@dataclass
class Conversation:
    name: str
    expected_attempts: int = 0
    id: str = field(default_factory=new_id)
    failure: str = field(default_factory=new_id)
    compact: str = field(default_factory=new_id)
    report: str = field(default_factory=new_id)
    read: bool = False
    attempts: int = 0
    compacted: bool = False
    checked_compaction: bool = False
    reported: bool = False
    active_reads: int = 0
    last_seen: str | None = None

    def thread(self, parent):
        self.read = True
        busy = self.name == "busy" or (
            self.compacted and (self.name == "busy_after" or (self.name == "success" and self.active_reads < 3))
        )
        if busy:
            self.active_reads += 1
        status = "idle" if self.compacted and not self.reported else "systemError"
        return {
            "id": self.id,
            "source": {"subAgent": "review"} if self.name == "subagent" else "vscode",
            "parentThreadId": parent if self.name == "child" else None,
            "attachedToThreadId": parent if self.name == "attached" else None,
            "ephemeral": self.name == "ephemeral",
            "status": {"type": "active" if busy else status, "activeFlags": []},
        }

    def turns(self, view, now):
        def failure(turn_id, text):
            interrupted = self.name == "interrupted" or (self.compacted and self.name == "changed_failure")
            return {
                "id": turn_id,
                "itemsView": view,
                "status": "interrupted" if interrupted else "failed",
                "completedAt": now - 3600 if self.name == "stale" else now,
                "error": {
                    "message": "cyberPolicy",
                    "codexErrorInfo": "other" if self.name == "other_error" else "cyberPolicy",
                },
                "items": [] if view == "notLoaded" or self.name == "no_user" else [user_message(text)],
            }

        failed_id = self.report if self.name == "changed" and view == "notLoaded" else self.failure
        original = failure(failed_id, "Original request")
        latest = self.compact if self.compacted else self.failure
        # Both notifications can precede the persistence of a terminal turn.
        if self.name == "success" and not self.reported and self.last_seen != latest:
            self.last_seen = latest
            pending = {"id": latest, "status": "interrupted" if self.compacted else "inProgress", "completedAt": None}
            return [pending, original] if self.compacted else [pending]

        data = []
        if self.compacted and self.name == "superseded" and self.attempts == 1:
            data.append(failure(self.report, "New request"))
        if self.reported:
            data.append(failure(self.report, "Generated report"))
        if self.compacted:
            failed = self.name == "compact_failed"
            items = []
            if view == "full":
                self.checked_compaction = True
                items = [user_message("Intervening request")] if self.name == "other_turn" else [
                    {"type": "contextCompaction", "id": self.compact}
                ]
            data.append({
                "id": self.compact,
                "itemsView": view,
                "items": items,
                "status": "failed" if failed else "completed",
                "completedAt": now,
                "error": {"codexErrorInfo": "other"} if failed else None,
            })
        return [*data, original]


class IdleWaitTests(unittest.TestCase):
    def test_busy_deadline_does_not_slide_or_extend_compaction(self):
        case = Conversation("busy_after", compacted=True)
        watcher = Watcher(PLUGIN, 0)
        server = Mock()
        watcher._latest = lambda server, thread, view, limit=1: case.turns(view, 1)[:limit]
        watcher._main_status = Mock(return_value="active")
        for remaining in (180_000, 750):
            check = Check(1000, 1000 + remaining, 1, case.failure)
            deadline = 1000 + min(remaining, IDLE_WAIT_MS)
            with patch("watcher.now_ms") as clock:
                for now in range(1000, deadline, 500):
                    clock.return_value = now
                    check = watcher._check_compaction(server, case.id, check)
                    self.assertEqual(check.deadline, deadline)
                    self.assertEqual(check.due, min(now + 500, deadline))
                clock.return_value = deadline
                self.assertIsNone(watcher._check_compaction(server, case.id, check))
        server.request.assert_not_called()


class Scenarios(Harness):
    def test_main_thread_failures(self):
        process = self.start(PLUGIN)
        # MCP discovery remains responsive while the daemon handshake is pending.
        self.assertEqual(self.mcp(process, "tools/list")["tools"], [])
        peer = self.accept()
        now = int(time.time())

        def notify(case, status="systemError"):
            peer.send({
                "method": "thread/status/changed",
                "params": {"threadId": case.id, "status": {"type": status}},
            })

        final = Conversation("final", 1)
        cases = [
            Conversation("subagent"),
            Conversation("child"),
            Conversation("attached"),
            Conversation("ephemeral"),
            Conversation("busy"),
            Conversation("stale"),
            Conversation("other_error"),
            Conversation("interrupted"),
            Conversation("no_user"),
            Conversation("changed"),
            Conversation("rejected", 1),
            Conversation("compact_failed", 1),
            Conversation("changed_failure", 1),
            Conversation("busy_after", 1),
            Conversation("other_turn", 1),
            Conversation("superseded", 2),
            Conversation("success", 1),
        ]
        threads = {case.id: case for case in [*cases, final]}
        for case in cases:
            notify(case)

        deadline = time.monotonic() + 30
        while not final.reported:
            self.assertLess(time.monotonic(), deadline, "Waiting for the final report")
            request = peer.receive()
            method, params = request["method"], request["params"]
            case = threads[params["threadId"]]
            if method == "thread/read":
                result = {"thread": case.thread(final.id)}
            elif method == "thread/turns/list":
                limit = params["limit"]
                self.assertIn(limit, (1, 2))
                self.assertIn(params.get("sortDirection"), (None, "desc"))
                data = case.turns(params.get("itemsView", "summary"), now)
                result = {"data": data[:limit], "nextCursor": None}
            elif method == "thread/compact/start":
                self.assertTrue(case.read, case.name)
                self.assertEqual(params, {"threadId": case.id})
                case.attempts += 1
                self.assertLessEqual(case.attempts, case.expected_attempts, case.name)
                if case.name == "rejected" or case.attempts == 2:
                    peer.send({"id": request["id"], "error": {"code": -32000, "message": "busy"}})
                    if case.name == "rejected":
                        notify(case)  # The same failure must not cause another attempt.
                    continue
                case.compacted = True
                # A new signal can arrive before the RPC reply.
                notify(case, "systemError" if case.name == "superseded" else "idle")
                result = {}
            elif method == "turn/start":
                self.assertIn(case.name, ("success", "final"))
                self.assertEqual(params["input"], user_message(PROMPT)["content"])
                if case.name == "success":
                    self.assertEqual(case.active_reads, 3)
                self.assertTrue(case.checked_compaction, case.name)
                self.assertFalse(case.reported, case.name)
                case.reported = True
                result = {"turn": {"id": case.report}}
            else:
                self.fail(f"Unexpected daemon method {method}")
            peer.send({"id": request["id"], "result": result})

            if method == "turn/start" and case.name == "success":
                notify(case)  # The report itself failed. It must not trigger a loop.
                # A separate turn/completed signal lets earlier notifications finish.
                peer.send({
                    "method": "turn/completed",
                    "params": {
                        "threadId": final.id,
                        "turn": {"id": final.failure, "status": "failed", "error": {"codexErrorInfo": "cyberPolicy"}},
                    },
                })

        for case in threads.values():
            self.assertTrue(case.read, case.name)
            self.assertEqual(case.attempts, case.expected_attempts, case.name)
        self.ping(process)
        process.stdin.close()
        errors = self.exit_process(process, allow_errors=True)
        self.assertEqual(errors.splitlines(), ["Codex rejected thread/compact/start."] * 2)
