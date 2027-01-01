# jxx-codex-plugins

Codex plugin marketplace repository. See [Repository Guide](doc/jxx-codex-plugins-repository-guide.md) for the source map, plugin-specific documentation, and validation entrypoints.

## Plugins

| Plugin | Purpose |
| --- | --- |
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
