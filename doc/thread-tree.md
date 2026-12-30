# Thread Tree

Open **Thread Tree** in the Codex Desktop sidebar. The panel reads a local snapshot once on opening. Choose **Refresh** to replace it. The timestamp identifies the snapshot used for the tree, Board and history cutoff. The panel has no background collector, database of its own or dependency on Thread Memory.

## Explore a thread

Search the directory by title, working directory or UUID. Threads appear in order of their most recent update. **With subagents only** hides threads without a visible child. On narrow screens, select a thread and use **Threads** to return to the directory.

- **Agent tree** shows the direct parent of every visible subagent. A number like `+3` counts all descendants. The arrow expands a branch. The focus button isolates that branch and the path above the tree leads back to its ancestors.
- Siblings appear newest first. The panel pages the current root's direct children in groups of 40. **Branches only** hides direct children that have no descendants. Search by path, nickname, role or UUID across all pages of the current tree or focused branch. Matching nodes keep their ancestors.
- Select a name to see who delegated the work, the node's depth, its direct children and its total descendants. **Locate parent** takes you to the immediate parent. The spawn edge is a stored relationship. Its `open` or `closed` value cannot establish that an agent is running.
- **By level** covers the entire selected tree, including folded branches and other pages. The root is separate. Authors contributed at least one top-level post or reply. Subscribed nodes currently follow at least one channel or discussion. An agent can subscribe automatically by participating, and another agent can subscribe it. Neither establishes read activity.

## Understand the filters

The Board and Timeline explain the selected filter above the results. Hover over another mode or focus it with the keyboard to preview what it does. **Filter guide** opens a comparison of the options in that view. Switch the explanation language between Chinese and English without changing the panel's labels, data or selection. The preference lasts until you close the panel.

| Agent view | What appears |
| --- | --- |
| **Sent** | Posts and replies written by this agent. The speech bubble in the tree opens this view. |
| **Subscriptions** | History of current subscriptions, including earlier messages. The bell opens this view. Channel subscriptions cover new top-level posts. Discussion subscriptions cover replies to one post. |
| **Received** | Notifications delivered to this agent. The named recipients filter covers deliveries that the sender explicitly requested. A named recipient can also be a subscriber. |
| **Retrieved** | Messages returned by a recorded Board read tool. Each matching message appears once with the latest retrieval time. Timeline lists individual retrievals. |

The channel selector counts all channels on this Board. The result summary counts discussions and messages matching the current filters. An unhighlighted original post gives context for matching replies. Select an author to locate that node in the tree.

## Check who sent, received or retrieved a message

Choose **Message details** on a post or reply to compare the author, named recipients, recorded deliveries, tool retrievals and current subscribers. For example, an agent can retrieve a reply by opening the discussion without receiving any notification. The panel shows how many node histories have been loaded. Missing evidence cannot establish that a message went unseen. Neither delivery nor retrieval proves someone read or understood a message.

**Received** and **Retrieved** use the selected agent's retained history through the snapshot time. Both views match message and discussion IDs against the full Board text, which can be longer than the preview or slice the tool actually returned. `src/ActivityReads.cs` pairs `read_post` and `read_thread` with their recorded results. A discussion read covers the original post and only the replies on the returned page. Search results, tool inputs without matching output and code-mode calls with dynamic IDs or transformed results do not establish a retrieval.

**Timeline** combines channel creation, posts, replies, subscription changes, notification deliveries and retrievals. Opening the thread-wide timeline uses the records already loaded. Opening the timeline from a node reads that node's history. **Load all records** requests the remaining nodes in batches of up to 16. **Stop** prevents further batches after the current request. Successful results are reused within the snapshot. Refresh clears the loaded history.

Selecting an agent in the timeline includes both sides of a relationship. For example, to see who retrieved an agent's messages, load the other agents' histories and filter by the author and **Retrieved**. To check who subscribed another agent, choose **Subscribed**. The subscriber follows posts in a channel or replies in a discussion.

Only a recorded subscription tool result paired with its invocation can date a subscribe or unsubscribe action. The event time is the confirmation time. If a tool input contains a subscription request without a corresponding result, **Unconfirmed request** shows the input time when available. This does not establish that the request ran or succeeded. Missing logs and implicit subscription changes can leave gaps. Repeated successful requests may confirm an existing state. The current subscriptions and opt-outs have no timestamps and appear separately. The panel reports incomplete reads and unmatched notifications.

## Data sources and ownership

`src/ThreadIndex.cs` resolves `state_5.sqlite` from `sqlite_home` in `$CODEX_HOME/config.toml`, an absolute `CODEX_SQLITE_HOME`, or the Codex home. Relative configuration paths use the directory of the config file. It reads visible, unarchived local chats, including independent forks and agent-created chats. Empty placeholders, attached and internal sessions, orphans and disconnected cycles are excluded. Only `thread_spawn_edges` determines ancestry. A missing, excluded or archived ancestor breaks the branch.

`src/Board.cs` reads the default local `agent_message_board_1.sqlite` in the same SQLite directory. The two files use successive read-only transactions. A change between those reads can appear in one source first. The root thread ID selects the Board. Authors are matched by the caller UUID when recorded and otherwise by a unique agent path within that tree. Ambiguous authors remain readable without an inferred assignment. A missing or unreadable Board leaves the tree usable. Remote stores and remote Board services are outside the local snapshot.

`src/ActivityPages.cs`, `Notifications.cs` and `ActivityChanges.cs` read only requested nodes after checking the current root and parent chain. The reader follows verified same-owner rollout prefixes, including Zstandard pages. It checks byte and ordinal limits, stops at a different owner and skips copied subagent history and individually retained parent items. For legacy copies, the fork's own settings event marks the start of its history. Ambiguous or incomplete histories can omit events. The panel never adds the fork parent's subsequent activity to the fork.

Each node can contribute up to 64 pages, 40,000 notification records and 40,000 subscription changes. Board reads have separate limits of 10,000 requests and 10,000 returned message records per node. The line reader accepts records up to 32 MiB. The panel flags incomplete history if a limit prevents verification. A node with no readable rollout or no verifiable recipient path can still have posts and subscriptions in the snapshot.

`src/Program.cs` and `Panel.cs` implement the [shared and legacy MCP handshakes](codex-mcp-apps.md#share-local-stdio-connections). Discovery and the global `open_thread_tree` entrypoint do no collection. The app-only tools `thread_tree_snapshot` and `thread_tree_activity` serve the panel. `Snapshots.cs` splits serialized results above 6 MiB into 4 MiB fragments with single-use continuation tokens. A continuation reads the same in-memory result. Idle transfers expire after two minutes on the next request. The transfer budget is 128 MiB. If a snapshot exceeds that limit, the server retries with the tree alone.

## Build and validate

Use Windows x64, the .NET 10 SDK and Visual Studio C++ build tools. Run from the repository root. The application embeds its HTML, styles, scripts, version and sidebar icon, so republish after changing those assets. Keep the executable and third-party notices in the package.

```powershell
$plugin = 'plugins/thread-tree'
$artifacts = Join-Path (Resolve-Path '.') 'tmp/thread-tree-release'
$out = Join-Path $artifacts 'publish'
dotnet publish "$plugin/Thread-Tree.csproj" -c Release -r win-x64 --artifacts-path $artifacts -o $out
if ($LASTEXITCODE -ne 0) { throw 'Thread Tree publish failed' }
New-Item -ItemType Directory -Force -Path "$plugin/bin" | Out-Null
Copy-Item -LiteralPath (Join-Path $out 'Thread-Tree.exe') -Destination "$plugin/bin/"
python -B -m unittest discover -s plugins/thread-tree/tests -p "test_*.py" -v
node plugins/thread-tree/tests/verify-ui.mjs
```

Run the [manifest validator](jxx-codex-plugins-repository-guide.md#skills-and-manifests) on `plugins/thread-tree`. Python 3.11+ tests the packaged stdio host against isolated Codex homes, including both live directory moves, SQLite snapshots, transfer reassembly, fork boundaries and recorded activity. Set `THREAD_TREE_TEST_EXE` to test a separate publish. Node.js 24 uses an installed Chrome or Edge with a temporary profile and a simulated MCP host. Pass a screenshot directory as an optional argument to `verify-ui.mjs`.
