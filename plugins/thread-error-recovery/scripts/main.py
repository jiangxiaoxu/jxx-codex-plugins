"""Thread Error Recovery stdio MCP entrypoint. No model tools are exposed."""

import json
import os
from pathlib import Path
import sys
import threading

from ownership import coordinate

PROTOCOLS = {
    "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-07-28",
}


def serve(version: str, initialized: threading.Event, closed: threading.Event):
    negotiated = False
    try:
        # Use a separate buffer so a retired process can exit with its old
        # host still holding the other end of the pipe open.
        with open(0, "rb", closefd=False) as stream:
            for line in stream:
                try:
                    request = json.loads(line)
                except ValueError:
                    continue
                if not isinstance(request, dict):
                    continue
                method = request.get("method")
                if "id" not in request:
                    if negotiated and method == "notifications/initialized":
                        initialized.set()
                    continue
                reply = {"jsonrpc": "2.0", "id": request["id"]}
                if method == "initialize":
                    params = request.get("params")
                    protocol = params.get("protocolVersion") if isinstance(params, dict) else None
                    reply["result"] = {
                        "protocolVersion": protocol if isinstance(protocol, str) and protocol in PROTOCOLS else "2025-11-25",
                        "capabilities": {"tools": {}},
                        "serverInfo": {"name": "thread-error-recovery", "version": version},
                    }
                    negotiated = True
                elif method == "tools/list":
                    reply["result"] = {"tools": []}
                elif method == "ping":
                    reply["result"] = {}
                else:
                    reply["error"] = {"code": -32601, "message": "Method not found"}
                print(json.dumps(reply, separators=(",", ":")), flush=True)
    except BrokenPipeError:
        pass
    finally:
        closed.set()
        initialized.set()


def main():
    root = Path(__file__).parent.parent
    version = json.loads((root / ".codex-plugin/plugin.json").read_bytes())["version"]
    home = Path(os.path.abspath(os.environ.get("CODEX_HOME") or Path.home() / ".codex"))
    home.mkdir(parents=True, exist_ok=True)
    # Load the package before releasing its directory. No relative paths or
    # lazy imports from the retired version are needed for a running listener.
    os.chdir(home)
    initialized, closed = threading.Event(), threading.Event()
    threading.Thread(target=serve, args=(version, initialized, closed), daemon=True).start()
    initialized.wait()
    if not closed.is_set():
        coordinate(home, version, closed)


if __name__ == "__main__":
    main()
