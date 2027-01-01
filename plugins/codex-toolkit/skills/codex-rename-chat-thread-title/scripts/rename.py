"""Rename the current Codex thread through a private local stdio connection."""
import asyncio
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "scripts"))
from codex_stdio import configure_output, run


async def rename(request):
    thread_id = os.environ["CODEX_THREAD_ID"]
    title = sys.argv[1].strip()
    params = {"threadId": thread_id, "includeTurns": False}

    async def read():
        thread = (await request("thread/read", params))["thread"]
        if thread["id"] != thread_id:
            raise RuntimeError("返回的线程 ID 与当前线程不一致")
        return thread.get("name")

    if await read() == title:
        return {"changed": False, "title": title}
    await request("thread/name/set", {"threadId": thread_id, "name": title})
    if await read() != title:
        raise RuntimeError("改名请求已提交，但回读的标题与预期不一致")
    return {"changed": True, "title": title}


if __name__ == "__main__":
    configure_output()
    if not os.environ.get("CODEX_THREAD_ID", "").strip():
        sys.exit("缺少 CODEX_THREAD_ID，无法确定当前线程")
    if len(sys.argv) != 2 or not sys.argv[1].strip() or len(sys.argv[1].splitlines()) != 1:
        sys.exit("请传入一个非空的单行标题")
    try:
        result = asyncio.run(run("codex_update_thread_title", rename))
        print(json.dumps(result, ensure_ascii=False))
    except asyncio.TimeoutError:
        sys.exit("本机 Codex App Server 超时，请核对当前标题")
    except (OSError, RuntimeError, ValueError, KeyError, TypeError) as error:
        sys.exit(f"无法确认线程标题，{error}")
