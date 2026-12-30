"""Read selected agents' recorded Board activity in an isolated Codex home."""

from contextlib import closing
import json
from pathlib import Path
import tempfile
import unittest

from host import Host
from test_index import add_thread, create_index, spawn, uid


TOOL = "thread_tree_activity"
ROOT, CHILD, OTHER = map(uid, range(1, 4))
START = 1704067200000  # 2024-01-01T00:00:00.000Z


def line(kind, payload, ms=0, **fields):
    return {"timestamp": f"2024-01-01T00:00:00.{ms:03}Z", "type": kind, "payload": payload, **fields}


def preview(number, thread=None, body="private preview"):
    return ("Message Type: CHANNEL_POST\nSender: /root/worker\nChannel: design\n"
            f"Message ID: {uid(number)}\nThread ID: {uid(thread if thread is not None else number)}\nPayload:\n{body}")


def delivery(text, ms=1, recipient="/root", **fields):
    return line("response_item", {
        "type": "agent_message", "recipient": recipient, "author": "/root/worker",
        "content": [{"type": "input_text", "text": text}],
    }, ms, **fields)


def item(number, ms=1, thread=None):
    return {"id": uid(number), "threadId": uid(thread if thread is not None else number), "receivedAt": START + ms}


def unavailable(target):
    return {"agentId": target, "partial": True, "unavailable": True, "items": [], "changes": []}


def received(target, *items, partial=False):
    return {"agentId": target, "partial": partial, "items": list(items), "changes": []}


class ActivityFixture(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        (self.home / "sessions").mkdir()
        self.db = self.enterContext(closing(create_index(self.home)))
        add_thread(self.db, ROOT, rollout_path=str(self.path(ROOT)))
        spawn(self.db, ROOT, CHILD, agent_path="/root/child", rollout_path=str(self.path(CHILD)))
        add_thread(self.db, OTHER)
        self.db.commit()
        self.host = self.enterContext(Host(self.home))

    def path(self, target):
        return self.home / "sessions" / f"rollout-2024-01-01T00-00-00-{target}.jsonl"

    def write(self, target, *records, **meta):
        header = line("session_meta", {"id": target, "session_id": ROOT, **meta})
        with self.path(target).open("w", encoding="utf-8", newline="\n") as stream:
            for record in (header, *records):
                stream.write((record if isinstance(record, str) else json.dumps(record)) + "\n")

    def batch(self, targets, root=ROOT, through=START + 3):
        result = self.host.call("tools/call", {
            "name": TOOL, "arguments": {"rootId": root, "agentIds": targets, "through": through},
        })
        self.assertNotIn("private preview", json.dumps(result))
        self.assertNotIn("rollout-2024", json.dumps(result))
        self.assertFalse(result.get("isError"), result.get("content"))
        rows = result["structuredContent"]["results"]
        self.assertCountEqual([row["agentId"] for row in rows], targets)
        return {row["agentId"]: row for row in rows}

    def read(self, target, **options):
        return self.batch([target], **options)[target]

    def assert_unavailable(self, target, root=ROOT):
        self.assertEqual(self.read(target, root=root), unavailable(target))


class ActivityTests(ActivityFixture):
    def test_root_and_child_match_recipient_deduplicate_and_respect_snapshot_time(self):
        self.write(ROOT,
                   delivery(preview(10, body=preview(90))),
                   delivery(preview(10), 2),
                   delivery(preview(11, thread=10), 3),
                   delivery(preview(12), 4))
        self.write(CHILD,
                   delivery(preview(20)),
                   delivery(preview(21), recipient="/root/child"),
                   delivery(preview(22), recipient="/root/child/grandchild"))
        self.assertEqual(self.read(ROOT, through=0), received(ROOT))
        data = self.read(ROOT)
        self.assertIs(data["partial"], False)
        self.assertCountEqual(data["items"], [item(10), item(11, 3, thread=10)])
        self.assertEqual(self.read(CHILD), received(CHILD, item(21)))
        self.assertEqual(len(self.read(ROOT, through=253402300799999)["items"]), 3)

    def test_full_batch_isolates_unavailable_nodes_and_duplicate_deliveries_by_agent(self):
        self.write(ROOT, delivery(preview(10)))
        self.write(CHILD, delivery(preview(10), 2, recipient="/root/child"))
        missing = uid(4)
        spawn(self.db, ROOT, missing, agent_path="/root/missing", rollout_path=str(self.path(missing)))
        self.db.commit()
        targets = [OTHER, CHILD, missing, ROOT, *map(uid, range(5, 17))]
        rows = self.batch(targets)
        self.assertEqual(rows.pop(ROOT), received(ROOT, item(10)))
        self.assertEqual(rows.pop(CHILD), received(CHILD, item(10, 2)))
        for target, row in rows.items():
            self.assertEqual(row, unavailable(target))
        self.assertIn("roots", self.host.snapshot()["structuredContent"])

    def test_quoted_headers_and_other_message_types_are_not_deliveries(self):
        quoted = delivery(preview(10))
        quoted["payload"].update(type="message", role="user")
        self.write(ROOT, quoted, delivery("Message Type: MESSAGE\nSender: /root/worker\nPayload:\n" + preview(11)),
                   line("event_msg", {"type": "agent_message", "message": preview(12)}))
        self.assertEqual(self.read(ROOT), received(ROOT))

    def test_inherited_records_stay_out_of_child_history(self):
        def child(number, **fields):
            return delivery(preview(number), recipient="/root/child", **fields)

        self.write(CHILD, child(10, ordinal=1), child(11, ordinal=2),
                   child(12, ordinal=3, metadata={"inherited_user_message": True}), child(13),
                   subagent_history_start_ordinal=2)
        self.assertEqual(self.read(CHILD), received(CHILD, item(11), partial=True))

    def test_fork_without_ordinals_starts_at_its_own_settings_event(self):
        def settings(owner):
            return line("event_msg", {"type": "thread_settings_applied", "thread_id": owner})

        self.write(ROOT, settings(OTHER), delivery(preview(10)), settings(ROOT), delivery(preview(11)),
                   forked_from_id=OTHER)
        self.assertEqual(self.read(ROOT)["items"], [item(11)])

    def test_partial_history_preserves_verifiable_deliveries(self):
        self.write(ROOT, delivery(preview(10)), '{"broken":', delivery(preview(11), 2))
        data = self.read(ROOT)
        self.assertIs(data["partial"], True)
        self.assertCountEqual(data["items"], [item(10), item(11, 2)])
        self.write(ROOT, delivery(preview(12), ordinal=4),
                   history_base={"thread_id": OTHER, "end_ordinal_exclusive": 4, "end_byte_offset": 1024})
        self.assertEqual(self.read(ROOT), received(ROOT, item(12), partial=True))
        self.write(ROOT, delivery(preview(13, thread=10).replace(uid(13), "invalid")),
                   delivery(preview(14, thread=10).replace(uid(10), "invalid")),
                   delivery(preview(15).replace("/root/worker", "/root/other")))
        self.assertEqual(self.read(ROOT), received(ROOT, partial=True))
        self.assertIn("roots", self.host.snapshot()["structuredContent"])

    def test_missing_path_missing_file_and_wrong_session_owner(self):
        self.assert_unavailable(OTHER, OTHER)
        self.assert_unavailable(ROOT)
        for meta in ({"id": OTHER}, {"session_id": OTHER}, {"agent_path": "/root/other"}):
            with self.subTest(meta=meta):
                self.write(CHILD, delivery(preview(10), recipient="/root/child"), **meta)
                self.assert_unavailable(CHILD)
        self.assertIn("roots", self.host.snapshot()["structuredContent"])

    def test_concatenated_history_stops_at_the_second_session_header(self):
        self.write(ROOT, delivery(preview(10)), line("session_meta", {"id": OTHER, "session_id": OTHER}),
                   delivery(preview(11), 2))
        self.assertEqual(self.read(ROOT), received(ROOT, item(10), partial=True))

    def test_membership_and_visibility_checked_again_on_each_request(self):
        nested = uid(4)
        spawn(self.db, CHILD, nested, agent_path="/root/child/nested", rollout_path=str(self.path(nested)))
        self.db.commit()
        self.write(nested, delivery(preview(10), recipient="/root/child/nested"))
        self.assertEqual(self.read(nested)["items"], [item(10)])
        self.assert_unavailable(nested, OTHER)
        self.assert_unavailable(nested, CHILD)
        self.assert_unavailable(nested, nested)
        for hidden in (ROOT, CHILD, nested):
            with self.subTest(archived=hidden):
                self.db.execute("UPDATE threads SET archived=(id=?)", (hidden,))
                self.db.commit()
                self.assert_unavailable(nested)
        self.db.execute("UPDATE threads SET archived=0, attached_thread_parent_id=? WHERE id=?", (ROOT, CHILD))
        self.db.execute("UPDATE threads SET archived=0 WHERE id=?", (nested,))
        self.db.commit()
        self.assert_unavailable(nested)

    def test_invalid_requests_are_parameter_errors(self):
        args = {"rootId": ROOT, "agentIds": [CHILD], "through": START}
        invalid = [{k: v for k, v in args.items() if k != missing} for missing in args]
        invalid.extend([{}, [], dict(args, path="override"), dict(args, rootId="/root")])
        invalid.extend(dict(args, agentIds=value) for value in (
            None, [], CHILD, [None], [ROOT, "/root/child"], [CHILD, CHILD], list(map(uid, range(1, 18))),
        ))
        invalid.extend(dict(args, through=value) for value in (True, "2", 1.5, -1, 253402300800000, 2**64))
        for arguments in invalid:
            with self.subTest(arguments=arguments):
                reply = self.host.request("tools/call", {"name": TOOL, "arguments": arguments})
                self.assertEqual(reply["error"]["code"], -32602)
