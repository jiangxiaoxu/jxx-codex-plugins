# JXX Codex Plugins Repository Guide

This repository is a local Codex plugin marketplace. It has no root-level package or test runner. Start from the owning plugin's source and validation entrypoints.

## Inventory

| Plugin | Primary source | Primary validation |
| --- | --- | --- |
| `task-memory` | `plugins/task-memory/skills/`, `src/`, and `scripts/commands/` | Run the plugin test suite and packed-artifact check. |
| `context-window-rollover-reminder` | `plugins/context-window-rollover-reminder/hooks/`, `skills/`, `scripts/`, and `tests/` | Run Python unittest discovery, the audit skill validator, and the plugin manifest validator. |
| `subagent-reasoning-cap` | `plugins/subagent-reasoning-cap/src/` and `hooks/` | Build the Windows x64 Native AOT executable, verify hook stdin/stdout, and validate the plugin manifest. |
| `thread-memory` | `plugins/thread-memory/src/`, `cli/`, `hooks/`, `imaging/`, `panel/`, and `skills/thread-memory/` | Package the Windows x64 Native AOT binaries, run the C# verification scripts, and validate the skill and plugin manifest. |
| `thread-tree` | `plugins/thread-tree/src/`, `panel/`, `.mcp.json`, and `tests/` | Publish the Windows x64 Native AOT executable, run the isolated snapshot and browser tests and validate the manifest. |
| `thread-error-recovery` | `plugins/thread-error-recovery/src/`, `panel/`, `.mcp.json`, and `tests/` | Publish the Windows x64 Native AOT executable, run the isolated integration tests and validate the manifest. |
| `codex-toolkit` | `plugins/codex-toolkit/skills/`, `scripts/`, and `tests/` | Run the isolated Python tests and validate all three skills and the plugin manifest. |

For every plugin, keep the plugin directory, `.codex-plugin/plugin.json`, marketplace entry, and root README inventory aligned when plugin identity, placement, or availability changes.

## Source And Change Routing

| Change | Inspect first |
| --- | --- |
| Skill trigger, routing, or agent UX | Plugin manifest, `SKILL.md`, `agents/openai.yaml`, and skill validator. |
| Chat titles, account limits and local chat maintenance | [Codex Toolkit](codex-toolkit.md) uses the skills' Python entrypoints, a shared App Server client in `scripts/codex_stdio.py` and isolated test fixtures. |
| Plugin identity, metadata, or marketplace inventory | Plugin manifest, `.agents/plugins/marketplace.json`, root README, and repository inventory. |
| Codex Desktop MCP App views, entrypoints, or icons | [Codex MCP Apps](codex-mcp-apps.md) and the owning plugin's maintenance documentation. |
| MCP connection sharing, startup work or increasing process counts | [Shared stdio connections](codex-mcp-apps.md#share-local-stdio-connections) and [Windows process diagnostics](codex-mcp-apps.md#diagnose-process-growth-on-windows). |
| Windows plugin updates and directory locks | [Working directories and the live directory move check](codex-mcp-apps.md#keep-plugin-directories-movable-on-windows) for MCP hosts and background listeners. |
| `task-memory` behavior | Plugin package scripts, shared CLI source, command entrypoints, and tests. |
| Thread error statistics and main thread recovery | [Thread Error Recovery](thread-error-recovery.md) uses `src/Panel.cs` and `panel/` for Desktop, `src/Statistics*.cs` for SQLite counts and import, `src/History*.cs` for manual history scans, `src/ThreadLabels.cs` for name and path lookup, `src/Service*.cs` for the listener lifecycle, and `src/Watcher*.cs` for app-server communication, turn checks and state. |
| Thread note edits and fork copies | Native note commands in `plugins/thread-memory/cli/` use `src/ThreadMemory.cs` and `src/TopicNotes.cs`, shared with the panel. |
| Thread Memory context usage reports | `plugins/thread-memory/hooks/hooks.json`, `cli/UsageHook.cs`, `cli/HistoryTokens.cs`, and `tests/verify-hook.cs`. |
| Thread Memory startup checks, hook approval and marketplace updates | `plugins/thread-memory/panel/Program.cs`, `PanelHooks.cs`, `PanelUpdates.cs`, `LocalAppServer.cs`, `MarketplaceRelease.cs`, and `tests/verify-panel-hook.cs`. |
| Thread Memory panel and cleanup | `plugins/thread-memory/panel/`, its bundled resources in `panel/assets/`, and `.mcp.json`. |
| Rollout inspection, search, recovery, and attachment export | `plugins/thread-memory/cli/`, the Thread Memory skill and references, and plugin tests. |
| Thread Memory thumbnail decoding and encoding | `plugins/thread-memory/imaging/`, the CLI's `ThumbnailNative.cs`, and `tests/verify-media.cs`. |
| Unarchived thread trees, Board and activity timeline | [Thread Tree](thread-tree.md) uses `src/ThreadIndex.cs` for spawn relationships, `src/Board.cs` for local messages, `src/Activity*.cs` and `src/Notifications.cs` for recorded events, and `src/Panel.cs` and `src/Snapshots.cs` for the MCP App and snapshot delivery. In `panel/`, `app.js` connects the tree, `board.js` and `timeline.js`. `relations.js` builds message details from the loaded histories. |

## Validation Routing

For context rollover hook behavior, configuration, and maintenance, see [Context Window Rollover Reminder](context-window-rollover-reminder.md).

For the reasoning cap hook, see [Subagent Reasoning Cap](subagent-reasoning-cap.md).

For thread notes, context usage reports, and local rollout queries, see [Thread Memory](thread-memory.md).

Always run `git diff --check` and the checks owned by the changed plugin. Resolve the installed validator paths instead of hard-coding a user-specific location.

### Skills and manifests

If the installed plugin-creator lacks `validate_plugin.py`, the compatibility validator and its sibling `identifier_validation.py` are available in the Codex source tree at commit `985cf47a4eb6084b2ff6b30ebdb1216acda85bb4` under `codex-rs/skills/src/assets/samples/plugin-creator/scripts/`. Keep both files together. For Thread Memory, `verify-panel.cs` also checks the compatibility manifest and exercises the packaged MCP entrypoint directly.

```text
python <skill-creator>/scripts/quick_validate.py <plugin-skill-directory>
python <plugin-creator>/scripts/validate_plugin.py <plugin-directory>
```

### `codex-toolkit`

From the repository root in PowerShell, set `$skillValidator` and `$pluginValidator` to the two script paths above. See [Codex Toolkit](codex-toolkit.md#验证) for dependencies and encoding checks.

```powershell
python -X utf8 -B -m unittest discover -s plugins/codex-toolkit/tests -p "test_*.py" -v
Get-ChildItem -Directory plugins/codex-toolkit/skills | ForEach-Object {
    python -X utf8 -B $skillValidator $_.FullName
}
python -X utf8 -B $pluginValidator plugins/codex-toolkit
```

### `context-window-rollover-reminder`

From the repository root on Windows:

```text
python -m unittest discover -s plugins/context-window-rollover-reminder/tests -p "test_*.py"
python <skill-creator>/scripts/quick_validate.py plugins/context-window-rollover-reminder/skills/context-window-rollover-audit
python <plugin-creator>/scripts/validate_plugin.py plugins/context-window-rollover-reminder
```

### `task-memory`

From `plugins/task-memory`:

```text
npm test
npm pack --dry-run --json
```

### `thread-tree`

First [publish Thread Tree](thread-tree.md#build-and-validate) with its embedded panel assets. From the repository root with Python 3.11+, Node.js 24 and Chrome or Edge:

```text
python -B -m unittest discover -s plugins/thread-tree/tests -p "test_*.py" -v
node plugins/thread-tree/tests/verify-ui.mjs
python <plugin-creator>/scripts/validate_plugin.py plugins/thread-tree
```

### `thread-error-recovery`

Install `thread-memory` first. Follow [Build and validate](thread-error-recovery.md#build-and-validate) to publish the native executable. Run the following from the repository root in PowerShell. Python 3.11+ is used only for the test harness.

```text
$env:RECOVERY_TEST_OFFLINE = '1'
python -B -m unittest discover -s plugins/thread-error-recovery/tests -p "test_*.py" -v
python <plugin-creator>/scripts/validate_plugin.py plugins/thread-error-recovery
```

### `thread-memory`

From the repository root on Windows x64, first [build and bundle the native binaries](thread-memory.md#build-and-validate). The file-based .NET 10 checks exercise the packaged CLI, Imaging DLL, and MCP panel with isolated Codex homes.

```text
dotnet run --file plugins/thread-memory/tests/verify-rollout.cs
dotnet run --file plugins/thread-memory/tests/verify-hook.cs
dotnet run --file plugins/thread-memory/tests/verify-media.cs
dotnet run --file plugins/thread-memory/tests/verify-memory.cs
dotnet run --file plugins/thread-memory/tests/verify-panel.cs
dotnet run --file plugins/thread-memory/tests/verify-panel-hook.cs
dotnet run --file plugins/thread-memory/tests/verify-panel-ui.cs
python <skill-creator>/scripts/quick_validate.py plugins/thread-memory/skills/thread-memory
python <plugin-creator>/scripts/validate_plugin.py plugins/thread-memory
```
