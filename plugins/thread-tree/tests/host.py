"""Exercise the native stdio server against an isolated Codex home."""

from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess

PLUGIN = Path(__file__).resolve().parents[1]
EXE = Path(os.environ.get("THREAD_TREE_TEST_EXE", PLUGIN / "bin/Thread-Tree.exe")).resolve()


class Host:
    def __init__(self, home: Path, sqlite_home: str | Path | None = None, *, plugin=PLUGIN, modern=True):
        config = json.loads((plugin / ".mcp.json").read_bytes())["mcpServers"]["thread-tree"]
        self.exe = EXE if plugin == PLUGIN else plugin / config["command"]
        self.cwd = plugin / config["cwd"]
        self.env = {**os.environ, **config["env"], "CODEX_HOME": str(home)}
        self.env.pop("CODEX_SQLITE_HOME", None)
        if sqlite_home is not None:
            self.env["CODEX_SQLITE_HOME"] = str(sqlite_home)
        self.modern = modern
        self.sequence = 0

    def __enter__(self):
        self.process = subprocess.Popen(
            [self.exe], cwd=self.cwd, env=self.env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        )
        self.reader = ThreadPoolExecutor(max_workers=1)
        try:
            if self.modern:
                self.handshake = self.call("server/discover")
            else:
                self.handshake = self.call("initialize", {"protocolVersion": "2025-11-25"})
                self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            return self
        except BaseException:
            self.close()
            raise

    def close(self):
        try:
            self.process.stdin.close()
            self.process.wait(timeout=5)
        finally:
            if self.process.poll() is None:
                self.process.kill()
                self.process.wait()
            self.reader.shutdown()
            self.process.stdout.close()

    def __exit__(self, exc_type, *_):
        self.close()
        if exc_type is None and self.process.returncode != 0:
            raise AssertionError(f"Server exited with code {self.process.returncode}")

    def _send(self, request: dict):
        self.process.stdin.write(json.dumps(request).encode() + b"\n")
        self.process.stdin.flush()

    def request(self, method: str, params: dict | None = None) -> dict:
        self.sequence += 1
        request = {"jsonrpc": "2.0", "id": self.sequence, "method": method}
        if params is not None:
            request["params"] = params
        self._send(request)
        line = self.reader.submit(self.process.stdout.readline).result(timeout=10)
        if not line:
            raise AssertionError(f"Server closed stdout during {method}")
        if len(line) > 8 * 1024 * 1024:
            raise AssertionError(f"{method} response exceeds Codex's 8 MiB transport limit")
        reply = json.loads(line)
        if reply.get("jsonrpc") != "2.0" or reply.get("id") != self.sequence:
            raise AssertionError(f"Unexpected response to {method}: {reply}")
        return reply

    def call(self, method: str, params: dict | None = None) -> dict:
        reply = self.request(method, params)
        if "error" in reply:
            raise AssertionError(reply["error"])
        return reply["result"]

    def snapshot(self) -> dict:
        return self.call("tools/call", {"name": "thread_tree_snapshot", "arguments": {}})


def snapshot(home: Path, sqlite_home: str | Path | None = None) -> dict:
    with Host(home, sqlite_home) as host:
        return host.snapshot()
