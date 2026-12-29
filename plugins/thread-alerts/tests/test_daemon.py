import json
from threading import Event

from support import Harness
from daemon import Daemon


class TransportTests(Harness):
    def setUp(self):
        super().setUp()
        self.stop = Event()
        self.client = Daemon(self.home)
        self.addCleanup(self.client.close)
        connected = self.reader.submit(self.client.connect, self.stop)
        self.peer = self.accept()
        connected.result(2)

    def test_partial_notification_resumes_during_rpc(self):
        notification = {"method": "turn/completed", "params": {"threadId": "abc"}}
        body = json.dumps(notification).encode()
        self.peer.sock.sendall(bytes([0x01, 12]) + body[:4])
        self.assertEqual(self.client.next(0.05, self.stop), {})

        # Ping between fragments, then time out inside the continuation.
        tail = bytes([0x80, len(body) - 12])
        self.peer.sock.sendall(body[4:12] + b"\x89\x03abc" + tail + body[12:14])
        self.assertEqual(self.client.next(0.1, self.stop), {})
        self.assertEqual(self.peer._read(2), b"\x8a\x83")
        mask = self.peer._read(4)
        self.assertEqual(bytes(x ^ y for x, y in zip(self.peer._read(3), mask)), b"abc")

        result = self.reader.submit(self.client.request, "test", {}, self.stop)
        request = self.peer.receive()
        self.peer.sock.sendall(body[14:])
        self.peer.send({"method": "ignored"})
        self.peer.send({"method": "thread/status/changed"})
        self.peer.send({"id": request["id"], "result": {}})
        self.assertEqual(result.result(2), {})
        self.assertEqual(self.client.drain(), [notification, {"method": "thread/status/changed"}])

    def test_large_frames(self):
        data = {"text": "x" * 80000}
        result = self.reader.submit(self.client.request, "test", data, self.stop)
        request = self.peer.receive()
        self.assertEqual(request["params"], data)
        self.peer.send({"id": request["id"], "result": data})
        self.assertEqual(result.result(2), data)

    def test_cancel_pending_rpc(self):
        result = self.reader.submit(self.client.request, "test", {}, self.stop)
        self.peer.receive()
        self.stop.set()
        with self.assertRaises(InterruptedError):
            result.result(2)
