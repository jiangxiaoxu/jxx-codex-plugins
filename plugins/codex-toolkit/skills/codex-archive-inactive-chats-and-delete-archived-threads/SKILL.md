---
name: codex-archive-inactive-chats-and-delete-archived-threads
description: "预览闲置的 Codex 会话，按用户选择批量归档。也可永久删除已归档会话，跳过仍有外部引用的会话组并保留引用方。"
---

# Codex 归档与清理会话

按用户请求选择闲置归档或永久删除。仅查看或统计时，闲置归档使用 `preview`，永久删除使用 `--dry-run`。闲置归档不自动触发永久删除。用户已明确要求永久删除归档线程时直接执行，已有授权不重复确认。

使用 Python 3.11+。命令中的 `<skill目录>` 指本文件所在的绝对目录，`<work目录>` 指可写的临时工作目录。使用 `python -X utf8`，无需修改系统编码或环境变量。实际归档或删除需要 PATH 中有支持相应命令的 `codex.exe`，或 `codex.ps1` 和 PowerShell。

本技能必须由当前线程直接执行，不得创建或委派子代理。不得归档或删除当前线程，也不得操作包含当前线程的 spawn 组。脚本必须读取有效的运行时 `CODEX_THREAD_ID`，缺失或无效时停止。不手动传入当前 ID，不设置或修改启动命令的环境变量。当前线程及会级联影响它的组不列入确认选项。

读取和操作必须使用同一 SQLite 目录。`CODEX_HOME` 默认是 `~/.codex`。SQLite 目录依次取 `--sqlite-home`、用户 `config.toml` 的 `sqlite_home`、`CODEX_SQLITE_HOME`、`CODEX_HOME`。若 system/project/managed 层指定了 `sqlite_home`，先查明并显式传入。CLI archive 和 delete 都可能关闭运行中的线程。需要确认非活跃时使用 Codex 桌面端的 `codex_app.read_thread`（`includeTurns=false`）读取当前 `thread.status`。工具不可用时视为状态未知，不以时间戳或正文推断。

## 永久删除已归档线程

**遇到外部引用就跳过被引用的整组，不归档或删除引用方。** 不询问是否清理引用方，不追加引用方 UUID，不自动重试。继续处理不受影响的组，最后分别报告删除、跳过和失败数量。

以下命令仅预览。用户明确要求永久删除后，去掉 `--dry-run`，并用脚本参数限定获批范围和数据目录。

```powershell
python -X utf8 -B "<skill目录>/scripts/delete_archived_threads.py" --dry-run
```

- 只读查询 `state_5.sqlite`，默认选择 `archived = 1` 的主线程。用 `source`、`thread_source` 和 `thread_spawn_edges` 排除子代理，不逐个删除子代理。主线程和全部子代理后代视为一组。正式命令 `codex -c sqlite_home=<绝对路径> delete --force <UUID>` 会级联删除组内所有后代，包括未归档子代理。不直接修改数据库或删除 rollout 文件。
- 已确定清单时用重复的 `--thread-id <UUID>` 限定获批的已归档主线程。单独指定子代理会使整批操作停止，不自动补选主线程。同时指定已归档主线程和它的已归档子代理时，只处理主线程一次。当前线程和 `--exclude-thread-id` 指定线程所在的整组都会保留。
- `--codex-home` 可指定另一套本地 Codex 数据目录。读取 `.jsonl.zst` 需要 Python 的 `zstandard` 包。
- 脚本在调用 CLI 前检查活动和已归档的 rollout，按 `history_base.thread_id` 对应的实际 rollout ID 识别历史引用。仅在 `attached_thread=true` 时用 `forked_from_id` 识别附属聊天，同时检查 SQLite 的 `attached_thread_parent_id`。普通 fork 的 `forked_from_id` 不构成依赖。
- 引用方在本次可删组之外时，即使已归档，也保留被引用组。保留组继续引用的其他组也一并跳过。组内引用由 CLI 统一处理。两个组均在删除范围内时，先处理引用组再处理被引用组。未解除的内部引用环交由 CLI 检查。
- `--dry-run` 不调用删除命令，标准输出按顺序列出可删主线程 UUID。预览与执行都在标准错误中用 `SKIPPED` 报告跳过的组及原因。已知外部引用导致的跳过不算失败。若删除时才出现新引用，保留 CLI 错误并停止处理该组及其依赖，不操作新引用方。
- 顺序处理开始时的候选快照。每次调用 CLI 前重查目标是否仍是已归档主线程、组内成员是否与快照一致。若已恢复、身份变化或成员增减，跳过整组并保留它仍引用的组，不扩大范围或重试。
- 单组失败用 `FAILED` 保留 UUID、退出码和 CLI stderr/stdout，并只读诊断历史引用和附属聊天。CLI 可能只输出 `failed to delete session`，不能据此声称获得完整原因。诊断失败只报告错误。有失败时退出码为 1，否则为 0。
- 每跨过总量的下一个 5% 输出一次已处理数量和实际百分比，包含跳过和失败项。一次跨过多个阈值只输出一条实际进度，完成时输出 100%。没有可删组时不输出进度。不输出单个成功线程日志或额外成功汇总。

本流程依据 Codex CLI 0.180.0 的 `cli/src/main.rs`、`tui/src/session_archive_commands.rs`、`tui/src/app_server_session.rs`、`app-server/src/request_processors/thread_delete.rs`、`thread-store/src/local/delete_thread.rs`、`state/src/runtime/threads.rs` 和 `rollout/src/rollout_reference_index.rs`。schema 或生命周期契约变化时先核对对应版本源码。

## 闲置线程批量归档

默认闲置超过 14 天，可按请求调整。使用 `recency_at_ms`，即 Codex 的最近一轮开始时间，包含自动任务启动的新轮次。普通输出不刷新该字段，老数据可能来自迁移时的 `updated_at`。不要把它当作最后一次人工发言时间。

1. 只读查询聊天，将候选快照写入临时工作目录。

```powershell
python -X utf8 -B "<skill目录>/scripts/archive_inactive_threads.py" preview --days 14 --output "<work目录>/inactive-threads.json"
```

支持 `--codex-home` 和 `--sqlite-home`。只列出未归档主线程，排除子代理、attached chat、当前线程所在组及交互时间未知的组。spawn 组内所有成员都须超过闲置期限，恰好达到期限的不列入。预览不归档任何线程。

2. 使用 `read_thread` 检查候选及其完整 spawn 子树的当前 `thread.status`。任一成员 active 或状态未知就保留整组。将确认非活跃的候选按工作区分组，输出序号、cwd、线程标题、UUID、最近交互时间和子代理数量，不省略会被操作的主线程。仅预览时到此结束。用户要求归档时让用户选择保留项，明确剩余项将连带归档其子代理，未回复时不执行。
3. 用户作出选择后，将保留序号映射回快照 UUID，仅对剩余且获批的组重新确认全部成员非活跃。使用原快照和重复的 `--thread-id` 限定实际操作，不重新全量选择。

```powershell
python -X utf8 -B "<skill目录>/scripts/archive_inactive_threads.py" archive --plan "<work目录>/inactive-threads.json" --thread-id "<获批UUID1>" --thread-id "<获批UUID2>"
```

脚本逐组重查当前 UUID 保护、子代理范围、交互时间和主线程归档状态，有变化就跳过并保留，不自动扩大快照。仅调用同一 SQLite 目录的正式 `codex archive <UUID>`，不修改数据库或移动 rollout。CLI 成功后只读核对组内现存成员均已归档，单组失败继续其余组并返回非零。Agent 负责 `read_thread` 状态检查，脚本不通过 CLI helper 推断实时状态。

## 验证

修改脚本后运行插件内的 [test_thread_maintenance.py](../../tests/test_thread_maintenance.py) 和 skill-creator 的 `quick_validate.py`。测试使用临时 SQLite、模拟 rollout 和模拟 CLI。压缩记录的测试需要 Python 的 `zstandard` 包。
