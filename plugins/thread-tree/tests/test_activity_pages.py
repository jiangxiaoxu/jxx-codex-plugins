"""Only verified prefixes of the selected owner's paginated rollout contribute activity."""

import json

from test_activity import ActivityFixture, ROOT, OTHER, START, delivery, item, line, preview, received
from test_activity_changes import call, output, state
from test_index import uid


def encode(*records):
    return b"".join(json.dumps(row, ensure_ascii=False).encode() + b"\n" for row in records)


def header(ordinal=0, **meta):
    return line("session_meta", {"id": ROOT, "session_id": ROOT, "history_mode": "paginated", **meta},
                ordinal=ordinal)


def link(page_id, prefix, end):
    return {"thread_id": page_id, "end_ordinal_exclusive": end, "end_byte_offset": len(prefix)}


def zstd(data):
    # Single-segment frame with one raw block. The history offset counts decoded bytes.
    return (bytes.fromhex("28 b5 2f fd a0") + len(data).to_bytes(4, "little")
            + ((len(data) << 3) | 1).to_bytes(3, "little") + data)


class ActivityPageTests(ActivityFixture):
    def setUp(self):
        super().setUp()
        self.current = self.path(f"{ROOT}_{uid(99)}")
        self.db.execute("UPDATE threads SET rollout_path=? WHERE id=?", (str(self.current), ROOT))
        self.db.commit()

    def write_current(self, base, **meta):
        start = base["end_ordinal_exclusive"]
        self.current.write_bytes(encode(header(start, history_base=base, **meta),
                                        delivery(preview(30), 3, ordinal=start + 1)))

    def test_multiple_reverts_replay_only_verified_prefixes_oldest_first(self):
        old = encode(header(subagent_history_start_ordinal=2), delivery(preview(9), ordinal=1),
                     delivery(preview(10, body="中文"), ordinal=2))
        archive = self.home / "archived_sessions" / (self.path(ROOT).name + ".zst")
        archive.parent.mkdir()
        archive.write_bytes(zstd(old + encode(delivery(preview(11), ordinal=3))))
        middle = encode(header(3, history_base=link(ROOT, old, 3)), delivery(preview(20), 2, ordinal=4))
        path = self.home / "sessions/2024/01/01" / self.path(f"{ROOT}_{uid(98)}").name
        path.parent.mkdir(parents=True)
        path.write_bytes(middle + encode(delivery(preview(21), 2, ordinal=5)))
        self.write_current(link(uid(98), middle, 5))
        self.assertEqual(self.read(ROOT), received(ROOT, item(10), item(20, 2), item(30, 3)))

    def test_stop_at_fork_even_when_parent_has_a_different_rollout_id(self):
        parent = encode(header(id=OTHER, session_id=OTHER), delivery(preview(10), ordinal=1))
        self.path(f"{OTHER}_{uid(80)}").write_bytes(parent)
        self.write_current(link(uid(80), parent, 2), forked_from_id=OTHER, forked_from_ordinal_exclusive=2)
        self.assertEqual(self.read(ROOT), received(ROOT, item(30, 3)))

    def test_legacy_fork_from_reverted_parent_stops_at_original_rollout(self):
        parent = encode(header(id=OTHER, session_id=OTHER), delivery(preview(10), ordinal=1))
        inherited = link(uid(80), parent, 2)
        old = encode(header(2, history_base=inherited, forked_from_id=OTHER), delivery(preview(20), 2, ordinal=3))
        self.path(ROOT).write_bytes(old)
        # A reverted child must retain its own prefix before it reaches the original fork.
        self.write_current(link(ROOT, old, 4), forked_from_id=OTHER)
        self.assertEqual(self.read(ROOT), received(ROOT, item(20, 2), item(30, 3)))
        self.db.execute("UPDATE threads SET rollout_path=? WHERE id=?", (str(self.path(ROOT)), ROOT))
        self.db.commit()
        self.assertEqual(self.read(ROOT), received(ROOT, item(20, 2)))

    def test_cross_page_subscription_uses_only_the_retained_call(self):
        old = encode(header(), call("keep", ordinal=1))
        self.path(ROOT).write_bytes(old + encode(call("drop", ordinal=2)))
        self.current.write_bytes(encode(header(2, history_base=link(ROOT, old, 2)),
                                        output("drop", state(), ordinal=3),
                                        output("keep", state(), ms=3, ordinal=4)))
        row = self.read(ROOT)
        self.assertFalse(row["partial"])
        self.assertEqual(row["changes"], [
            {"at": START + 3, "channel": "design", "threadId": None, "target": "/root", "enabled": True},
        ])

    def test_inconsistent_cutoff_discards_the_entire_unverified_prefix(self):
        old = encode(header(), delivery(preview(10), ordinal=1), delivery(preview(11), ordinal=2))
        self.path(ROOT).write_bytes(old)
        for delta, end in [(-1, 3), (1, 3), (0, 2), (0, 4)]:
            with self.subTest(delta=delta, end=end):
                base = link(ROOT, old, end)
                base["end_byte_offset"] += delta
                self.write_current(base)
                self.assertEqual(self.read(ROOT), received(ROOT, item(30, 3), partial=True))

    def test_wrong_owner_ambiguous_file_and_cycles_preserve_only_current_records(self):
        old = encode(header(id=OTHER), delivery(preview(10), ordinal=1))
        self.path(ROOT).write_bytes(old)
        self.write_current(link(ROOT, old, 2))
        expected = received(ROOT, item(30, 3), partial=True)
        self.assertEqual(self.read(ROOT), expected)
        old = encode(header(), delivery(preview(10), ordinal=1))
        self.path(ROOT).write_bytes(old)
        archive = self.home / "archived_sessions" / self.path(ROOT).name
        archive.parent.mkdir()
        archive.write_bytes(old)
        self.write_current(link(ROOT, old, 2))
        self.assertEqual(self.read(ROOT), expected)
        self.write_current(link(uid(99), old, 2))
        self.assertEqual(self.read(ROOT), expected)
