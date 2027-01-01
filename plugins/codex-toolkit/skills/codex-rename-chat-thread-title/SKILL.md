---
name: codex-rename-chat-thread-title
description: 重命名当前 Codex 会话。使用用户指定的标题，或根据最近的对话内容拟定标题并核对改名结果。
---

# 重命名当前会话

用户指定标题时保留原文。否则根据最新对话的主要任务提炼简短、具体的标题，沿用用户语言和关键项目名，忽略单纯的改名指令。

需要 Python 3.10+ 和 PATH 中的 Codex CLI。在当前会话的 shell 中运行以下命令，将 `<技能目录>` 替换为本文件所在目录的绝对路径，将标题作为一个参数传入。PowerShell 单引号字符串中的单引号写两次。

```powershell
python -X utf8 -B '<技能目录>/scripts/rename.py' '新标题'
```

脚本通过本机 `codex app-server --stdio` 读取环境变量 `CODEX_THREAD_ID` 对应的线程，调用 `thread/name/set`，再用 `thread/read` 核对。直接在目标会话运行，避免子代理取得自己的线程 ID。缺少 ID 时停止，不按最近活动时间猜测目标。

根据返回的 `changed` 和 `title` 简短告知新标题或标题已相同。失败时说明错误，不直接修改本地数据库或会话文件。
