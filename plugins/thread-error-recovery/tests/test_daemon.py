import json
import os
import socket
import time
import unittest
from uuid import uuid4

from support import Harness


def signal(thread):
    return {"method": "thread/status/changed", "params": {
        "threadId": thread, "status": {"type": "systemError"},
    }}


class TransportTests(Harness):
    def test_fragment_and_ping_across_pending_rpc(self):
        process = self.start()
        peer = self.accept()
        first, second = str(uuid4()), str(uuid4())
        started = time.monotonic()
        peer.send(signal(first))
        # Leave the second notification incomplete as the first check becomes due.
        body = json.dumps(signal(second), separators=(",", ":")).encode()
        peer.sock.sendall(bytes([0x01, 32]) + body[:4])
        request = peer.receive()
        self.assertGreaterEqual(time.monotonic() - started, 0.3)
        self.assertEqual(request["method"], "thread/read")
        self.assertEqual(request["params"]["threadId"], first)
        peer.sock.sendall(body[4:32] + b"\x89\x03abc" + bytes([0x80, len(body) - 32]) + body[32:34])
        self.assertEqual(peer._read(2), b"\x8a\x83")
        mask = peer._read(4)
        self.assertEqual(bytes(x ^ y for x, y in zip(peer._read(3), mask)), b"abc")
        peer.sock.sendall(body[34:])
        peer.send({"method": "ignored"})
        peer.send({"id": request["id"], "result": {"thread": {
            "id": first, "ephemeral": True, "preview": "x" * 80000,
        }}})
        request = peer.receive()
        self.assertEqual(request["method"], "thread/read")
        self.assertEqual(request["params"]["threadId"], second)

        # Stopping must interrupt an unanswered read before the 15s RPC timeout.
        self.assertEqual(self.control(process, "stop")["status"], "stopped")
        peer.expect_closed()

    def test_wrong_home_rejected_then_reconnect(self):
        client = self.start()
        self.accept(wrong_home=True).expect_closed()
        self.accept()
        self.status(client)

    def test_short_daemon_restart(self):
        client = self.start(modern=True)
        peer = self.accept()
        before = self.status(client)
        peer.sock.shutdown(socket.SHUT_RDWR)
        self.status(client, "disconnected")
        self.accept()
        self.assertEqual(self.status(client)["pid"], before["pid"])

    @unittest.skipUnless(os.environ.get("RECOVERY_TEST_OFFLINE") == "1", "60-second offline grace period")
    def test_offline_exit_with_open_panel(self):
        client = self.start(modern=True)
        self.mcp(client, "tools/list")
        peer = self.accept()
        pid = self.status(client)["pid"]
        self.listener.close()
        self.endpoint.unlink(missing_ok=True)
        started = time.monotonic()
        peer.sock.shutdown(socket.SHUT_RDWR)
        self.status(client, "disconnected")
        while True:
            state = self.call(client, "recovery_status")
            elapsed = time.monotonic() - started
            if state["status"] == "stopped":
                self.assertGreaterEqual(elapsed, 59)
                break
            self.assertLess(elapsed, 70, state)
            self.assertEqual(state["pid"], pid)
            time.sleep(1)
        self.mcp(client, "tools/list")
        self.status(client, "stopped")
        self.listen()
        self.mcp(client, "tools/list")
        self.accept()
        self.assertNotEqual(self.status(client)["pid"], pid)
