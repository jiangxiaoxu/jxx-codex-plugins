import base64
from contextlib import closing
import json
from pathlib import Path
import shutil
import struct
import tempfile
import unittest

from host import EXE, PLUGIN, Host
from test_board import BOARD, add_channel, add_post, create_board
from test_index import add_thread, create_index, uid

URI = "ui://thread-tree/panel"
MIME = "text/html;profile=mcp-app"
PROTOCOL = "2026-07-28"


class HostTests(unittest.TestCase):
    def setUp(self):
        self.home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.manifest = json.loads((PLUGIN / ".codex-plugin/plugin.json").read_bytes())

    def test_packaged_server_and_live_directory_moves(self):
        self.assertEqual(self.manifest["name"], "thread-tree")
        self.assertEqual(self.manifest["mcpServers"], "./.mcp.json")
        interface = self.manifest["interface"]
        self.assertIsInstance(interface["defaultPrompt"], (str, list))
        self.assertEqual(interface["logo"], "./assets/thread-tree-icon.png")
        logo = (PLUGIN / interface["logo"]).read_bytes()
        self.assertTrue(logo.startswith(b"\x89PNG\r\n\x1a\n"))
        width, height = struct.unpack(">II", logo[16:24])
        self.assertEqual(width, height)

        config = PLUGIN / self.manifest["mcpServers"]
        server = json.loads(config.read_bytes())["mcpServers"]["thread-tree"]
        self.assertEqual(server["type"], "stdio")
        self.assertEqual(server["cwd"], ".")
        self.assertEqual(server["command"], "./bin/Thread-Tree.exe")
        self.assertEqual(server["env"]["CODEX_MCP_PROTOCOL_VERSION"], PROTOCOL)
        self.assertCountEqual(server["env_vars"], ["CODEX_HOME", "CODEX_SQLITE_HOME"])

        # Launch with only the stdio config and binary so the host must use embedded assets.
        root = self.home / "plugins/cache/jxx-codex-plugins/thread-tree"
        version = root / self.manifest["version"]
        exe = version / server["command"]
        exe.parent.mkdir(parents=True)
        shutil.copyfile(EXE, exe)
        shutil.copyfile(config, version / config.name)
        with Host(self.home, plugin=version) as host:
            for directory in (version, root):
                backup = directory.rename(self.home / "backup")
                backup.rename(directory)
                resource, = host.call("resources/read", {"uri": URI})["contents"]
                self.assertIn("thread_tree_snapshot", resource["text"])

    def catalog(self, modern):
        with Host(self.home, modern=modern) as host:
            hello = host.handshake
            catalog = host.call("tools/list")
            resources = host.call("resources/list")
            templates = host.call("resources/templates/list")
            panel = host.call("resources/read", {"uri": URI})
            self.assertEqual(templates["resourceTemplates"], [])
            for result in (hello, catalog, resources, templates, panel):
                if modern:
                    self.assertEqual(result["resultType"], "complete")
                    self.assertEqual(result["ttlMs"], 0)
                    self.assertEqual(result["cacheScope"], "private")
                else:
                    self.assertNotIn("resultType", result)
            if modern:
                self.assertIn(PROTOCOL, hello["supportedVersions"])
                info = hello["_meta"]["io.modelcontextprotocol/serverInfo"]
                self.assertEqual(host.call("server/discover"), hello)
                self.assertEqual(host.call("tools/list"), catalog)
            else:
                self.assertEqual(hello["protocolVersion"], "2025-11-25")
                info = hello["serverInfo"]
            self.assertEqual(info["name"], "thread-tree")
            self.assertEqual(info["version"], self.manifest["version"])
            for name in ("tools", "resources"):
                self.assertIsInstance(hello["capabilities"][name], dict)
            return catalog["tools"], resources["resources"], panel["contents"]

    def test_shared_and_legacy_catalogs(self):
        catalog = self.catalog(modern=True)
        self.assertEqual(catalog, self.catalog(modern=False))
        tools, resources, contents = catalog
        self.assertCountEqual([t["name"] for t in tools],
                              ["open_thread_tree", "thread_tree_snapshot", "thread_tree_activity"])
        for tool in tools:
            self.assertEqual(tool["_meta"]["ui"]["visibility"], ["app"])
            self.assertIs(tool["annotations"]["readOnlyHint"], True)
            schema = tool["inputSchema"]
            self.assertEqual(schema["type"], "object")
            self.assertIs(schema["additionalProperties"], False)
            if tool["name"] == "thread_tree_activity":
                self.assertCountEqual(schema["required"], ["rootId", "agentIds", "through"])
                self.assertCountEqual(schema["properties"], schema["required"])
                self.assertEqual(schema["properties"]["rootId"]["format"], "uuid")
                ids = schema["properties"]["agentIds"]
                self.assertEqual(ids["items"]["format"], "uuid")
                self.assertEqual([ids["minItems"], ids["maxItems"], ids["uniqueItems"]], [1, 16, True])
                self.assertEqual(schema["properties"]["through"]["type"], "integer")
                continue
            self.assertFalse(schema.get("required"))
            if tool["name"] == "thread_tree_snapshot":
                self.assertEqual(list(schema["properties"]), ["continuation"])
                self.assertEqual(schema["properties"]["continuation"]["type"], "string")
            else:
                self.assertEqual(schema["properties"], {})
        entry, = [t for t in tools if t["_meta"].get("openai/ui", {}).get("entrypoints")]
        self.assertEqual(entry["name"], "open_thread_tree")
        self.assertEqual(entry["_meta"]["ui"]["resourceUri"], URI)
        self.assertEqual(entry["_meta"]["openai/ui"]["entrypoints"], [{"type": "global"}])
        icon, = entry["icons"]
        self.assertEqual(icon["mimeType"], "image/png")
        self.assertEqual(icon["sizes"], ["64x64"])
        prefix, encoded = icon["src"].split(",", 1)
        self.assertEqual(prefix, "data:image/png;base64")
        sidebar = (PLUGIN / "assets/sidebar.png").read_bytes()
        self.assertEqual(base64.b64decode(encoded, validate=True), sidebar)
        self.assertEqual(struct.unpack(">II", sidebar[16:24]), (64, 64))

        resource, = resources
        panel, = contents
        for item in (resource, panel):
            self.assertEqual((item["uri"], item["mimeType"]), (URI, MIME))
            self.assertEqual(item["_meta"]["ui"]["permissions"]["clipboardWrite"], {})

        def asset(name):
            return (PLUGIN / "panel" / name).read_bytes().decode("utf-8-sig")

        html = asset("index.html")
        css = "\n".join(map(asset, ("style.css", "board.css", "relations.css", "timeline.css")))
        js = "\n".join(map(asset, ("filters.js", "relations.js", "board.js", "timeline.js", "app.js")))
        html = html.replace("<!--STYLE-->", f"<style>{css}</style>")
        html = html.replace("<!--SCRIPT-->", f"<script>{js}</script>")
        self.assertEqual(panel["text"], html.replace("<!--VERSION-->", self.manifest["version"]))

    def test_open_without_index_and_snapshot_error(self):
        with Host(self.home) as host:
            opened = host.call("tools/call", {"name": "open_thread_tree", "arguments": {}})
            self.assertEqual(opened["resultType"], "complete")
            self.assertFalse(opened.get("isError"))
            self.assertFalse(opened.get("structuredContent"))
            error = host.snapshot()
            self.assertEqual(error["resultType"], "complete")
            self.assertIs(error["isError"], True)
            self.assertEqual(error["content"][0]["type"], "text")
            self.assertTrue(error["content"][0]["text"].strip())
            self.assertFalse((self.home / "state_5.sqlite").exists())

    def test_invalid_tool_calls(self):
        with Host(self.home) as host:
            for name, arguments in (
                ("open_thread_tree", {"continuation": "x"}),
                ("thread_tree_snapshot", {"rootId": uid(1)}),
                ("thread_tree_snapshot", {"continuation": ""}),
                ("thread_tree_snapshot", {"continuation": 1}),
                ("thread_tree_snapshot", []), ("unknown", {}),
            ):
                with self.subTest(name=name, arguments=arguments):
                    reply = host.request("tools/call", {"name": name, "arguments": arguments})
                    self.assertEqual(reply["error"]["code"], -32602)
            self.assertEqual(host.call("ping")["resultType"], "complete")

    def test_legacy_snapshot_keeps_data_out_of_the_summary(self):
        with closing(create_index(self.home)) as db:
            add_thread(db, uid(1), title="本地项目")
            db.commit()
        with Host(self.home, modern=False) as host:
            result = host.call("tools/call", {"name": "thread_tree_snapshot"})
            self.assertNotIn("resultType", result)
            self.assertEqual(result["structuredContent"]["roots"][0]["title"], "本地项目")
            summary, = result["content"]
            self.assertEqual(summary["type"], "text")
            self.assertNotIn("本地项目", summary["text"])
            self.assertLess(len(summary["text"]), 100)

    def test_chunked_snapshot_survives_index_move(self):
        # Over 9 MiB of UTF-8 takes three 4 MiB chunks. The index and board can change mid-transfer.
        with closing(create_index(self.home)) as db:
            add_thread(db, uid(1))
            db.commit()
        text = "目录" * 512 + "📁"
        with closing(create_board(self.home)) as db:
            add_channel(db, uid(1))
            for i in range(3072):
                add_post(db, uid(1), uid(i + 1), text + str(i))
            db.commit()

        with Host(self.home) as host:
            def resume(token):
                return host.call("tools/call", {
                    "name": "thread_tree_snapshot", "arguments": {"continuation": token},
                })

            page = host.snapshot()["structuredContent"]
            (self.home / "state_5.sqlite").rename(self.home / "moved.sqlite")
            (self.home / BOARD).rename(self.home / "moved-board.sqlite")
            data = bytearray()
            for i in range(3):
                chunk = base64.b64decode(page["chunk"], validate=True)
                self.assertLessEqual(len(chunk), 4 * 1024 * 1024)
                data.extend(chunk)
                token = page["continuation"]
                if i == 2:
                    self.assertIsNone(token)
                    break
                self.assertIsInstance(token, str)
                self.assertTrue(token)
                page = resume(token)["structuredContent"]
                self.assertIs(resume(token)["isError"], True)

        snapshot = json.loads(data)
        root, = snapshot["roots"]
        self.assertEqual(root["id"], uid(1))
        posts = snapshot["board"]["posts"]
        self.assertEqual(len(posts), 3072)
        for i, post in enumerate(posts):
            self.assertEqual(post["text"], text + str(i))
