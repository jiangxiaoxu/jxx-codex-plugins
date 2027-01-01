---
name: codex-check-usage-limits-and-reset-time
description: 查询 Codex 额度和本地重置时间，同时显示当前登录方式、邮箱、套餐和工作区。适用于“Codex 还剩多少”“周额度什么时候恢复”等问题，不用于统计单次对话 token 或 API 账单。
---

# 查询额度与重置时间

需要 Python 3.10+ 和 PATH 中的 Codex CLI。每次查询都运行以下命令，将 `<技能目录>` 替换为本文件所在目录的绝对路径。脚本通过标准输入输出连接临时启动的本机 App Server，沿用当前 Codex 登录环境。

```powershell
python -X utf8 -B '<技能目录>/scripts/usage.py'
```

先用一行标明当前账号，按 `account` 中实际返回的登录方式（`type`）、邮箱（`email`）、套餐（`planType`）和工作区（`workspaceName`）展示，例如「ChatGPT · name@example.com · Plus · 设计组」。保留套餐的具体档位，如 `promax` 显示为 Pro (Max)。省略缺失项。无法识别账号时明确说明账号信息不可用，仍报告已查到的额度。不要据此推断未登录。

再按额度组和实际窗口报告已用、剩余百分比和本机重置日期时间，保留 UTC 偏移。用户只问某一项时，在账号行后优先回答该项。若接口未提供某个周期或时间，明确说明缺失，不推算重置日期或剩余请求次数。若 `ordinaryUsageAllowed` 为 false，提示常规用量当前不可用。

查询失败时报告错误。若提示未登录，请用户在本机 Codex 完成登录后重试。不要从历史会话估算实时额度。
