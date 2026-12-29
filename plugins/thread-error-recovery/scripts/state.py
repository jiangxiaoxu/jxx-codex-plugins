"""Session-local work transferred under the watcher ownership lock."""

import json
import os
import re
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path


FAILURE_MS = 15_000
COMPACTION_MS = 180_000
REMEMBER_MS = 300_000


def thread_id(value: object) -> bool:
    return isinstance(value, str) and bool(
        re.fullmatch(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value, re.I)
    )


@dataclass(frozen=True)
class Check:
    # Absolute milliseconds keep deadlines unchanged across ownership changes.
    # The daemon's completedAt and the listener's original since use seconds.
    due: int
    deadline: int
    since: int
    failure: str | None = None
    candidate: str | None = None
    rechecked_active: bool = False
    new_signal_since: int | None = None

    def valid(self, now: int) -> bool:
        window = FAILURE_MS if self.failure is None else COMPACTION_MS
        if not (
            type(self.due) is int and type(self.deadline) is int
            and self.deadline - window <= self.due <= self.deadline
            and now < self.deadline <= now + window
            and type(self.since) is int and 0 < self.since <= now // 1000
            and type(self.rechecked_active) is bool
        ):
            return False
        if self.failure is None:
            return self.candidate is None and not self.rechecked_active and self.new_signal_since is None
        return (
            isinstance(self.failure, str) and bool(self.failure)
            and (self.candidate is None or (
                isinstance(self.candidate, str) and bool(self.candidate) and self.candidate != self.failure
            ))
            and (not self.rechecked_active or self.candidate is not None)
            and (self.new_signal_since is None or (
                type(self.new_signal_since) is int and 0 < self.new_signal_since <= now // 1000
            ))
        )


@dataclass(frozen=True)
class Attempt:
    thread: str
    turn: str
    expires: int


@dataclass
class State:
    pending: dict[str, Check] = field(default_factory=dict)
    recent: list[Attempt] = field(default_factory=list)

    @classmethod
    def load(cls, path: Path, now: int) -> "State":
        try:
            data = json.loads(path.read_bytes())
            if not isinstance(data, dict) or not isinstance(data.get("pending"), dict) or not isinstance(data.get("recent"), list):
                raise ValueError
        except FileNotFoundError:
            return cls()
        except (ValueError, RecursionError):
            print("thread-error-recovery: invalid watcher state", file=sys.stderr)
            return cls()

        state = cls()
        for item in data["recent"]:
            try:
                attempt = Attempt(**item)
            except TypeError:
                continue
            if (thread_id(attempt.thread) and isinstance(attempt.turn, str) and attempt.turn
                    and type(attempt.expires) is int and now < attempt.expires <= now + REMEMBER_MS):
                state.recent.append(attempt)

        remembered = {(a.thread, a.turn) for a in state.recent}
        for thread, item in data["pending"].items():
            try:
                check = Check(**item)
            except TypeError:
                continue
            if not thread_id(thread) or not check.valid(now):
                continue
            # Only an acknowledged compaction can authorize a later report.
            if check.failure is None or (thread, check.failure) in remembered:
                state.pending[thread] = check
        return state

    def save(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(".tmp")
        with temporary.open("w", encoding="utf-8") as stream:
            json.dump(asdict(self), stream, separators=(",", ":"))
            stream.flush()
            os.fsync(stream.fileno())
        temporary.replace(path)
