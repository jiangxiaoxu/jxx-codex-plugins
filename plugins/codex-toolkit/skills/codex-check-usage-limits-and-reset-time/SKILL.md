---
name: codex-check-usage-limits-and-reset-time
description: 查询当前 Codex 账号的已用额度、剩余百分比和本地重置时间。适用于“Codex 还剩多少”“周额度什么时候恢复”等问题，不用于统计单次对话 token 或 API 账单。
---

# 查询额度与重置时间

需要 Python 3.10+ 和 PATH 中的 Codex CLI。每次查询都运行以下命令，将 `<技能目录>` 替换为本文件所在目录的绝对路径。脚本通过标准输入输出连接临时启动的本机 App Server，沿用当前 Codex 登录环境。

```powershell
python -X utf8 -B '<技能目录>/scripts/usage.py'
```

按额度组和实际窗口报告已用、剩余百分比和本机重置日期时间，保留 UTC 偏移。用户只问某一项时优先回答该项。若接口未提供某个周期或时间，明确说明缺失，不推算重置日期或剩余请求次数。若 ordinaryUsageAllowed 为 false，提示常规用量当前不可用。

查询失败时报告错误。若提示未登录，请用户在本机 Codex 完成登录后重试。不要从历史会话估算实时额度。
