# jxx-codex-plugins

Codex plugin marketplace repository. See [Repository Guide](doc/jxx-codex-plugins-repository-guide.md) for the source map, plugin-specific documentation, and validation entrypoints.

## Plugins

| Plugin | Purpose |
| --- | --- |
| `task-memory` | Manually invoked with `$task-memory` to maintain resumable task state and task-local artifacts through a plugin-root npm CLI. |
| `context-window-rollover-reminder` | Reports context usage starting at 200K and every 50K thereafter. Guides context rollover on Windows through PostToolUse reminders at 400K/500K/600K for model slugs starting with `gpt-6.1-` with an expanded context window of roughly 1M, and 300K/350K/400K for all other models. The audit skill reviews actual rollovers for a selected thread and its subagents. |
| `subagent-reasoning-cap` | Inherits the latest applied thread reasoning effort for `worker` and `explorer` spawns that omit it, capped at `high` on Windows x64. |
| `thread-memory` | Maintain notes across context resets, preserve note snapshots in ordinary forks, and search local rollout history with `$thread-memory`. Subagents can read their parent's current notes on demand. An asynchronous PostToolUse hook reports [estimated context usage](doc/thread-memory.md#automatic-usage-reports). |
| `thread-tree` | [Thread Tree](doc/thread-tree.md) shows the subagent hierarchy and local Board discussions of unarchived threads. Refresh the panel to take a new snapshot. |
| `thread-error-recovery` | **Install `thread-memory` first.** Helps Codex resume main threads after supported errors on Windows. Use the [Thread Error Recovery panel](doc/thread-error-recovery.md) to check the listener, review recent activity, or stop and restart it. |
| `codex-toolkit` | [Codex 工具箱](doc/codex-toolkit.md) bundles three Chinese-language skills for renaming the current chat, checking usage limits and reset times, and archiving or cleaning up chats. All three require explicit invocation with `$`. Requires Python 3.11+ and Codex CLI on Windows x64. |

## Repository Layout

```text
.agents/plugins/marketplace.json  Marketplace inventory and ordering
plugins/                          Plugin source directories
doc/                              Repository and plugin maintenance documentation
AGENTS.md                         AI execution instructions
```

There is no repository-wide build or test runner. Use the validation commands documented for the plugin being changed.
