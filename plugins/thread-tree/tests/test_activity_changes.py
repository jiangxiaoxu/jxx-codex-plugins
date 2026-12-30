"""Confirmed Board subscription operations in an agent's own rollout."""

import json

from test_activity import ActivityFixture, CHILD, ROOT, START, line, received
from test_index import uid


SUBSCRIBE = 'text(await tools.collaboration__subscribe({channel_name: "design"}))'


def call(key, code=SUBSCRIBE, ms=1, **fields):
    return line("response_item", {
        "type": "custom_tool_call", "name": "exec", "call_id": key, "input": code,
    }, ms, **fields)


def output(key, *texts, ms=2, **fields):
    return line("response_item", {
        "type": "custom_tool_call_output", "call_id": key,
        "output": [{"type": "input_text", "text": text} for text in texts],
    }, ms, **fields)


def state(**fields):
    return json.dumps({"channel_name": "design", "thread_id": None, "target_agent": "/root",
                       "enabled": True, "last_message_id": None, **fields})


class ActivityChangeTests(ActivityFixture):
    def test_confirmation_time_and_delegated_thread_changes(self):
        target = {"thread_id": uid(10), "target_agent": "/root/child"}
        args = json.dumps(target)
        self.write(ROOT,
                   call("start", SUBSCRIBE + f"; text(await tools.collaboration__subscribe({args}))"),
                   output("start", "other tool output", state(), state(**target, last_message_id=uid(11))),
                   call("stop", f"text(await tools.collaboration__unsubscribe({args}))", ms=3),
                   output("stop", state(**target, enabled=False, last_message_id=uid(12)), ms=4))
        channel = {"at": START + 2, "channel": "design", "threadId": None, "target": "/root", "enabled": True}
        thread = dict(channel, threadId=uid(10), target="/root/child")
        self.assertEqual(self.read(ROOT, through=START + 1)["changes"], [])
        self.assertEqual(self.read(ROOT)["changes"], [channel, thread])
        result = self.read(ROOT, through=START + 4)
        self.assertEqual(result["agentId"], ROOT)
        self.assertFalse(result["partial"])
        self.assertEqual(result["changes"], [channel, thread, dict(thread, at=START + 4, enabled=False)])

    def test_direct_function_call_uses_the_confirmed_state(self):
        def cancel(key):
            return line("response_item", {
                "type": "function_call", "call_id": key, "namespace": "collaboration",
                "name": "unsubscribe", "arguments": json.dumps({"channel_name": "design"}),
            }, 1)

        def result(key, target):
            return line("response_item", {
                "type": "function_call_output", "call_id": key, "output": state(target_agent=target, enabled=False),
            }, 2)

        self.write(CHILD, cancel("off"), cancel("wrong"), result("wrong", "/root"), result("off", "/root/child"))
        self.assertEqual(self.read(CHILD)["changes"], [
            {"at": START + 2, "channel": "design", "threadId": None, "target": "/root/child", "enabled": False},
        ])

    def test_missing_confirmation_time_cannot_be_replaced_by_the_call_time(self):
        undated = output("undated", state())
        del undated["timestamp"]
        self.write(ROOT, call("undated"), undated, call("later", ms=2), output("later", state(), ms=3))
        result = self.read(ROOT)
        self.assertTrue(result["partial"])
        self.assertEqual(result["changes"], [
            {"at": START + 3, "channel": "design", "threadId": None, "target": "/root", "enabled": True},
        ])

    def test_discarded_subscription_results_leave_the_timeline_partial(self):
        for operation in ("subscribe", "unsubscribe"):
            with self.subTest(operation=operation):
                code = f'await tools.collaboration__{operation}({{channel_name: "design"}})'
                self.write(ROOT, call("silent", code), output("silent"))
                self.assertEqual(self.read(ROOT), dict(received(ROOT, partial=True), unconfirmed=[{
                    "at": START + 1, "subscribe": operation == "subscribe", "unsubscribe": operation == "unsubscribe",
                }]))
                self.assertEqual(self.read(ROOT, through=START), received(ROOT))

    def test_one_confirmation_for_two_calls_retains_only_the_known_change(self):
        code = SUBSCRIBE + '; await tools.collaboration__subscribe({channel_name: "review"}); text("done")'
        self.write(ROOT, call("pair", code), output("pair", state(), "done"))
        result = self.read(ROOT)
        self.assertTrue(result["partial"])
        self.assertEqual(result["changes"], [
            {"at": START + 2, "channel": "design", "threadId": None, "target": "/root", "enabled": True},
        ])

    def test_only_a_matching_subscription_call_can_confirm_once(self):
        self.write(ROOT,
                   output("orphan", state(), ms=1),
                   call("failed"), output("failed", "Error: channel missing", ms=1),
                   call("pending"), output("wrong-id", state(), ms=1),
                   call("ok", ms=2), output("ok", state()), output("ok", state(), ms=3))
        self.assertEqual(self.read(ROOT)["changes"], [
            {"at": START + 2, "channel": "design", "threadId": None, "target": "/root", "enabled": True},
        ])

    def test_printing_an_example_is_not_a_subscription(self):
        for example in ("", f"// {SUBSCRIBE}\n", f"/* {SUBSCRIBE} */", f"const example = '{SUBSCRIBE}';"):
            with self.subTest(example=example):
                self.write(ROOT, call("print", example + f"text({state()})"), output("print", state()))
                result = self.read(ROOT)
                self.assertNotIn("unavailable", result)
                self.assertEqual(result["changes"], [])
                self.assertNotIn("unconfirmed", result)

    def test_quoted_or_invalid_results_are_not_confirmations(self):
        for text in ("quoted " + state(), json.dumps({"text": state()}), state(enabled=False),
                     state(enabled="true"), state(target_agent="child"), state(channel_name=""),
                     state(thread_id="invalid"), state(last_message_id="invalid")):
            with self.subTest(text=text):
                self.write(ROOT, call("test"), output("test", text))
                result = self.read(ROOT)
                self.assertNotIn("unavailable", result)
                self.assertEqual(result["changes"], [])

    def test_neither_half_of_a_pair_can_come_from_inherited_history(self):
        success = state(target_agent="/root/child")
        self.write(CHILD,
                   call("prefix", ordinal=1), output("prefix", success, ordinal=2),
                   call("retained", ms=2, ordinal=3, metadata={"inherited_user_message": True}),
                   output("retained", success, ordinal=4),
                   call("copy", ms=2, ordinal=5),
                   output("copy", success, ordinal=6, metadata={"inherited_user_message": True}),
                   call("own", ms=2, ordinal=7), output("own", success, ms=3, ordinal=8),
                   subagent_history_start_ordinal=2)
        self.assertEqual(self.read(CHILD)["changes"], [
            {"at": START + 3, "channel": "design", "threadId": None, "target": "/root/child", "enabled": True},
        ])
