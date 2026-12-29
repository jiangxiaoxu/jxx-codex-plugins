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
import sys
import tempfile
import unittest

PLUGIN = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PLUGIN / "scripts"))
from daemon import bind_uds, open_uds


TIMEOUT = 10
MANIFEST = Path(".codex-plugin/plugin.json")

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


class Harness(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="ta-")))
        control = self.home / "app-server-control"
        control.mkdir()
        self.listener = self.enterContext(open_uds())
        bind_uds(self.listener, control / "app-server-control.sock")
        self.listener.listen(8)
        self.reader = self.enterContext(ThreadPoolExecutor(max_workers=1))
        self.sequence = 0

    def install(self, name: str, version: str) -> Path:
        root = self.home / name
        (root / MANIFEST).parent.mkdir(parents=True)
        manifest = json.loads((PLUGIN / MANIFEST).read_bytes())
        manifest["version"] = version
        (root / MANIFEST).write_text(json.dumps(manifest), encoding="utf-8")
        shutil.copyfile(PLUGIN / ".mcp.json", root / ".mcp.json")
        shutil.copytree(PLUGIN / "scripts", root / "scripts", ignore=shutil.ignore_patterns("__pycache__"))
        return root

    def start(self, root: Path, cwd: Path | None = None) -> subprocess.Popen:
        manifest = json.loads((root / MANIFEST).read_bytes())
        entry = json.loads((root / manifest["mcpServers"]).read_bytes())["mcpServers"]["thread-error-recovery"]
        args = entry["args"]
        if cwd is not None:
            args[-1] = str(root / args[-1])
        env = dict(os.environ, CODEX_HOME=str(self.home), CODEX_SQLITE_HOME=str(self.home))
        env.pop("CODEX_THREAD_ID", None)
        process = self.enterContext(subprocess.Popen(
            [entry["command"], *args], cwd=cwd or root / entry["cwd"], env=env,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
        ))
        self.addCleanup(process.kill)
        init = self.mcp(process, "initialize", {"protocolVersion": "2025-11-25"})
        self.assertEqual(init["serverInfo"]["name"], "thread-error-recovery")
        self.assertEqual(init["serverInfo"]["version"], manifest["version"])
        print('{"jsonrpc":"2.0","method":"notifications/initialized"}', file=process.stdin, flush=True)
        return process

    def mcp(self, process, method: str, params: dict | None = None) -> dict:
        self.sequence += 1
        message = {"jsonrpc": "2.0", "id": self.sequence, "method": method, "params": params or {}}
        print(json.dumps(message), file=process.stdin, flush=True)
        line = self.reader.submit(process.stdout.readline).result(TIMEOUT)
        if not line:
            process.wait(TIMEOUT)
            self.fail(f"Missing MCP response to {method}: {process.stderr.read()}")
        reply = json.loads(line)
        self.assertEqual(reply["id"], self.sequence)
        self.assertIsInstance(reply.get("result"), dict, reply)
        return reply["result"]

    def ping(self, process):
        self.mcp(process, "ping")

    def exit_process(self, process, allow_errors=False) -> str:
        process.wait(TIMEOUT)
        errors = process.stderr.read()
        self.assertEqual(process.returncode, 0, errors)
        if not allow_errors:
            self.assertEqual(errors, "")
        self.assertEqual(process.stdout.read(), "")
        return errors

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
