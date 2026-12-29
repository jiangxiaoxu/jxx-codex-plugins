"""Verify new main-thread failures and follow an accepted compaction to completion."""

import sys
import time
from dataclasses import replace
from pathlib import Path
from threading import Event

from daemon import Daemon, DaemonError
from state import COMPACTION_MS, FAILURE_MS, REMEMBER_MS, Attempt, Check, State, thread_id


IDLE_WAIT_MS = 5_000
PROMPT = """请用 $thread-memory 恢复当前线程的上下文，从中断处继续完成任务。

查看 memory overview 和相关主题笔记，用 windows 和 transcript 从中断处往前跨窗口回读，按需用 search 和 read 补查原始记录。以最新有效指令为准，核对目标、约束和验收要求。

结合工作区、执行结果和进行中的任务核实进度，避免重复操作。涉及多 Agent 时查阅 Board 核对分工和交接。

在原有权限和限制内直接续做、验证并交付，无需例行确认。已完成则给出结果，确实受阻时说明原因和所需信息。"""


def now_ms() -> int:
    return time.time_ns() // 1_000_000


def is_failure(turn: object) -> bool:
    return (isinstance(turn, dict) and turn.get("status") == "failed"
            and isinstance(turn.get("error"), dict) and turn["error"].get("codexErrorInfo") == "cyberPolicy")


def matches_failure(turn: dict, failure: str, since: int) -> bool:
    return (turn.get("id") == failure and is_failure(turn)
            and type(turn.get("completedAt")) is int and turn["completedAt"] >= since)


def has_user_request(turn: dict) -> bool:
    items = turn.get("items")
    if not isinstance(items, list):
        return False
    for item in items:
        if isinstance(item, dict) and item.get("type") == "userMessage":
            content = item.get("content")
            return isinstance(content, list) and all(
                isinstance(part, dict) and part.get("text") != PROMPT for part in content
            )
    return False


class Watcher:
    def __init__(self, home: Path, session_id: int):
        self.home = home
        self.path = home / "state" / "plugins" / "thread-error-recovery" / f"watcher-{session_id}.json"
        self.handled: set[tuple[str, str]] = set()

    def run(self, stop: Event, connected: Daemon | None = None) -> None:
        self.stop = stop
        self.started = connected.started if connected is not None else int(time.time())
        loaded = False
        while True:
            server = connected if connected is not None else Daemon(self.home)
            try:
                if not loaded:
                    self.state = State.load(self.path, now_ms())
                    self.handled.update((a.thread, a.turn) for a in self.state.recent)
                    if self.path.exists():
                        self.state.save(self.path)
                    loaded = True
                try:
                    if connected is None:
                        server.connect(stop)
                    self._listen(server)
                finally:
                    self._drain(server)
            except InterruptedError:
                if not stop.is_set():
                    raise
            except Exception as error:
                print(f"thread-error-recovery: disconnected ({type(error).__name__})", file=sys.stderr)
            finally:
                server.close()
            if stop.wait(3):
                return
            connected = None

    def _drain(self, server: Daemon) -> None:
        for message in server.drain():
            self._observe(message)

    def _listen(self, server: Daemon) -> None:
        pending = self.state.pending
        while not self.stop.is_set():
            self._drain(server)
            now = now_ms()
            if any(a.expires <= now for a in self.state.recent):
                self.state.recent = [a for a in self.state.recent if a.expires > now]
                self.state.save(self.path)
            thread = min(pending, key=lambda key: pending[key].due, default=None)
            if thread is None or pending[thread].due > now:
                wait = 30 if thread is None else min(30, (pending[thread].due - now) / 1000)
                self._observe(server.next(wait, self.stop))
                continue

            # Keep the check recoverable throughout all read-only requests.
            check = pending[thread]
            followup = None
            try:
                if now < check.deadline:
                    if check.failure is None:
                        followup = self._check_failure(server, thread, check)
                    else:
                        followup = self._check_compaction(server, thread, check)
            except DaemonError as error:
                print(error, file=sys.stderr)
            if followup is None:
                self._finish(thread, check)
            else:
                pending[thread] = followup
            self.state.save(self.path)

    def _observe(self, message: dict) -> None:
        params = message.get("params")
        if not isinstance(params, dict) or not thread_id(params.get("threadId")):
            return
        method = message.get("method")
        status = params.get("status")
        if (method == "thread/status/changed" and isinstance(status, dict) and status.get("type") == "systemError"
                or method == "turn/completed" and is_failure(params.get("turn"))):
            self._schedule(params["threadId"], self.started)
            self.state.save(self.path)

    def _schedule(self, thread: str, since: int) -> None:
        check = self.state.pending.get(thread)
        if check is None:
            now = now_ms()
            self.state.pending[thread] = Check(now + 350, now + FAILURE_MS, since)
        elif check.failure is not None:
            # A second user turn may fail while the compaction is pending.
            self.state.pending[thread] = replace(check, new_signal_since=since)

    def _finish(self, thread: str, check: Check) -> None:
        if self.state.pending.get(thread) is check:
            del self.state.pending[thread]
            if check.new_signal_since is not None:
                self._schedule(thread, check.new_signal_since)

    def _remember(self, thread: str, turn: str) -> None:
        self.handled.add((thread, turn))
        self.state.recent.append(Attempt(thread, turn, now_ms() + REMEMBER_MS))

    def _before_write(self, thread: str, check: Check, failure: str | None = None) -> None:
        # Commit before sending. Never replay a write whose outcome is unknown.
        # Once committed, let the bounded RPC finish even during handover.
        if self.stop.is_set():
            raise InterruptedError
        if failure is not None:
            self._remember(thread, failure)
        self._finish(thread, check)
        self.state.save(self.path)

    def _main_status(self, server: Daemon, thread: str) -> str | None:
        result = server.request("thread/read", {"threadId": thread}, self.stop)
        info = result.get("thread")
        if (not isinstance(info, dict) or info.get("id") != thread
                or info.get("source") not in ("cli", "vscode", "appServer")
                or info.get("threadSource") not in (None, "user")
                or info.get("ephemeral") is not False
                or any(info.get(key) is not None for key in (
                    "parentThreadId", "attachedToThreadId", "agentRole", "agentNickname"))
                or info.get("canAcceptDirectInput") is False):
            return None
        status = info.get("status")
        return status.get("type") if isinstance(status, dict) else None

    def _latest(self, server: Daemon, thread: str, view: str, limit: int = 1) -> list[dict]:
        result = server.request("thread/turns/list", {
            "threadId": thread, "limit": limit, "sortDirection": "desc", "itemsView": view,
        }, self.stop)
        data = result.get("data")
        if not isinstance(data, list) or not all(isinstance(t, dict) for t in data):
            raise ValueError("Invalid turns list")
        return data

    def _check_failure(self, server: Daemon, thread: str, check: Check) -> Check | None:
        if self._main_status(server, thread) not in ("systemError", "idle"):
            return None

        # systemError can precede persistence of the terminal turn event.
        turns = self._latest(server, thread, "summary")
        if not turns or turns[0].get("completedAt") is None:
            return replace(check, due=min(now_ms() + 500, check.deadline))
        failed = turns[0]
        failure = failed.get("id")
        if (not isinstance(failure, str) or not failure or (thread, failure) in self.handled
                or not matches_failure(failed, failure, check.since) or not has_user_request(failed)):
            return None

        # The daemon has no conditional writes. Recheck the latest turn and
        # runtime status immediately before asking for a compaction.
        head = self._latest(server, thread, "notLoaded")
        if (not head or not matches_failure(head[0], failure, check.since)
                or self._main_status(server, thread) not in ("systemError", "idle")
                or now_ms() >= check.deadline):
            return None
        self._before_write(thread, check, failure)
        server.request("thread/compact/start", {"threadId": thread})
        now = now_ms()
        return Check(now + 500, now + COMPACTION_MS, check.since, failure)

    def _check_compaction(self, server: Daemon, thread: str, check: Check) -> Check | None:
        turns = self._latest(server, thread, "notLoaded", 2)
        if not turns:
            return None
        latest = turns[0]
        candidate = latest.get("id")
        if not isinstance(candidate, str) or not candidate or check.candidate not in (None, candidate):
            return None
        if candidate == check.failure:
            return replace(check, due=min(now_ms() + 1000, check.deadline))
        if len(turns) != 2 or not matches_failure(turns[1], check.failure, check.since):
            return None
        # An idle daemon may still project the compact turn as interrupted
        # until the terminal event has been persisted.
        if latest.get("completedAt") is None or latest.get("status") == "inProgress":
            return replace(check, due=min(now_ms() + 1000, check.deadline), candidate=candidate)
        if latest.get("status") != "completed" or latest.get("error") is not None:
            return None

        # Summary projections omit contextCompaction. Fetch full items for
        # this turn alone and reject any intervening work.
        full = self._latest(server, thread, "full")
        if not full:
            return None
        compact = full[0]
        items = compact.get("items")
        if (compact.get("id") != candidate or compact.get("status") != "completed"
                or compact.get("error") is not None or type(compact.get("completedAt")) is not int
                or not isinstance(items, list) or not items
                or any(not isinstance(i, dict) or i.get("type") != "contextCompaction" for i in items)):
            return None
        status = self._main_status(server, thread)
        now = now_ms()
        if now >= check.deadline:
            return None
        if status == "active":
            # Bound the idle wait once, including across daemon reconnects and handoffs.
            deadline = check.deadline if check.rechecked_active else min(check.deadline, now + IDLE_WAIT_MS)
            return replace(check, due=min(now + 500, deadline), deadline=deadline,
                           candidate=candidate, rechecked_active=True)
        if status != "idle":
            return None

        self._before_write(thread, check)
        reply = server.request("turn/start", {
            "threadId": thread,
            "input": [{"type": "text", "text": PROMPT, "text_elements": []}],
        })
        report = reply.get("turn")
        if isinstance(report, dict) and isinstance(report.get("id"), str) and report["id"]:
            self._remember(thread, report["id"])
        return None
