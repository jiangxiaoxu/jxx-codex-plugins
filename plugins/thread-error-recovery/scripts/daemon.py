"""Sequential app-server RPC and notifications over a local Windows socket."""

import base64
from collections import deque
import ctypes
import hashlib
import json
import os
from pathlib import Path
import select
import socket
import struct
from threading import Event
import time


# CPython on Windows can create AF_UNIX sockets, but cannot encode sockaddr_un.
_AF_UNIX = 1
_winsock = ctypes.WinDLL("ws2_32", use_last_error=True)
_winsock.bind.argtypes = _winsock.connect.argtypes = (
    ctypes.c_size_t, ctypes.c_char_p, ctypes.c_int
)


def open_uds() -> socket.socket:
    return socket.socket(_AF_UNIX, socket.SOCK_STREAM)


def _address_call(operation, sock: socket.socket, path: Path) -> None:
    name = str(path).encode("utf-8")
    if len(name) >= 108 or b"\0" in name:
        raise ValueError("Invalid app-server socket path.")
    address = struct.pack("<H", _AF_UNIX) + name + b"\0"
    if operation(sock.fileno(), address, len(address)) != 0:
        raise ctypes.WinError(ctypes.get_last_error())


def bind_uds(sock: socket.socket, path: Path) -> None:
    _address_call(_winsock.bind, sock, path)


class DaemonError(Exception):
    """An RPC rejection leaves the connection usable."""


class _ReadTimeout(TimeoutError):
    """A polling timeout can resume the same read on the next call."""


class _Deadline:
    def __init__(self, seconds: float, stop: Event | None):
        self.end = time.monotonic() + seconds
        self.stop = stop

    def remaining(self, *, writing=False):
        if self.stop is not None and self.stop.is_set():
            raise InterruptedError()
        seconds = self.end - time.monotonic()
        if seconds <= 0:
            if writing:
                raise TimeoutError("Codex write timed out.")
            raise _ReadTimeout("Codex read timed out.")
        return seconds

    def wait(self, sock: socket.socket, *, writing=False):
        while True:
            seconds = self.remaining(writing=writing)
            if self.stop is not None:
                seconds = min(seconds, 0.2)
            readers, writers = ([], [sock]) if writing else ([sock], [])
            if any(select.select(readers, writers, [sock], seconds)):
                return


_MAX_MESSAGE = 64 * 1024 * 1024
_WEBSOCKET_GUID = b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class Daemon:
    def __init__(self, home: Path):
        self.home = home
        self.started = 0
        self._sock = None
        self._next_id = 0
        self._notifications = deque()
        self._buffer = bytearray()
        self._fragment = None

    def close(self):
        if self._sock is not None:
            self._sock.close()

    def connect(self, stop: Event | None = None):
        self.started = int(time.time())
        deadline = _Deadline(10, stop)
        deadline.remaining()
        path = self.home / "app-server-control" / "app-server-control.sock"
        self._sock = open_uds()
        self._sock.setblocking(False)
        try:
            _address_call(_winsock.connect, self._sock, path)
        except BlockingIOError:
            deadline.wait(self._sock, writing=True)
            error = self._sock.getsockopt(socket.SOL_SOCKET, socket.SO_ERROR)
            if error:
                raise ctypes.WinError(error)
        self._upgrade(deadline)
        server = self._request("initialize", {
            "clientInfo": {"name": "thread_error_recovery", "version": "1"},
            "capabilities": {"experimentalApi": True},
        }, deadline)
        home = server.get("codexHome")
        if not isinstance(home, str) or home.lower() != str(self.home).lower():
            raise ValueError("Codex home mismatch.")
        self._send({"method": "initialized"}, deadline)

    def _upgrade(self, deadline):
        key = base64.b64encode(os.urandom(16))
        self._write(
            b"GET /rpc HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\n"
            b"Connection: Upgrade\r\nSec-WebSocket-Version: 13\r\n"
            b"Sec-WebSocket-Key: " + key + b"\r\n\r\n", deadline
        )
        while (end := self._buffer.find(b"\r\n\r\n")) < 0:
            if len(self._buffer) > 16 * 1024:
                raise ValueError("Oversized Codex WebSocket header.")
            self._fill(len(self._buffer) + 1, deadline)
        status, *lines = bytes(self._buffer[:end]).split(b"\r\n")
        del self._buffer[:end + 4]
        headers = {}
        for line in lines:
            name, value = line.split(b":", 1)
            headers[name.lower()] = value.strip()
        expected = base64.b64encode(hashlib.sha1(key + _WEBSOCKET_GUID).digest())
        if (status.split()[:2] != [b"HTTP/1.1", b"101"]
                or headers.get(b"upgrade", b"").lower() != b"websocket"
                or b"upgrade" not in headers.get(b"connection", b"").lower().replace(b",", b" ").split()
                or headers.get(b"sec-websocket-accept") != expected):
            raise ValueError("Invalid Codex WebSocket handshake.")

    def _write(self, data, deadline):
        remaining = memoryview(data)
        while remaining:
            deadline.wait(self._sock, writing=True)
            sent = self._sock.send(remaining)
            if sent == 0:
                raise ConnectionError("Codex socket closed.")
            remaining = remaining[sent:]

    def _send_frame(self, opcode, data, deadline):
        size = len(data)
        if size < 126:
            length = bytes([0x80 | size])
        elif size <= 65535:
            length = struct.pack("!BH", 0xFE, size)
        else:
            length = struct.pack("!BQ", 0xFF, size)
        mask = os.urandom(4)
        payload = bytes(byte ^ mask[i % 4] for i, byte in enumerate(data))
        self._write(bytes([0x80 | opcode]) + length + mask + payload, deadline)

    def _send(self, message, deadline):
        self._send_frame(1, json.dumps(message, ensure_ascii=False).encode(), deadline)

    def _fill(self, size, deadline):
        while len(self._buffer) < size:
            deadline.wait(self._sock)
            block = self._sock.recv(65536)
            if not block:
                raise ConnectionError("Codex socket closed.")
            self._buffer.extend(block)

    def _receive(self, deadline):
        while True:
            deadline.remaining()
            # Preserve the whole pending frame across Next timeouts, including its header.
            self._fill(2, deadline)
            flags, size = self._buffer[:2]
            final, opcode = flags & 0x80, flags & 0x0F
            if flags & 0x70 or size & 0x80 or opcode not in (0, 1, 8, 9, 10):
                raise ValueError("Unexpected Codex WebSocket frame.")
            if opcode == 8:
                raise ConnectionError("Codex WebSocket closed.")
            if opcode >= 8 and (not final or size > 125):
                raise ValueError("Invalid WebSocket control frame.")
            offset = 2
            if size >= 126:
                offset += 2 if size == 126 else 8
                self._fill(offset, deadline)
                size = int.from_bytes(self._buffer[2:offset], "big")
            if opcode < 8:
                if (opcode == 0) != (self._fragment is not None):
                    raise ValueError("Invalid WebSocket continuation.")
                if size + len(self._fragment or b"") > _MAX_MESSAGE:
                    raise ValueError("Oversized Codex response.")
            self._fill(offset + size, deadline)
            data = self._buffer[offset:offset + size]
            del self._buffer[:offset + size]
            if opcode >= 8:
                if opcode == 9:
                    self._send_frame(10, data, deadline)
                continue
            if self._fragment is not None:
                self._fragment.extend(data)
                data = self._fragment
            if not final:
                self._fragment = data
                continue
            self._fragment = None
            message = json.loads(data.decode())
            if not isinstance(message, dict):
                raise ValueError("Invalid Codex message.")
            if message.get("id") is not None:
                if message.get("method") is None:
                    return message
            elif message.get("method") in ("thread/status/changed", "turn/completed"):
                return message

    def request(self, method: str, params: dict, stop: Event | None = None) -> dict:
        return self._request(method, params, _Deadline(15, stop))

    def _request(self, method, params, deadline):
        self._next_id += 1
        self._send({"id": self._next_id, "method": method, "params": params}, deadline)
        while True:
            message = self._receive(deadline)
            if message.get("id") is None:
                if len(self._notifications) >= 256:
                    raise ValueError("Codex notification queue overflow.")
                self._notifications.append(message)
                continue
            if message["id"] != self._next_id:
                continue
            if message.get("error") is not None:
                raise DaemonError(f"Codex rejected {method}.")
            if not isinstance(message.get("result"), dict):
                raise ValueError("Invalid Codex result.")
            return message["result"]

    def next(self, timeout: float, stop: Event) -> dict:
        if self._notifications:
            return self._notifications.popleft()
        try:
            message = self._receive(_Deadline(timeout, stop))
            return message if message.get("id") is None else {}
        except _ReadTimeout:
            return {}

    def drain(self) -> list[dict]:
        queued = list(self._notifications)
        self._notifications.clear()
        return queued
