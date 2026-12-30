"""Board reads require matching tool results from the selected agent's own history."""

import json

from test_activity import ActivityFixture, CHILD, ROOT, START, line, received
from test_activity_changes import SUBSCRIBE, call, output, state
from test_activity_pages import encode, header, link
from test_index import uid


POST = f'text(await tools.collaboration__read_post({{message_id: "{uid(11)}"}}))'
THREAD = f"text(await tools.collaboration__read_thread({{thread_id: '{uid(10)}', limit: 1}}))"
BODY = "private preview 🐾"


def metadata(number, thread=10):
    return {"message_id": uid(number), "thread_id": uid(thread), "channel_name": "design",
            "author": "/root/worker", "created_at": "2024-01-01T00:00:00Z"}


def post(number=11, **fields):
    return {**metadata(number), "text": BODY, "n_chars": len(BODY), "next_offset_chars": len(BODY), **fields}


def excerpt(number, truncated=False, thread=10):
    return {**metadata(number, thread), "text_preview": BODY, "n_chars": len(BODY) + int(truncated),
            "truncated": truncated}


def page(*replies, cursor=None):
    return {"root_post": excerpt(10), "results": replies, "n_returned": len(replies),
            "has_more": cursor is not None, "next_cursor": cursor}


def direct(key, name, **arguments):
    return line("response_item", {
        "type": "function_call", "namespace": "collaboration", "name": name,
        "call_id": key, "arguments": json.dumps(arguments),
    }, 1)


def result(key, data, ms=2):
    return line("response_item", {
        "type": "function_call_output", "call_id": key, "output": json.dumps(data),
    }, ms)


def event(number, source="post", ms=2, partial=False):
    return {"at": START + ms, "id": uid(number), "threadId": uid(10), "source": source, "partial": partial}


class ActivityReadTests(ActivityFixture):
    def test_mixed_cell_reports_only_retrieved_ids_at_confirmation_time(self):
        thread = page(excerpt(12, truncated=True), cursor="AAAAAQ")
        self.write(ROOT, call("mixed", "; ".join([POST, SUBSCRIBE, THREAD])),
                   output("mixed", json.dumps(post()), state(), json.dumps(thread)))
        self.assertNotIn("reads", self.read(ROOT, through=START + 1))
        row = self.read(ROOT, through=START + 2)
        self.assertEqual(row, dict(received(ROOT), reads=[
            event(11), event(10, "thread"), event(12, "thread", partial=True),
        ], changes=[{"at": START + 2, "channel": "design", "threadId": None, "target": "/root", "enabled": True}]))

    def test_direct_results_match_call_and_requested_id_and_distinguish_final_slice(self):
        # The last slice reaches n_chars, but omits the first two characters.
        end = len(BODY) + 2
        self.write(CHILD,
                   direct("post", "read_post", message_id=uid(11), offset_chars=2),
                   direct("thread", "read_thread", thread_id=uid(10)),
                   direct("wrong-post", "read_post", message_id=uid(12)),
                   direct("wrong-thread", "read_thread", thread_id=uid(13)),
                   result("wrong-post", post()), result("wrong-thread", page(excerpt(13))),
                   result("thread", page()), result("post", post(n_chars=end, next_offset_chars=end), ms=3))
        self.assertEqual(self.read(CHILD)["reads"], [event(10, "thread"), event(11, ms=3, partial=True)])

    def test_slices_match_offsets_independently_of_tool_output_order(self):
        args = json.dumps({"message_id": uid(11), "offset_chars": 3})
        code = POST + f"; text(await tools.collaboration__read_post({args}))"
        last = json.dumps(post(text=BODY[3:]))
        first = json.dumps(post(text=BODY[:3], next_offset_chars=3))
        self.write(ROOT, call("parts", code), output("parts", last, last, first),
                   call("wrong", POST), output("wrong", last, ms=3))
        row = self.read(ROOT)
        self.assertEqual(row["reads"], [event(11, partial=True)] * 2)
        self.assertTrue(row["partial"])

    def test_no_result_or_unrelated_calls_do_not_establish_reads(self):
        body = json.dumps(post())
        undated = output("undated", body)
        del undated["timestamp"]
        foreign = direct("foreign", "read_post", message_id=uid(11))
        foreign["payload"]["namespace"] = "other"
        self.write(ROOT, output("orphan", body), call("pending", POST), output("different", body),
                   call("silent", POST), output("silent"), call("undated", POST), undated,
                   foreign, result("foreign", post()), call("mismatch", POST), result("mismatch", post()),
                   call("search", "text(await tools.collaboration__search_posts({}))"), output("search", body),
                   call("example", f"// {POST}\n/* {POST} */ text('{POST}')"), output("example", body),
                   call("other-kind", THREAD), output("other-kind", body))
        self.assertNotIn("reads", self.read(ROOT))

    def test_quoted_malformed_or_mismatched_outputs_are_not_evidence(self):
        body = json.dumps(post())
        for code, text in (
            (POST, "quoted " + body), (POST, json.dumps({"text": body})), (POST, body[:-1]),
            (POST, json.dumps(metadata(11))), (POST, json.dumps(post(12))),
            (POST, json.dumps(post(thread_id="invalid"))), (POST, json.dumps(post(text=None))),
            (POST, json.dumps(post(text="", next_offset_chars=0))),
            (POST, json.dumps(post(created_at="2024-01-01T00:00:01Z"))),
            (POST.replace(f'"{uid(11)}"', "id"), body),
            (THREAD, json.dumps(dict(page(), n_returned=1))),
            (THREAD, json.dumps(dict(page(), root_post=excerpt(12, thread=12)))),
            (THREAD, json.dumps(dict(page(), root_post=excerpt(11)))),
        ):
            with self.subTest(code=code, text=text):
                self.write(ROOT, call("example", code), output("example", text))
                self.assertNotIn("reads", self.read(ROOT))

    def test_conflicting_output_identity_and_reversed_time_are_ignored(self):
        records = [call("late", POST, ms=3), output("late", json.dumps(post()), ms=2)]
        for key, value in (("name", "read_thread"), ("namespace", "other")):
            reply = result(key, post())
            reply["payload"][key] = value
            records.extend([direct(key, "read_post", message_id=uid(11)), reply])
        self.write(ROOT, *records)
        self.assertNotIn("reads", self.read(ROOT))

    def test_reply_from_another_discussion_is_never_attributed_to_this_page(self):
        self.write(ROOT, call("thread", THREAD), output("thread", json.dumps(page(excerpt(12, thread=13)))))
        self.assertNotIn(uid(12), [entry["id"] for entry in self.read(ROOT).get("reads", [])])

    def test_neither_half_of_the_pair_can_be_inherited_or_confirmed_twice(self):
        body = json.dumps(post())
        self.write(CHILD, call("prefix", POST, ordinal=1), output("prefix", body, ordinal=2),
                   call("copy", POST, ordinal=3),
                   output("copy", body, ordinal=4, metadata={"inherited_user_message": True}),
                   call("own", POST, ordinal=5), output("own", body, ordinal=6), output("own", body, ms=3, ordinal=7),
                   subagent_history_start_ordinal=2)
        self.assertEqual(self.read(CHILD)["reads"], [event(11)])

    def test_cross_page_output_requires_a_call_in_the_retained_prefix(self):
        old = encode(header(), call("keep", POST, ordinal=1))
        self.path(ROOT).write_bytes(old + encode(call("drop", THREAD, ordinal=2)))
        current = self.path(f"{ROOT}_{uid(99)}")
        current.write_bytes(encode(header(2, history_base=link(ROOT, old, 2)),
                                   output("drop", json.dumps(page()), ordinal=3),
                                   output("keep", json.dumps(post()), ms=3, ordinal=4)))
        self.db.execute("UPDATE threads SET rollout_path=? WHERE id=?", (str(current), ROOT))
        self.db.commit()
        self.assertEqual(self.read(ROOT)["reads"], [event(11, ms=3)])

    def test_cap_counts_each_returned_message_and_flags_incomplete_history(self):
        data = page(*(excerpt(i) for i in range(11, 61)))
        records = []
        for i in range(197):  # 197 pages of 51 posts exceed the 10,000-event limit.
            records.extend([direct(str(i), "read_thread", thread_id=uid(10), limit=50), result(str(i), data)])
        self.write(ROOT, *records)
        row = self.read(ROOT)
        self.assertTrue(row["partial"])
        self.assertEqual(len(row["reads"]), 10_000)
