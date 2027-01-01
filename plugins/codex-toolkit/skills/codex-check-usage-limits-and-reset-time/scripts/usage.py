"""Read current Codex account limits through a private local stdio connection."""
import asyncio
import json
import sys
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts"))
from codex_stdio import configure_output, run


async def read_limits(request):
    return await request("account/rateLimits/read", None)


def report(data):
    groups = dict(data.get("rateLimitsByLimitId") or {})
    if default := data.get("rateLimits"):
        groups.setdefault(default.get("limitId") or "codex", default)
    windows = []
    for key, group in groups.items():
        for slot in ("primary", "secondary"):
            window = group.get(slot)
            if not window:
                continue
            used = window.get("usedPercent")
            reset = window.get("resetsAt")
            windows.append({
                "limit": group.get("limitName") or key,
                "slot": slot,
                "windowMinutes": window.get("windowDurationMins"),
                "usedPercent": used,
                "remainingPercent": max(0, 100 - used) if used is not None else None,
                "resetLocal": datetime.fromtimestamp(reset).astimezone().isoformat()
                              if reset is not None else None,
            })
    return {"ordinaryUsageAllowed": data.get("ordinaryUsageAllowed"), "windows": windows}


if __name__ == "__main__":
    configure_output()
    try:
        data = asyncio.run(run("codex_usage", read_limits))
        print(json.dumps(report(data), ensure_ascii=False, indent=2))
    except asyncio.TimeoutError:
        sys.exit("查询本机 Codex App Server 超时（30 秒）")
    except (OSError, RuntimeError, ValueError, KeyError, TypeError) as error:
        sys.exit(f"Codex 用量查询失败，{error}")
