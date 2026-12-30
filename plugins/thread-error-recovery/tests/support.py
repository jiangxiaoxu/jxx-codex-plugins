"""Isolated MCP processes and a minimal app-server WebSocket peer for Windows."""

import base64
from concurrent.futures import ThreadPoolExecutor
import ctypes
import hashlib
from http.client import parse_headers
import json
import os
from pathlib import Path
import select
import shutil
import socket
import subprocess
import tempfile
import time
import unittest

PLUGIN = Path(__file__).resolve().parents[1]
TIMEOUT = 10
MANIFEST = Path(".codex-plugin/plugin.json")
EXE = Path("bin/Thread-Error-Recovery.exe")

# Windows CPython cannot encode sockaddr_un.
_bind = ctypes.WinDLL("ws2_32", use_last_error=True).bind
_bind.argtypes = (ctypes.c_size_t, ctypes.c_char_p, ctypes.c_int)

# Windows CPython's socket.accept() cannot decode the AF_UNIX peer address.
# Ask Winsock for just the connected socket.
_accept = ctypes.WinDLL("ws2_32", use_last_error=True).accept
_accept.argtypes = (ctypes.c_size_t, ctypes.c_void_p, ctypes.c_void_p)
_accept.restype = ctypes.c_size_t


class Peer:
    def __init__(self, sock, reader):
        self.sock = sock
        self.reader = reader

    def send(self, message: dict) -> None:
        body = json.dumps(message).encode()
        size = len(body)
        if size < 126:
            header = bytes([0x81, size])
        elif size < 65536:
            header = b"\x81\x7e" + size.to_bytes(2, "big")
        else:
            header = b"\x81\x7f" + size.to_bytes(8, "big")
        self.sock.sendall(header + body)

    def _read(self, size: int) -> bytes:
        data = self.reader.read(size)
        if len(data) != size:
            raise EOFError("Plugin closed the app-server connection")
        return data

    def receive(self) -> dict:
        opcode, length = self._read(2)
        if opcode != 0x81 or not length & 0x80:
            raise AssertionError("Expected one masked WebSocket text frame")
        size = length & 0x7f
        if size >= 126:
            size = int.from_bytes(self._read(2 if size == 126 else 8), "big")
        mask = self._read(4)
        return json.loads(bytes(b ^ mask[i % 4] for i, b in enumerate(self._read(size))))

    def expect_closed(self):
        try:
            if self.reader.read(1):
                raise AssertionError("Unexpected traffic after shutdown")
        except ConnectionResetError:
            pass


class Harness(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="ta-")
        self.home = Path(temp.name)

        def cleanup_home():
            # Windows can keep the executable mapped briefly after listener shutdown.
            deadline = time.monotonic() + 2
            while True:
                try:
                    temp.cleanup()
                    return
                except PermissionError as error:
                    if Path(error.filename or "").name != EXE.name or time.monotonic() >= deadline:
                        raise
                    time.sleep(0.05)

        self.addCleanup(cleanup_home)
        control = self.home / "app-server-control"
        control.mkdir()
        self.endpoint = control / "app-server-control.sock"
        self.listen()
        self.reader = self.enterContext(ThreadPoolExecutor(max_workers=1))
        self.sequence = 0
        self.configure(True)
        self.clients = []
        self.root = self.install("plugin", json.loads((PLUGIN / MANIFEST).read_bytes())["version"])

    def listen(self):
        self.listener = self.enterContext(socket.socket(1, socket.SOCK_STREAM))
        path = str(self.endpoint).encode()
        self.assertLess(len(path), 108)
        address = b"\x01\x00" + path + b"\x00"
        if _bind(self.listener.fileno(), address, len(address)) != 0:
            raise ctypes.WinError(ctypes.get_last_error())
        self.listener.listen(8)

    def configure(self, enabled):
        data = "" if enabled is None else (
            '[plugins."thread-error-recovery@jxx-codex-plugins"]\n'
            f'enabled = {str(enabled).lower()}\n'
        )
        (self.home / "config.toml").write_text(data, encoding="utf-8")

    def tearDown(self):
        # Keep the simulated socket open until the independent listener exits.
        stopped = False
        try:
            for client in reversed(self.clients):
                if client.poll() is None and not client.stdin.closed:
                    result = self.control(client, "stop")
                    self.assertEqual(result["status"], "stopped", result)
                    stopped = True
                    break
        finally:
            if not stopped:
                self.configure(False)
                time.sleep(2)  # Even if all clients died, allow the config poll to run.

    def install(self, name: str, version: str) -> Path:
        root = self.home / name
        (root / MANIFEST).parent.mkdir(parents=True)
        manifest = json.loads((PLUGIN / MANIFEST).read_bytes())
        manifest["version"] = version
        (root / MANIFEST).write_text(json.dumps(manifest), encoding="utf-8")
        shutil.copyfile(PLUGIN / ".mcp.json", root / ".mcp.json")
        (root / EXE).parent.mkdir()
        shutil.copyfile(PLUGIN / EXE, root / EXE)
        return root

    def start(self, root: Path | None = None, cwd: Path | None = None, *, modern=False, job=None) -> subprocess.Popen:
        root = root or self.root
        manifest = json.loads((root / MANIFEST).read_bytes())
        entry = json.loads((root / manifest["mcpServers"]).read_bytes())["mcpServers"]["thread-error-recovery"]
        self.assertEqual(Path(entry["command"]), EXE)
        self.assertIn("CODEX_HOME", entry["env_vars"])
        env = {**os.environ, **entry.get("env", {}), "CODEX_HOME": str(self.home), "CODEX_SQLITE_HOME": str(self.home)}
        env.pop("CODEX_THREAD_ID", None)
        process = self.enterContext(subprocess.Popen(
            [root / entry["command"], *entry.get("args", [])], cwd=cwd or root / entry["cwd"], env=env,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
        ))
        self.addCleanup(process.kill)
        if job is not None:
            kernel = ctypes.WinDLL("kernel32", use_last_error=True)
            if not kernel.AssignProcessToJobObject(ctypes.c_void_p(job), ctypes.c_void_p(process._handle)):
                raise ctypes.WinError(ctypes.get_last_error())
        if modern:
            self.assertEqual(entry["env"]["CODEX_MCP_PROTOCOL_VERSION"], "2026-07-28")
            init = self.mcp(process, "server/discover")
            self.assertEqual(init["resultType"], "complete")
            self.assertIn("2026-07-28", init["supportedVersions"])
            info = init["_meta"]["io.modelcontextprotocol/serverInfo"]
        else:
            init = self.mcp(process, "initialize", {
                "protocolVersion": "2025-11-25", "capabilities": {},
                "clientInfo": {"name": "test", "version": "1"},
            })
            info = init["serverInfo"]
            print('{"jsonrpc":"2.0","method":"notifications/initialized"}', file=process.stdin, flush=True)
        self.clients.append(process)
        self.assertEqual(info["name"], "thread-error-recovery")
        self.assertEqual(info["version"], manifest["version"])
        self.assertIn("tools", init["capabilities"])
        self.assertIn("resources", init["capabilities"])
        return process

    def mcp(self, process, method: str, params: dict | None = None, *, error=None) -> dict:
        self.sequence += 1
        message = {"jsonrpc": "2.0", "id": self.sequence, "method": method, "params": params or {}}
        print(json.dumps(message), file=process.stdin, flush=True)
        line = self.reader.submit(process.stdout.readline).result(TIMEOUT)
        if not line:
            process.wait(TIMEOUT)
            self.fail(f"Missing MCP response to {method}: {process.stderr.read()}")
        reply = json.loads(line)
        self.assertEqual(reply["id"], self.sequence)
        if error is not None:
            self.assertEqual(reply["error"]["code"], error)
            return reply["error"]
        self.assertIsInstance(reply.get("result"), dict, reply)
        return reply["result"]

    def ping(self, process):
        self.mcp(process, "ping")

    def call(self, process, name, **arguments):
        result = self.mcp(process, "tools/call", {"name": name, "arguments": arguments})
        self.assertFalse(result.get("isError"), result)
        return result["structuredContent"]

    def control(self, process, action):
        return self.call(process, "recovery_control", action=action)

    def status(self, process, expected="listening"):
        deadline = time.monotonic() + TIMEOUT
        while True:
            result = self.call(process, "recovery_status")
            if result["status"] == expected:
                return result
            self.assertLess(time.monotonic(), deadline, result)
            time.sleep(0.1)

    def exit_process(self, process):
        process.stdin.close()
        process.wait(TIMEOUT)
        errors = self.reader.submit(process.stderr.read).result(TIMEOUT)
        self.assertEqual(process.returncode, 0, errors)
        self.assertEqual(errors, "")
        self.assertEqual(self.reader.submit(process.stdout.read).result(TIMEOUT), "")

    def assert_standby(self):
        self.assertFalse(select.select([self.listener], [], [], 0.6)[0], "Extra daemon connection")

    def accept(self, wrong_home=False) -> Peer:
        self.assertTrue(select.select([self.listener], [], [], TIMEOUT)[0], "No daemon connection")
        handle = _accept(self.listener.fileno(), None, None)
        if handle == ctypes.c_size_t(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        sock = self.enterContext(socket.socket(self.listener.family, socket.SOCK_STREAM, fileno=handle))
        sock.settimeout(TIMEOUT)
        reader = self.enterContext(sock.makefile("rb"))
        self.assertEqual(reader.readline(), b"GET /rpc HTTP/1.1\r\n")
        key = parse_headers(reader)["Sec-WebSocket-Key"]
        digest = hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()
        sock.sendall(
            b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            b"Sec-WebSocket-Accept: " + base64.b64encode(digest) + b"\r\n\r\n"
        )
        peer = Peer(sock, reader)
        init = peer.receive()
        self.assertEqual(init["method"], "initialize")
        home = str(self.home) + ("-wrong" if wrong_home else "")
        peer.send({"id": init["id"], "result": {"codexHome": home}})
        if not wrong_home:
            self.assertEqual(peer.receive()["method"], "initialized")
        return peer
