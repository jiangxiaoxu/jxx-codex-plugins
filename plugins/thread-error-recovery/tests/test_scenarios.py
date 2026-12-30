import select
import time
from dataclasses import dataclass, field
from uuid import uuid4

from support import Harness

PROMPT = """请用 $thread-memory 恢复当前线程的上下文，从中断处继续完成任务。

查看 memory overview 和相关主题笔记，用 windows 和 transcript 从中断处往前跨窗口回读，按需用 search 和 read 补查原始记录。以最新有效指令为准，核对目标、约束和验收要求。

结合工作区、执行结果和进行中的任务核实进度，避免重复操作。涉及多 Agent 时查阅 Board 核对分工和交接。

在原有权限和限制内直接续做、验证并交付，无需例行确认。已完成则给出结果，确实受阻时说明原因和所需信息。"""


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
            "threadSource": "automation" if self.name == "automation" else "user",
            "canAcceptDirectInput": self.name != "indirect",
            "agentRole": "worker" if self.name == "worker" else None,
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


class Scenarios(Harness):
    def test_main_thread_failures(self):
        process = self.start()
        peer = self.accept()
        now = int(time.time())

        def notify(case, status="systemError"):
            peer.send({
                "method": "thread/status/changed",
                "params": {"threadId": case.id, "status": {"type": status}},
            })

        final = Conversation("final", 1)
        success = Conversation("success", 1)
        cases = [
            Conversation("subagent"),
            Conversation("child"),
            Conversation("attached"),
            Conversation("ephemeral"),
            Conversation("indirect"),
            Conversation("automation"),
            Conversation("worker"),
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
            success,
        ]
        threads = {case.id: case for case in [*cases, final]}
        for case in cases:
            notify(case)

        deadline = time.monotonic() + 30
        busy_since = None
        while not final.reported:
            self.assertLess(time.monotonic(), deadline, "Waiting for the final report")
            request = peer.receive()
            method, params = request["method"], request["params"]
            case = threads[params["threadId"]]
            if method == "thread/read":
                # Parent metadata lookups must not trip the final notification barrier.
                result = {"thread": case.thread(success.id)}
                if case.name == "busy_after" and case.compacted:
                    busy_since = busy_since or time.monotonic()
                    self.assertLess(time.monotonic() - busy_since, 5.5, "Idle deadline kept sliding")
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
                self.assertIsNotNone(busy_since)
            # Continue serving checks until after the five-second idle deadline.
            # A separate final notification is a barrier for any remaining retries.
            if success.reported and not final.read:
                remaining = max(0, busy_since + 6 - time.monotonic())
                if select.select([peer.sock], [], [], remaining)[0]:
                    continue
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
        history = self.status(process)["history"]
        self.assertIn(("resumed", success.id), {(e["event"], e["threadId"]) for e in history})
        self.assertLessEqual(len(history), 50)
