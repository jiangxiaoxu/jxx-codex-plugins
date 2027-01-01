"""One short-lived Codex App Server connection per skill invocation."""
import asyncio
import json
import shutil
import sys
from itertools import count


def configure_output():
    # Redirected streams can otherwise inherit the Windows ANSI code page.
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")


async def query(server, client_name, action):
    ids = count(1)

    async def send(message):
        line = json.dumps(message, ensure_ascii=False) + "\n"
        server.stdin.write(line.encode("utf-8"))
        await server.stdin.drain()

    async def request(method, params):
        number = next(ids)
        await send({"id": number, "method": method, "params": params})
        while line := await server.stdout.readline():
            reply = json.loads(line.decode("utf-8"))
            if reply.get("id") != number or "method" in reply:
                continue
            if "error" in reply:
                raise RuntimeError(reply["error"].get("message", "RPC failed"))
            return reply["result"]
        raise RuntimeError("本机 Codex App Server 提前关闭连接")

    await request("initialize", {"clientInfo": {"name": client_name, "version": "1.0"}})
    await send({"method": "initialized"})
    return await action(request)


async def run(client_name, action):
    cli = shutil.which("codex")
    if not cli:
        raise RuntimeError("未在 PATH 中找到 Codex CLI")
    server = await asyncio.create_subprocess_exec(
        cli, "app-server", "--stdio", stdin=asyncio.subprocess.PIPE,
        stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL,
        limit=4 * 1024 * 1024)
    try:
        return await asyncio.wait_for(query(server, client_name, action), 30)
    finally:
        server.stdin.close()
        try:
            await asyncio.wait_for(server.communicate(), 3)
        except asyncio.TimeoutError:
            server.kill()
            await server.wait()
