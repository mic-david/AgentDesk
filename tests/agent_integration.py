"""Verify monitor exports and start the existing MCP from the exported configuration.

Usage: python -B tests/agent_integration.py <AgentDesk.Broker exe or dll>
Uses temporary installations with no seats or native provisioning. The portable
case copies the host and the .NET 8 base framework from the build installation.
"""

import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import tomllib
import urllib.error
import urllib.request


ROOT = Path(__file__).resolve().parent.parent
ENDPOINT = "/api/ui/agent-integration"


def parse_configurations(items):
    assert set(items) == {"claude", "codex", "vscode", "stdio"}, items.keys()
    claude = json.loads(items["claude"])["mcpServers"]["agentdesk"]
    codex = tomllib.loads(items["codex"])["mcp_servers"]["agentdesk"]
    vscode = json.loads(items["vscode"])["servers"]["agentdesk"]
    assert vscode.pop("type") == "stdio"
    stdio = json.loads(items["stdio"])
    assert claude == codex == vscode == stdio
    return stdio


def verify_mcp(config, host_trace=None):
    requests = [
        {"id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
        {"method": "notifications/initialized"},
        {"id": 2, "method": "tools/list"},
    ]
    wire = "".join(json.dumps({"jsonrpc": "2.0", **request}) + "\n" for request in requests)
    env = dict(os.environ)
    if host_trace is not None:
        excluded_root = str(host_trace.parent / "invalid-inherited-runtime")
        env.update(DOTNET_ROOT_X64=excluded_root, DOTNET_ROOT=excluded_root,
                   COREHOST_TRACE="1", COREHOST_TRACEFILE=str(host_trace))
    env.update(config["env"])
    exchange = subprocess.run(
        [config["command"], *config["args"]], env=env,
        input=wire, encoding="utf-8", capture_output=True, timeout=10, check=True,
    )
    initialized, tools = (json.loads(line)["result"] for line in exchange.stdout.splitlines())
    assert initialized["protocolVersion"] == "2024-11-05"
    assert initialized["serverInfo"]["version"] == "0.6.0"
    schemas = {tool["name"]: tool["inputSchema"] for tool in tools["tools"]}
    assert set(schemas["desk_acquire"]["required"]) == {"title", "requestKey"}
    assert schemas["desk_wait"]["properties"]["timeoutMs"]["maximum"] == 30_000
    assert set(schemas["desk_retry_startup"]["required"]) == {"taskId", "leaseGeneration"}
    assert {"desk_task_status", "desk_observe", "desk_capabilities", "desk_act", "desk_complete", "desk_cancel"} <= schemas.keys()
    assert {"mouse_drag", "keyboard_type", "app_launch"} <= set(schemas["desk_act"]["properties"]["action"]["enum"])
    if host_trace is not None:
        trace = host_trace.read_text(encoding="utf-8", errors="replace").casefold().replace("/", "\\")
        runtime = Path(config["env"]["DOTNET_ROOT_X64"])
        framework = runtime / "shared" / "Microsoft.NETCore.App"
        selected_clr = next(line for line in trace.splitlines() if line.startswith("coreclr path = "))
        # The Windows native trace may replace Unicode characters with '?'. Check
        # both the unique temporary directory name and the bundled framework suffix.
        assert f"\\{host_trace.parent.name.casefold()}\\" in selected_clr, selected_clr
        assert any(str(clr.relative_to(runtime.parent)).casefold() in selected_clr
                   for clr in framework.glob("8.*/coreclr.dll")), selected_clr


def copy_private_runtime(runtime):
    dotnet = Path(shutil.which("dotnet")).resolve(strict=True)
    runtime.mkdir()
    shutil.copy2(dotnet, runtime / "dotnet.exe")
    shutil.copytree(dotnet.parent / "host" / "fxr", runtime / "host" / "fxr")
    framework = Path("shared") / "Microsoft.NETCore.App"
    versions = list((dotnet.parent / framework).glob("8.*"))
    assert versions, "A .NET 8 build runtime is required"
    for version in versions:
        shutil.copytree(version, runtime / framework / version.name)


def verify_installation(broker, portable):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    origin = f"http://127.0.0.1:{port}"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def request(path, body=None, headers=None, expected=200):
        request_headers = dict(headers or {})
        data = None
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            request_headers["Content-Type"] = "application/json"
        try:
            response = opener.open(urllib.request.Request(origin + path, data=data, headers=request_headers), timeout=4)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            assert response.status == expected, (path, response.status)
            if path == ENDPOINT:
                assert response.headers.get("Cache-Control") == "no-store"
            return json.load(response)

    scratch = ROOT / ".build"
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="mcp-", dir=scratch) as temp:
        directory = Path(temp) / "独立 安装 O'Brien \U0001f4bb"
        isolated_broker = directory / "release" / "broker-v09" / broker.name
        shutil.copytree(broker.parent, isolated_broker.parent)
        mcp = directory / "release" / "mcp-v06" / "AgentDesk.Mcp.exe"
        shutil.copytree((Path(sys.argv[2]).resolve().parent if len(sys.argv) > 2 else ROOT / "release" / "mcp-v06"), mcp.parent)
        runtime = directory / ".runtime"
        if portable:
            copy_private_runtime(runtime)
        bootstrap = directory / "本机 凭据 O'Brien" / "bootstrap.token"
        seats = directory / "seats.json"
        seats.write_text("[]", encoding="utf-8")
        command = [str(isolated_broker)] if broker.suffix.lower() == ".exe" else ["dotnet", str(isolated_broker)]
        command += ["--port", str(port), "--state", str(directory / "state"),
                    "--bootstrap-file", str(bootstrap), "--seats", str(seats), "--no-provision"]
        env = {k: v for k, v in os.environ.items() if k.upper() != "AGENTDESK_MCP_EXECUTABLE"}
        with subprocess.Popen(command, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                              encoding="utf-8", errors="replace") as process:
            try:
                for _ in range(100):
                    try:
                        assert request("/api/health")["ok"]
                        break
                    except (urllib.error.URLError, ConnectionError):
                        if process.poll() is not None:
                            raise RuntimeError(f"Isolated broker exited with code {process.returncode}\n{process.stderr.read()}") from None
                        time.sleep(0.08)
                else:
                    raise TimeoutError("Isolated broker startup timed out")

                bootstrap_value = bootstrap.read_text(encoding="utf-8").strip()
                bearer = {"Authorization": "Bearer " + bootstrap_value}
                request(ENDPOINT, expected=403)
                request(ENDPOINT, headers=bearer, expected=403)
                ticket = request("/api/ui/launch", {}, bearer)
                session = request("/api/ui/session", ticket)["uiToken"]
                auth = {"X-AgentDesk-UI": session}
                request(ENDPOINT, headers={**auth, "Origin": "https://invalid.example"}, expected=403)
                acquired = request("/api/tasks/acquire", {"clientId": "integration-test", "agentName": "Fixture", "title": "Isolated fixture"}, bearer)
                export = request(ENDPOINT, headers=auth)
                serialized = json.dumps(export)
                for secret in (bootstrap_value, session, acquired["leaseToken"], ticket["ticket"]):
                    assert secret not in serialized
                assert export["mcpAvailable"] is True
                configs = export["configurations"]
                assert len(configs) == 4
                assert [(config["filename"], config["format"]) for config in configs] == [
                    ("claude_desktop_config.json", "JSON"), ("config.toml", "TOML"),
                    ("mcp.json", "JSON"), ("agentdesk-stdio.json", "JSON"),
                ]
                stdio = parse_configurations({config["id"]: config["text"] for config in configs})
                expected_env = {"AGENTDESK_BROKER_URL": origin, "AGENTDESK_BOOTSTRAP_FILE": str(bootstrap)}
                if portable:
                    expected_env.update(DOTNET_ROOT_X64=str(runtime), DOTNET_ROOT=str(runtime))
                assert stdio == {"command": str(mcp), "args": ["--stdio"],
                                 "env": expected_env}
                assert export["prompt"]["filename"] == "agentdesk-agent-prompt.zh-CN.txt"
                assert export["prompt"]["text"].splitlines() == (ROOT / "docs" / "agent-prompt.zh-CN.txt").read_text(encoding="utf-8").splitlines()
                verify_mcp(stdio, Path(temp) / "host-trace.txt" if portable else None)
                mcp.unlink()
                assert request(ENDPOINT, headers=auth)["mcpAvailable"] is False
            finally:
                process.terminate()
                process.wait(timeout=10)


def main():
    broker = Path(sys.argv[1]).resolve(strict=True)
    examples = {name: (ROOT / f"mcp-config.{name}.{extension}.example").read_text(encoding="utf-8")
                for name, extension in (("claude", "json"), ("codex", "toml"), ("vscode", "json"), ("stdio", "json"))}
    parse_configurations(examples)
    verify_installation(broker, portable=False)
    verify_installation(broker, portable=True)
    print("AgentDesk exports, secret isolation, MCP v0.6 and private .NET runtime verified")


if __name__ == "__main__":
    main()
