import base64
import time

from support import Harness, PLUGIN


class PanelTests(Harness):
    def test_catalog_and_detached_listener(self):
        client = self.start(modern=True)
        # No WebSocket handshake yet. Discovery must not wait on the listener.
        started = time.monotonic()
        catalog = self.mcp(client, "tools/list")
        self.assertLess(time.monotonic() - started, 3)
        self.assertEqual(catalog["resultType"], "complete")
        tools = {tool["name"]: tool for tool in catalog["tools"]}
        self.assertEqual(set(tools), {"recovery_panel", "recovery_control", "recovery_status"})
        for tool in tools.values():
            self.assertEqual(tool["_meta"]["ui"]["visibility"], ["app"])
        actions = tools["recovery_control"]["inputSchema"]["properties"]["action"]["enum"]
        self.assertCountEqual(actions, ["start", "stop", "restart", "resetStats", "backfill"])
        panel = tools["recovery_panel"]
        self.assertIn({"type": "global"}, panel["_meta"]["openai/ui"]["entrypoints"])
        icon = panel["icons"][0]["src"]
        self.assertTrue(icon.startswith("data:image/png;base64,"))
        self.assertEqual(base64.b64decode(icon.split(",")[1]), (PLUGIN / "panel/entrypoint.png").read_bytes())
        uri = panel["_meta"]["ui"]["resourceUri"]
        self.assertEqual(uri, "ui://thread-error-recovery/panel")
        mime = "text/html;profile=mcp-app"
        resources = self.mcp(client, "resources/list")["resources"]
        self.assertEqual([(r["uri"], r["mimeType"]) for r in resources], [(uri, mime)])
        html, = self.mcp(client, "resources/read", {"uri": uri})["contents"]
        self.assertEqual(html["mimeType"], mime)
        self.assertIn("recovery_status", html["text"])
        self.assertIn("recovery_control", html["text"])
        self.assertIn("resetStats", html["text"])
        self.assertIn("backfill", html["text"])
        self.exit_process(client)

        # The listener still completes its handshake after the catalog host exits.
        self.accept()
        legacy = self.start()
        first = self.status(legacy)
        self.assertGreater(first["pid"], 0)
        self.assertNotEqual(first["pid"], legacy.pid)
        self.assertEqual(self.call(legacy, "recovery_panel")["pid"], first["pid"])
        self.mcp(legacy, "tools/call", {"name": "recovery_control", "arguments": {"action": "invalid"}},
                 error=-32602)
        self.assert_standby()
        self.exit_process(legacy)
        self.assertEqual(self.status(self.start(modern=True))["pid"], first["pid"])
        self.assert_standby()

    def test_manual_controls(self):
        client = self.start()
        peer = self.accept()
        original = self.status(client)["pid"]
        self.control(client, "start")
        self.assertEqual(self.status(client)["pid"], original)
        self.control(client, "restart")
        peer.expect_closed()
        peer = self.accept()
        self.assertNotEqual(self.status(client)["pid"], original)
        self.control(client, "stop")
        peer.expect_closed()
        other = self.start()
        self.status(other, "stopped")
        self.assert_standby()
        self.control(other, "start")
        self.accept()
        self.assertEqual(self.status(client)["pid"], self.status(other)["pid"])

    def check_shutdown(self, enabled):
        client = self.start()
        peer = self.accept()
        self.status(client)
        self.configure(enabled)
        peer.expect_closed()
        self.status(client, "stopped")
        self.status(self.start(), "stopped")
        self.assert_standby()

    def test_disabled(self):
        self.check_shutdown(False)

    def test_uninstalled(self):
        self.check_shutdown(None)

    def test_inherited_enablement_and_server_override(self):
        config = self.home / "config.toml"
        config.write_text('[plugins."thread-error-recovery@jxx-codex-plugins"]\n', encoding="utf-8")
        client = self.start()
        peer = self.accept()
        self.status(client)
        config.write_text('[plugins."thread-error-recovery@jxx-codex-plugins".mcp_servers.thread-error-recovery]\n'
                          'enabled = false\n', encoding="utf-8")
        peer.expect_closed()
        self.status(client, "stopped")
        self.status(self.start(), "stopped")
        self.assert_standby()
