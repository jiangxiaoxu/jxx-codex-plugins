# Thread Error Recovery

Install **Thread Memory** first. On Windows x64, open **Thread Error Recovery** in the Codex Desktop sidebar to check whether the listener is connected to the local Codex app server. The panel shows the listener PID, version, uptime and its 50 most recent events. **Resume requested** means Codex accepted a new turn. Task completion must be checked in the conversation.

**Stop** pauses automatic startup for this Codex home and Windows session. **Start** clears the pause. **Restart** replaces the running listener. Closing the panel leaves the listener running. The activity list is held in memory and starts over with a new listener.

## Error statistics

The panel counts distinct failed turns with the `cyberPolicy` error observed by the listener. The total includes main threads, subagents and any threads whose identity could not be verified. These counts measure errors, even when the listener skips recovery. Only eligible main threads can be recovered. Repeated notifications for the same thread and turn count once.

Chats appear in order of last error, with the newest expanded by default. Expand a chat to see the main thread and each affected subagent, their counts, names, available agent paths, full selectable thread IDs and last error times. The listener follows parent links for nested agents. A chat can show zero main-thread errors when only a subagent failed.

**Reset statistics** asks for confirmation and clears counts for all chats, even while stopped. It leaves the activity list, listener settings and pending recovery checks intact. Counts survive listener restarts.

[WatcherStatistics.cs](../plugins/thread-error-recovery/src/WatcherStatistics.cs) saves names and paths supplied by the app server. [ThreadLabels.cs](../plugins/thread-error-recovery/src/ThreadLabels.cs) looks up the displayed thread and root IDs in the local Codex thread index in read-only mode. If that index is unavailable, the panel uses saved labels and falls back to IDs.

## Manual history backfill

Choose **Backfill history** to add previously missed failures, including those before the last reset. Opening the panel does not run a scan. The action is available while the listener is stopped. It never starts a turn, requests recovery or changes the watcher queue.

The panel shows the last run time, newly added failures, distinct failures already counted and any unreadable sources skipped. The scan runs in the background. Keep the panel host running until the result appears. If the host is terminated mid-scan, run it again. The import commits in one transaction, and a second panel cannot start another scan or reset statistics during the operation.

[History.cs](../plugins/thread-error-recovery/src/History.cs) combines structured failures in the local Codex `thread_history_1.sqlite` index with [rollout records](../plugins/thread-error-recovery/src/HistoryRollouts.cs) in `sessions` and `archived_sessions`, including Zstandard-compressed JSONL. It ignores message text, malformed records and lines over 32 MiB. Only available local evidence can be restored. A failure missing from both sources cannot be reconstructed.

[StatisticsBackfill.cs](../plugins/thread-error-recovery/src/StatisticsBackfill.cs) merges results using the same thread and turn IDs as the live listener. An obsolete index thread ID can be matched to a single archived completion with the same turn ID and completion second. Confirmed aliases are retained until reset. The start time shown in the panel expands to include older failures without changing the cutoff for live notifications.

## Local storage

The plugin uses Windows SQLite. Each Windows session ID has two databases under `$CODEX_HOME/state/plugins/thread-error-recovery/`.

- [Statistics.cs](../plugins/thread-error-recovery/src/Statistics.cs) maintains per-thread totals, labels and distinct turn IDs in `statistics-<session>.sqlite`. Each new turn updates its thread total in the same transaction. After a reset, recent turn IDs are excluded for five minutes from their original observation to suppress duplicates.
- [WatcherState.cs](../plugins/thread-error-recovery/src/WatcherState.cs) commits pending checks and recent attempts together in `watcher-<session>.sqlite`. This separate checkpoint survives statistics resets and listener handoffs.

Version 0.1.13 starts with fresh databases. It does not read or remove earlier JSON files.

## Startup and recovery

The bundled Windows x64 executable has two modes. Desktop starts the stdio MCP host. The host requests one independent `--daemon` listener per Codex home and Windows session. No system service, scheduled task or logon entry is installed. Use [Windows process diagnostics](codex-mcp-apps.md#diagnose-process-growth-on-windows) to distinguish the two roles.

Both modes [switch to the resolved Codex home](../plugins/thread-error-recovery/src/Program.cs) before serving requests. The launcher sets the listener's working directory to the same path for both direct and CIM launches. When changing startup, run the [Windows directory move check](codex-mcp-apps.md#keep-plugin-directories-movable-on-windows) with both processes running and verify that the listener keeps its PID.

- [Panel.cs](../plugins/thread-error-recovery/src/Panel.cs) handles MCP 2026-07-28 `server/discover` and legacy `initialize` followed by `notifications/initialized`. Discovery can start the listener without opening the panel. Subsequent catalog requests on a shared connection recheck the listener when the local socket exists. All three tools are app-only. Compatible clients can share a stdio connection. The number of host processes depends on the client.
- [ServiceLauncher.cs](../plugins/thread-error-recovery/src/ServiceLauncher.cs) starts the executable directly outside a Windows job. For job-bound hosts, it uses Windows PowerShell and the local CIM process provider to start the listener independently of the short-lived transport. The first catalog request can wait for process creation for up to 11 seconds. It does not wait for the Codex socket handshake. If local CIM is unavailable, check the panel and retry **Start**.
- [Service.cs](../plugins/thread-error-recovery/src/Service.cs) uses a current-user named pipe for controls and status. A newer host starts a candidate that connects to Codex before requesting ownership from the previous listener. An unsuccessful probe leaves the old listener running. An older host cannot downgrade a running listener. Copying a package alone does not trigger handoff.
- The listener retries a broken connection after three seconds and exits after 60 seconds continuously offline. A short Codex restart normally preserves the PID. After a longer outage, the next MCP startup, a new catalog request with the socket present, or **Start** can launch a fresh listener. The listener also checks for plugin removal and changes to plugin and server enablement in `$CODEX_HOME/config.toml`.

[Watcher.cs](../plugins/thread-error-recovery/src/Watcher.cs) checks a new main-thread user turn for the supported error code (`cyberPolicy`). After successful compaction, it verifies the latest turn contains only the compaction and immediately follows the same failure. It waits up to five seconds for idle within the three-minute compaction deadline. A new intervening turn cancels recovery. The prompt asks Thread Memory to restore context and resume work within the original permissions and constraints.

Pending checks and recent attempts live under `$CODEX_HOME/state/plugins/thread-error-recovery/`. The watcher saves its decision before a write to avoid replaying requests with unknown outcomes. It relies on live notifications and does not scan old conversations for missed failures.

## Build and validate

Use the .NET 10 SDK or later with Windows x64 Native AOT build tools. Run from the repository root. The build embeds the HTML and sidebar icon. Copy only the executable into the package. Keep the packaged third-party notices aligned with the runtime, SQLite provider, ZstdSharp.Port and Tomlyn versions.

```powershell
$plugin = 'plugins/thread-error-recovery'
$artifacts = Join-Path (Get-Location) 'tmp/recovery-artifacts'
dotnet publish "$plugin/Thread-Error-Recovery.csproj" -c Release -r win-x64 --artifacts-path $artifacts -o "$artifacts/publish-release"
if ($LASTEXITCODE -ne 0) { throw 'Native AOT publish failed' }
New-Item -ItemType Directory -Path "$plugin/bin" -Force | Out-Null
Copy-Item -LiteralPath "$artifacts/publish-release/Thread-Error-Recovery.exe" -Destination "$plugin/bin/"
$env:RECOVERY_TEST_OFFLINE = '1'
python -B -m unittest discover -s "$plugin/tests" -p 'test_*.py' -v
```

The Python 3.11+ harness runs packaged executables against simulated local app servers in temporary homes. The offline test takes just over one minute. Omit its environment flag for a shorter run. Also run the [manifest validator](jxx-codex-plugins-repository-guide.md#skills-and-manifests). See [Codex MCP Apps](codex-mcp-apps.md) for the Desktop entrypoint and icon contract.
