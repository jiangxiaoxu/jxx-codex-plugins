# Codex MCP Apps

Use this guide when a plugin in this marketplace needs a local Desktop view hosted by an MCP server.

## Open a view from the sidebar

1. For the Codex compatibility layout used here, register the local stdio server in `.mcp.json` at the plugin root and point `.codex-plugin/plugin.json`'s `mcpServers` at `./.mcp.json`. The portable layout uses root `plugin.json` and `mcp.json`. [Plugin packaging](https://developers.openai.com/plugins/build/plugins#plugin-structure)
2. Register the view at a `ui://` resource URI. Return the HTML from `resources/read` with `text/html;profile=mcp-app` as its MIME type.
3. In `tools/list`, associate the tool with the resource using `_meta.ui.resourceUri` and put a `global` entrypoint in `_meta["openai/ui"].entrypoints`. The tool accepts `{}` when Codex opens the entrypoint. Use `_meta.ui.visibility` set to `["app"]` for app-only tools. [Global entrypoint specification](https://github.com/openai/mcp-extensions/blob/main/docs/spec.md#global-entrypoint)

This `tools/list` item opens an example app-only view.

```json
{
  "name": "open_overview",
  "title": "Overview",
  "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false },
  "_meta": {
    "ui": { "resourceUri": "ui://example/overview", "visibility": ["app"] },
    "openai/ui": { "entrypoints": [{ "type": "global" }] }
  }
}
```

## Share local stdio connections

For a panel used across chats, implement both handshakes below and declare `"env": { "CODEX_MCP_PROTOCOL_VERSION": "2026-07-28" }` inside the server entry in `.mcp.json`. Merge this setting with any existing environment values. See [Thread Memory's configuration](../plugins/thread-memory/.mcp.json) and [handshake implementation](../plugins/thread-memory/panel/Program.cs).

| Client request | Server behavior |
| --- | --- |
| `server/discover` | Return `supportedVersions` containing `2026-07-28`, `capabilities` and `_meta["io.modelcontextprotocol/serverInfo"]`. Start initialization work on successful discovery. The client can proceed straight to `tools/list`. |
| `initialize` followed by `notifications/initialized` | Negotiate the legacy version, respond with `serverInfo` and `capabilities`, then start initialization work on the notification. |

Select the response format from the handshake. Codex can consume the protocol setting before launching the process. Both panels return `resultType: "complete"` for completed modern requests and include `ttlMs: 0` and `cacheScope: "private"` on discovery, catalog and resource responses. Keep the same tools, icons, UI metadata and resource contents on both paths.

### What controls process count

| Mechanism | Effect |
| --- | --- |
| Global entrypoint and app-only visibility | Register a sidebar view and control which callers see its tools. Neither setting limits process count. |
| Tool catalog cache | A valid, nonempty catalog can let Codex defer launching an unused server. An allowed app-only tool can qualify. An empty tool list cannot satisfy this check. |
| Shared connection | Compatible chats can request fresh tool lists from one live stdio server. Codex shuts down the underlying client when its last owner releases it. Separate hosts, accounts, launch settings or failed negotiation can still produce multiple processes. |
| Listener ownership | A plugin that must keep working after a discovery client exits needs its own lifetime and ownership rules. An exclusive lock limits active listeners but every waiting host can still consume memory. |

In Codex source revision `cfbdbdcc4a`, the tool catalog has a 30-minute lifetime. Expiration can trigger fresh discovery while an earlier process still serves another chat. It does not set a process lifetime. When investigating another build, check `codex-rs/codex-mcp/src/tool_catalog_cache.rs`, `connection_manager.rs` and `connection_pool.rs` in that revision.

### Keep startup work safe to repeat

Discovery can happen without a user opening the panel. A subsequent chat can reuse the connection and send only `tools/list`. Choose the lifetime of each operation explicitly.

- **One-time checks.** [Thread Memory](thread-memory.md#hook-approval-and-updates) schedules one automatic hook check per process under either handshake. Only the first catalog response waits for the check, for at most two seconds. Keep pings and reads responsive. Scope manual confirmations to individual, expiring review IDs and revalidate the target before writing.
- **Continuous work.** [Thread Error Recovery](thread-error-recovery.md#startup-and-recovery) uses one independent listener per Codex home and Windows session. A short-lived stdio job can end with its descendants on Windows. Test job teardown, reconnection, version handoff and manual stop separately from panel rendering. Repeated discovery must respect a manual stop.

## Keep plugin directories movable on Windows

Codex can refresh every installed plugin from a Git marketplace when just one plugin changes. A same-version refresh moves the entire plugin directory aside before installing its replacement. Windows can reject that move with `failed to detach plugin cache entry` and `os error 5` if a process still uses a directory inside the package as its working directory.

Resolve `CODEX_HOME` to an absolute path at startup, using the user's `.codex` directory when the variable is unset. Create the directory if needed and switch to it before serving requests. Start long-lived child processes there too. A relative launch command with `"cwd": "."` in `.mcp.json` can still locate the executable. Resolve packaged assets relative to the executable, for example with `AppContext.BaseDirectory` in .NET. Close file and directory handles after use.

Test a copy under a temporary Codex home with the same `<marketplace>/<plugin>/<version>` layout and launch settings. After the handshake, keep the panel and any listener running. Move the version directory to a separate location and restore it, then do the same with the entire plugin directory. Check that the original connection still serves requests after restoration. A running executable may remain locked against deletion even when both moves succeed.

See the [Thread Memory panel test](../plugins/thread-memory/tests/verify-panel.cs) and the [Thread Error Recovery listener launcher](../plugins/thread-error-recovery/src/ServiceLauncher.cs).

## Diagnose process growth on Windows

Run this read-only PowerShell check before and after an update and again after several chats. Compare the executable path, parent PID and creation time. The path identifies the running package even if several versions remain in the cache.

```powershell
Get-CimInstance Win32_Process -Filter "Name='Thread-Memory-Panel.exe' OR Name='Thread-Error-Recovery.exe'" |
    Sort-Object CreationDate |
    Select-Object ProcessId, ParentProcessId, CreationDate,
        @{Name='Role'; Expression={ if ($_.CommandLine -match '\s--daemon(\s|$)') { 'Listener' } else { 'MCP host' } }},
        @{Name='PrivateMiB'; Expression={ [math]::Round($_.PrivatePageCount / 1MB, 1) }},
        ExecutablePath | Format-List
```

On one Windows installation, Thread Memory 0.1.129 had seven panel hosts under one Codex parent. Six started roughly 30 minutes apart. After updating to 0.1.130, the same parent had one Thread Memory host. Thread Error Recovery 0.1.11 had one host and one listener. These are snapshots from one installation. A single snapshot cannot establish the cause of a new process or rule out later growth.

Check behavior separately from process counts. Confirm the active Thread Memory `PostToolUse` hook is enabled, asynchronous and trusted in the intended workspace. In Thread Error Recovery, match the panel's **Listening** PID to the `--daemon` process. A connected listener may have no recovery history yet. If hosts accumulate, compare their launch settings and negotiated protocol before terminating anything that may still serve a chat.

## Supply icons for each surface

| Surface | Configuration |
| --- | --- |
| Plugin list | Set `interface.logo` in `.codex-plugin/plugin.json` to a bundled square image, for example `./assets/plugin-icon.png`. The path is relative to the plugin root. |
| Sidebar entrypoint | Add `icons` at the top level of the entrypoint's `tools/list` item. For an embedded local PNG, use a `data:image/png;base64,...` URI with `mimeType: "image/png"` and the asset size in `sizes`, for example `["64x64"]`. |

`interface.composerIcon` is the icon for the composer. The sidebar resolves the tool's icon first, then the local MCP server icon, then the generic icon. [Manifest fields](https://developers.openai.com/plugins/deploy/submission#listing-metadata) · [Entrypoint icons](https://github.com/openai/mcp-extensions/blob/main/docs/spec.md#entrypoint-icons)

For the narrow Desktop rail and its overflow menu, use a dark glyph on a transparent background. Codex fills the mask with the theme color. The renderer can use inverted luminance for icons with varying RGB values, which makes nearly white source strokes disappear. Check the rendered outline and internal spaces at menu size.

## Verify the package

Check that the manifest's logo path resolves inside the package. A stdio smoke test can check that `tools/list` returns the intended global entrypoint and icon, that the icon decodes to the packaged PNG, and that `resources/read` serves the HTML. Check the listing and sidebar in the target Desktop build with MCP Apps enabled.

Exercise modern discovery without sending `notifications/initialized`, then repeat discovery and catalog requests on the same connection. Compare the results with a separate legacy session. Test queued tool replies as well as immediate reads. See [Thread Memory's protocol checks](../plugins/thread-memory/tests/verify-panel.cs), [hook startup tests](../plugins/thread-memory/tests/verify-panel-hook.cs) and [Thread Error Recovery's Windows job test](../plugins/thread-error-recovery/tests/test_job.py).

Use the official [Bits & Bolts plugin](https://github.com/openai/mcp-extensions/tree/main/plugins/bits-and-bolts) for an entrypoint example and [MCP Apps basics](https://github.com/openai/openai-apps-sdk-examples/tree/main/mcp_app_basics_node) for view-to-tool calls. In this repository, [Thread Memory's Desktop panel](thread-memory.md#desktop-panel) links to the local implementation.
