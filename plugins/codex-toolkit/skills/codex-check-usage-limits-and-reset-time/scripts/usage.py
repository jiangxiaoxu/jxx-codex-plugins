"""Read the active Codex account and its usage limits over one stdio connection."""
import asyncio
import json
import sys
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts"))
from codex_stdio import configure_output, run


async def read_usage(request):
    try:
        identity = await request("account/read", {"refreshToken": False})
    except RuntimeError:
        # Some providers can still report limits without account metadata.
        identity = {}
    limits = await request("account/rateLimits/read", None)
    return report(identity.get("account") or {}, limits)


def report(account, data):
    groups = dict(data.get("rateLimitsByLimitId") or {})
    default = data.get("rateLimits") or {}
    if default:
        groups.setdefault(default.get("limitId") or "codex", default)
    plans = (account.get("planType"), default.get("planType"), (groups.get("codex") or {}).get("planType"))
    plan = next((value for value in plans if value and value != "unknown"), None)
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
    return {
        "account": {
            "type": account.get("type"),
            "email": account.get("email"),
            "planType": plan,
            "workspaceName": account.get("workspaceName"),
        },
        "ordinaryUsageAllowed": data.get("ordinaryUsageAllowed"),
        "windows": windows,
    }


if __name__ == "__main__":
    configure_output()
    try:
        data = asyncio.run(run("codex_usage", read_usage))
        print(json.dumps(data, ensure_ascii=False, indent=2))
    except asyncio.TimeoutError:
        sys.exit("查询本机 Codex App Server 超时（30 秒）")
    except (OSError, RuntimeError, ValueError, KeyError, TypeError) as error:
        sys.exit(f"Codex 用量查询失败，{error}")
