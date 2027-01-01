import asyncio
from collections import deque
from datetime import datetime
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import AsyncMock, Mock, patch


PLUGIN = Path(__file__).resolve().parents[1]
RENAME = Path("skills/codex-rename-chat-thread-title/scripts/rename.py")
USAGE = Path("skills/codex-check-usage-limits-and-reset-time/scripts/usage.py")
THREAD_ID = "00000000-0000-4000-8000-000000000001"
TITLE = "同步中文标题 🧭"


def run_mock_cli():
    # 子进程模拟旧代码页的管道，脚本需要自行保证 UTF-8 输出。
    sys.stdout.reconfigure(encoding="cp1252")
    sys.stderr.reconfigure(encoding="cp1252")
    sys.argv = sys.argv[2:]
    exchanges = deque(json.load(sys.stdin.buffer))
    connect = bool(exchanges)
    if connect:
        exchanges.appendleft(("initialized", None, None))
        exchanges.appendleft(("initialize", None, {"result": {}}))

    check = unittest.TestCase()
    server = Mock(wait=AsyncMock(), communicate=AsyncMock())
    server.stdin.drain = AsyncMock()
    server.stdout.readline = AsyncMock()

    def write(line):
        check.assertTrue(line.endswith(b"\n"))
        message = json.loads(line.decode("utf-8"))
        method, params, response = exchanges.popleft()
        check.assertEqual(message["method"], method)
        if method == "initialize":
            check.assertIn("clientInfo", message["params"])
        elif method == "initialized":
            check.assertIsNone(message.get("params"))
        else:
            check.assertEqual(message["params"], params)
        if response is not None:
            reply = json.dumps({"id": message["id"], **response}, ensure_ascii=False)
            server.stdout.readline.side_effect = [
                b'{"method":"notification"}\n',
                (reply + "\n").encode("utf-8"),
            ]

    server.stdin.write.side_effect = write
    with (
        patch.object(shutil, "which", return_value="模拟程序.exe") as which,
        patch.object(asyncio, "create_subprocess_exec", return_value=server) as start,
        patch.object(subprocess, "Popen", side_effect=AssertionError("禁止启动真实进程")),
    ):
        try:
            runpy.run_path(sys.argv[0], run_name="__main__")
        finally:
            if connect:
                which.assert_called_once_with("codex")
                start.assert_awaited_once()
                check.assertEqual(start.await_args.args, ("模拟程序.exe", "app-server", "--stdio"))
                server.stdin.close.assert_called_once()
                server.communicate.assert_awaited_once()
            else:
                start.assert_not_called()
            check.assertFalse(exchanges)


def read_title(name, thread_id=THREAD_ID):
    return ("thread/read", {"threadId": THREAD_ID, "includeTurns": False},
            {"result": {"thread": {"id": thread_id, "name": name}}})


def read_account(account):
    return ("account/read", {"refreshToken": False},
            {"result": {"account": account, "requiresOpenaiAuth": True}})


def read_limits(data):
    return ("account/rateLimits/read", None, {"result": data})


SET_TITLE = ("thread/name/set", {"threadId": THREAD_ID, "name": TITLE}, {"result": {}})


class AppServerTests(unittest.TestCase):
    def invoke(self, script, *args, exchanges=(), thread_id=THREAD_ID, error=None):
        with tempfile.TemporaryDirectory() as temp:
            plugin = Path(temp) / "测试 插件"
            for path in (script, Path("scripts/codex_stdio.py")):
                (plugin / path).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(PLUGIN / path, plugin / path)
            env = {"SystemRoot": os.environ["SystemRoot"], "USERPROFILE": temp, "CODEX_HOME": temp, "PATH": ""}
            if thread_id is not None:
                env["CODEX_THREAD_ID"] = thread_id
            result = subprocess.run(
                [sys.executable, "-I", "-B", "-X", "utf8=0", str(Path(__file__).resolve()),
                 "--mock-cli", str(plugin / script), *args],
                cwd=temp, env=env, input=json.dumps(exchanges), capture_output=True, encoding="utf-8", timeout=10,
            )
        if error is not None:
            self.assertEqual(result.returncode, 1, result.stderr)
            self.assertEqual(result.stdout, "")
            self.assertNotIn("Traceback", result.stderr)
            self.assertIn(error, result.stderr)
            return result.stderr
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, "")
        return json.loads(result.stdout)

    def test_missing_thread_never_starts_server(self):
        self.invoke(RENAME, TITLE, thread_id=None, error="缺少 CODEX_THREAD_ID")

    def test_multiline_title_never_starts_server(self):
        self.invoke(RENAME, "第一行\n第二行", error="非空的单行标题")

    def test_rename_and_read_back(self):
        result = self.invoke(RENAME, TITLE, exchanges=[read_title("旧标题"), SET_TITLE, read_title(TITLE)])
        self.assertEqual(result, {"changed": True, "title": TITLE})

    def test_unchanged_title_skips_write(self):
        result = self.invoke(RENAME, TITLE, exchanges=[read_title(TITLE)])
        self.assertEqual(result, {"changed": False, "title": TITLE})

    def test_wrong_thread_stops_before_write(self):
        self.invoke(RENAME, TITLE, exchanges=[read_title("旧标题", "other")], error="线程 ID 与当前线程不一致")

    def test_failed_readback_is_not_success(self):
        self.invoke(RENAME, TITLE, exchanges=[read_title("旧标题"), SET_TITLE, read_title("旧标题")],
                    error="回读的标题与预期不一致")

    def test_usage_groups_and_missing_fields(self):
        reset = 1800000000
        account = {
            "type": "chatgpt", "email": "tester@example.com", "planType": "team", "workspaceName": "研发组 🧭",
        }
        group = {
            "limitId": "codex", "limitName": "常规额度", "planType": "plus",
            "primary": {"windowDurationMins": 300, "usedPercent": 21, "resetsAt": reset},
            "secondary": {"windowDurationMins": 10080},
        }
        data = {
            "ordinaryUsageAllowed": False,
            "rateLimits": group,
            "rateLimitsByLimitId": {"codex": group, "额外额度": {"primary": {"usedPercent": 101}}},
        }
        identity = read_account({**account, "accessToken": "mock-token", "accountId": "private-id"})
        result = self.invoke(USAGE, exchanges=[identity, read_limits(data)])
        self.assertEqual(result, {"account": account, "ordinaryUsageAllowed": False, "windows": [
            {"limit": "常规额度", "slot": "primary", "windowMinutes": 300, "usedPercent": 21,
             "remainingPercent": 79, "resetLocal": datetime.fromtimestamp(reset).astimezone().isoformat()},
            {"limit": "常规额度", "slot": "secondary", "windowMinutes": 10080, "usedPercent": None,
             "remainingPercent": None, "resetLocal": None},
            {"limit": "额外额度", "slot": "primary", "windowMinutes": None, "usedPercent": 101,
             "remainingPercent": 0, "resetLocal": None},
        ]})

    def test_empty_usage(self):
        result = self.invoke(USAGE, exchanges=[read_account(None), read_limits({})])
        self.assertEqual(result, {
            "account": {"type": None, "email": None, "planType": None, "workspaceName": None},
            "ordinaryUsageAllowed": None, "windows": [],
        })

    def test_default_limit_without_groups(self):
        data = {"rateLimits": {"primary": {"usedPercent": 0}}}
        result = self.invoke(USAGE, exchanges=[read_account({"type": "apiKey"}), read_limits(data)])
        self.assertEqual(result["account"], {
            "type": "apiKey", "email": None, "planType": None, "workspaceName": None,
        })
        self.assertEqual(result["windows"][0]["limit"], "codex")
        self.assertEqual(result["windows"][0]["remainingPercent"], 100)

    def test_usage_falls_back_to_limit_plan(self):
        rpc_error = ("account/read", {"refreshToken": False}, {"error": {"code": -32000, "message": "读取账号失败"}})
        limits = read_limits({"rateLimits": {"planType": "pro", "primary": {"usedPercent": 42}}})
        for identity, account_type in (
            (read_account(None), None),
            (read_account({"type": "chatgpt", "planType": "unknown"}), "chatgpt"),
            (rpc_error, None),
        ):
            with self.subTest(identity=identity):
                result = self.invoke(USAGE, exchanges=[identity, limits])
                self.assertEqual(result["account"], {
                    "type": account_type, "email": None, "planType": "pro", "workspaceName": None,
                })
                self.assertEqual(result["windows"][0]["remainingPercent"], 58)

    def test_usage_plan_from_codex_group_only(self):
        identity = read_account({"type": "chatgpt", "email": "tester@example.com", "planType": "unknown"})
        limits = read_limits({
            "rateLimits": {"planType": "unknown"},
            "rateLimitsByLimitId": {"other": {"planType": "pro"}, "codex": {"planType": "plus"}},
        })
        result = self.invoke(USAGE, exchanges=[identity, limits])
        self.assertEqual(result["account"], {
            "type": "chatgpt", "email": "tester@example.com", "planType": "plus", "workspaceName": None,
        })

    def test_usage_rpc_error(self):
        reply = {"error": {"code": -32000, "message": "请先登录 🔑"}}
        identity = read_account({"type": "chatgpt", "email": "tester@example.com", "planType": "plus"})
        stderr = self.invoke(USAGE, exchanges=[identity, ("account/rateLimits/read", None, reply)], error="请先登录 🔑")
        self.assertEqual(stderr, "Codex 用量查询失败，请先登录 🔑\n")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--mock-cli"]:
        run_mock_cli()
    else:
        unittest.main()
