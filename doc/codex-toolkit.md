# Codex 工具箱

在 JXX Codex Plugins 商城中选择 **Codex 工具箱**（`codex-toolkit`）。三个技能都需要手动调用，仅描述需求不会自动触发。在输入框中键入 `$` 后按中文名称选择技能，或直接输入下表中的完整调用名。完整调用名能区分插件和单独安装的同名技能。

| 技能 | 示例 |
| --- | --- |
| [Codex 重命名当前会话](../plugins/codex-toolkit/skills/codex-rename-chat-thread-title/SKILL.md) | `$codex-toolkit:codex-rename-chat-thread-title 根据最近讨论的任务给当前会话起个标题。` |
| [Codex 查询额度与重置时间](../plugins/codex-toolkit/skills/codex-check-usage-limits-and-reset-time/SKILL.md) | `$codex-toolkit:codex-check-usage-limits-and-reset-time 我在用哪个账号和套餐？周额度还剩多少，按本地时间何时重置？` |
| [Codex 归档与清理会话](../plugins/codex-toolkit/skills/codex-archive-inactive-chats-and-delete-archived-threads/SKILL.md) | `$codex-toolkit:codex-archive-inactive-chats-and-delete-archived-threads 只预览超过 14 天没有新一轮活动的会话，按工作区分组。` |

额度报告先显示当前登录方式、邮箱、套餐和工作区，再列出各周期的用量和本地重置时间。脚本在同一条 App Server 连接上调用 `account/read` 和 `account/rateLimits/read`。未提供套餐时，优先采用默认额度中的套餐，其次采用 `codex` 额度组的套餐。缺少账号信息时仍显示可用的额度数据。

归档预览只生成候选清单，批量归档前会让你选择保留项，并再次核对已选会话及子代理的状态。缺少实时状态时保留对应会话组。

永久删除需要单独明确提出。它会删除指定的已归档主会话及其子代理，包括尚未归档的后代。可以先要求“仅列出可删除的已归档会话和跳过原因”。

当前会话所在组和仍有外部引用的组会被保留。单独指定子代理会中止整批操作。脚本在每次删除前复查主会话的归档状态和组成员，发现变化就跳过。复查和 CLI 删除分两步执行，批量清理期间请避免同时恢复或继续这些会话。

## 运行环境

- Windows x64。使用完整工具箱需要在 `PATH` 中提供 Python 3.11+ 和 Codex CLI。仅重命名及查询额度时，Python 3.10 也可用。无需配置 `PYTHONUTF8`。
- 重命名和额度查询使用本机 `codex app-server --stdio`。查询沿用当前登录账号。重命名和会话清理需要当前会话提供 `CODEX_THREAD_ID`。
- 归档依赖 Codex 客户端的 `read_thread` 获取实时状态。归档和删除使用支持 `archive` 和 `delete` 的 `codex.exe`，也支持通过 PowerShell 运行 `codex.ps1`。清理读取本地 `state_5.sqlite`。检查 `.jsonl.zst` 压缩历史的引用时需要在同一 Python 环境安装 `zstandard`，可运行 `python -m pip install zstandard`。

## 维护

发布单元为整个 [codex-toolkit](../plugins/codex-toolkit/) 目录。每个技能在自己的 `agents/openai.yaml` 中定义中文显示名、列表短描述和示例，并将 `policy.allow_implicit_invocation` 设为 `false`。改名和查询分别通过 `rename.py` 和 `usage.py` 调用共享的 [codex_stdio.py](../plugins/codex-toolkit/scripts/codex_stdio.py)，请求结束后关闭连接。归档和删除入口在同一个技能下，共用线程分组、数据目录解析和 CLI 定位逻辑。

## 验证

从仓库根目录按[验证入口](jxx-codex-plugins-repository-guide.md#codex-toolkit)运行单元测试、三次技能校验及一次插件校验。完整测试需要 `zstandard`，校验脚本需要 `PyYAML`。

下面的命令可单独复查关闭 Python UTF-8 模式时的表现。测试使用临时数据库、模拟 CLI 和模拟 App Server，覆盖中文路径、表情字符、旧代码页下的重定向输出、归档范围和引用保护。

```powershell
python -X utf8=0 -B -m unittest discover -s plugins/codex-toolkit/tests -p "test_*.py" -v
```
