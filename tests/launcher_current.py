"""Verify a private v0.9 launch and same-version upgrade with a retained offline workstation."""
import argparse
from contextlib import ExitStack, contextmanager
import ctypes
from ctypes import wintypes
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import shutil
import secrets
import socket
import subprocess
import tempfile
import time
import urllib.request


def birth_timestamp(kernel, handle):
    kernel.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    created, exited, system, user = (wintypes.FILETIME() for _ in range(4))
    if not kernel.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(system), ctypes.byref(user)):
        raise ctypes.WinError(ctypes.get_last_error())
    ticks = (created.dwHighDateTime << 32) | created.dwLowDateTime
    seconds, fraction = divmod(ticks, 10_000_000)
    started = datetime(1601, 1, 1, tzinfo=timezone.utc) + timedelta(seconds=seconds)
    return f"{started:%Y-%m-%dT%H:%M:%S}.{fraction:07d}Z"


@contextmanager
def fixture_handle(info, expected_exe, expected_origin, *, stop=False):
    if Path(info["executable"]).resolve() != expected_exe.resolve() or info["url"] != expected_origin:
        raise RuntimeError("Unexpected fixture broker metadata; preserving process.")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    access = 0x1000 | 0x100000 | (0x1 if stop else 0)
    handle = kernel.OpenProcess(access, False, info["pid"])
    if not handle:
        if stop and ctypes.get_last_error() == 87:
            yield kernel, None
            return
        raise ctypes.WinError(ctypes.get_last_error())
    kernel.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    kernel.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    try:
        name = ctypes.create_unicode_buffer(32768)
        count = wintypes.DWORD(len(name))
        if not kernel.QueryFullProcessImageNameW(handle, 0, name, ctypes.byref(count)):
            raise ctypes.WinError(ctypes.get_last_error())
        if Path(name.value).resolve() != expected_exe.resolve():
            raise RuntimeError("Unexpected fixture process path; preserving process.")
        if info["startedUtc"].replace("+00:00", "Z") != birth_timestamp(kernel, handle):
            raise RuntimeError("Unexpected fixture process start time; preserving process.")
        yield kernel, handle
    finally:
        kernel.CloseHandle(handle)


def verify_fixture(info, expected_exe, expected_origin, *, stop=False):
    with fixture_handle(info, expected_exe, expected_origin, stop=stop) as (kernel, handle):
        if stop and handle and kernel.WaitForSingleObject(handle, 0) != 0 and (
                not kernel.TerminateProcess(handle, 0) or kernel.WaitForSingleObject(handle, 10000) != 0):
            raise RuntimeError("Fixture broker did not stop.")


@contextmanager
def other_broker(executable, private, environment):
    private.mkdir()
    config = private / "seats.json"
    config.write_text("[]", encoding="utf-8")
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    origin = f"http://127.0.0.1:{port}"
    command = [executable, "--port", str(port), "--state", private / "pool", "--seats", config,
               "--wwwroot", executable.parent / "wwwroot", "--no-provision"]
    with subprocess.Popen(command, cwd=private, env=environment, stdin=subprocess.DEVNULL,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as child:
        try:
            local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            deadline = time.monotonic() + 15
            while True:
                if child.poll() is not None:
                    raise RuntimeError("The second fixture broker exited before its health check.")
                try:
                    with local.open(origin + "/api/health", timeout=1) as response:
                        assert json.load(response)["version"] == 9
                    break
                except OSError:
                    if time.monotonic() >= deadline:
                        raise
                    time.sleep(0.08)
            kernel = ctypes.WinDLL("kernel32", use_last_error=True)
            kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
            kernel.OpenProcess.restype = wintypes.HANDLE
            kernel.CloseHandle.argtypes = [wintypes.HANDLE]
            handle = kernel.OpenProcess(0x1000, False, child.pid)
            if not handle:
                raise ctypes.WinError(ctypes.get_last_error())
            try:
                stamp = birth_timestamp(kernel, handle)
            finally:
                kernel.CloseHandle(handle)
            info = dict(executable=str(executable), pid=child.pid, startedUtc=stamp, url=origin)
            verify_fixture(info, executable, origin)
            yield info
            verify_fixture(info, executable, origin)
            assert child.poll() is None, "Refused upgrade stopped the other broker."
        finally:
            if child.poll() is None:
                child.terminate()  # Popen retains the native handle for this exact test child.
            child.wait(timeout=10)


def retained_revision_upgrade(published, instance, origin, request, allocation_paused):
    canonical = instance / "release/broker-v09/AgentDesk.Broker.exe"
    revised = instance / "release/broker-v09-r2/AgentDesk.Broker.exe"
    shutil.copytree(published / "release/broker-v09", canonical.parent)
    shutil.copytree(published / "release/mcp-v06", instance / "release/mcp-v06")
    record = instance / "runtime/launcher.json"
    ledger = instance / "runtime/pool/pool.json"
    ledger.parent.mkdir(parents=True)
    identity = "seat-01/S-1-5-21-1-2-3-1001/1/17/2601/638712864000000001"
    claim = dict(id="seat-01", lastIdentity=identity, lastSessionId=17, operatorSetup=True, setupAttempted=True,
                 setupStatus="waiting_setup", setupMessage="Synthetic disconnected operator fixture",
                 interruptedSetupIdentity=identity, interruptedSetupSession=17,
                 previousSetupIdentity=identity, previousSetupSession=17)
    ledger.write_text(json.dumps(dict(version=1, secret=secrets.token_hex(32),
                                     settings=dict(maxSeats=1, allocationPaused=allocation_paused),
                                     seats={"seat-01": claim}, tasks={}, queue=[], events=[])), encoding="utf-8")
    credentials = ledger.parent / "bootstrap.token"
    runtime = str(published / ".runtime")
    environment = dict(os.environ, DOTNET_ROOT=runtime, DOTNET_ROOT_X64=runtime, DOTNET_MULTILEVEL_LOOKUP="0")
    config = instance / "seats.json"
    launch = [published / "release/launcher/AgentDesk.Launcher.exe", "--root", instance,
              "--port", origin.rsplit(":", 1)[1], "--seats", config, "--no-browser", "--no-provision"]

    def invoke(upgrade=False):
        return subprocess.run(launch + (["--upgrade"] if upgrade else []), env=environment,
                              stdin=subprocess.DEVNULL, capture_output=True, timeout=45)

    def assert_retained():
        assert request("/api/health")["version"] == 9
        key = credentials.read_text().strip()
        ticket = request("/api/ui/launch", {}, {"Authorization": "Bearer " + key})["ticket"]
        ui = request("/api/ui/session", {"ticket": ticket})["uiToken"]
        state = request("/api/state", headers={"X-AgentDesk-UI": ui})
        assert state["settings"]["allocationPaused"] is allocation_paused and state["settings"]["maxSeats"] == 1
        assert state["queue"] == state["tasks"] == [] and len(state["seats"]) == 1
        seat = state["seats"][0]
        assert seat["id"] == "seat-01" and seat["online"] is False and seat["lastSessionId"] == 17
        assert seat["operatorSetup"] and seat["setupStatus"] == "waiting_setup" and seat["taskId"] is None
        stored = json.loads(ledger.read_bytes())["seats"]["seat-01"]
        assert {k: stored[k] for k in claim} == claim

    # Reserve an unlistening address for the entire run. No startup helper or Windows desktop is used.
    with ExitStack() as held:
        offline = held.enter_context(socket.socket())
        offline.bind(("127.0.0.1", 0))
        if offline.getsockname()[1] == int(origin.rsplit(":", 1)[1]):
            collision = offline
            offline = held.enter_context(socket.socket())
            offline.bind(("127.0.0.1", 0))
            collision.close()
        config.write_text(json.dumps([dict(id="seat-01", url=f"http://127.0.0.1:{offline.getsockname()[1]}")]),
                          encoding="utf-8")
        try:
            first_launch = invoke()
            assert first_launch.returncode == 0, first_launch.stderr.decode("utf-8", errors="replace")
            first_record = record.read_bytes()
            first = json.loads(first_record)
            with fixture_handle(first, canonical, origin) as (kernel, old_handle):
                assert_retained()
                shutil.copytree(canonical.parent, revised.parent)
                def assert_refused(forged):
                    modified = json.dumps(forged).encode("utf-8")
                    record.write_bytes(modified)
                    try:
                        denied = invoke(upgrade=True)
                        assert denied.returncode != 0, "Unverified broker metadata authorized a same-version upgrade."
                        assert kernel.WaitForSingleObject(old_handle, 0) == 258, "The original broker exited after a refused upgrade."
                        assert record.read_bytes() == modified
                        assert_retained()
                    finally:
                        if record.read_bytes() == modified:
                            record.write_bytes(first_record)
                assert_refused(dict(first, startedUtc="2000-01-01T00:00:00.0000000Z"))
                unknown = instance / "release/unregistered/AgentDesk.Broker.exe"
                assert_refused(dict(first, executable=str(unknown)))
                if not allocation_paused:
                    with other_broker(canonical, instance / "other-install", environment) as other:
                        assert_refused(dict(first, pid=other["pid"], startedUtc=other["startedUtc"]))
                    print("PASS same executable and owner with genuine alternate PID and birth, different listener and ledger, both brokers preserved")
                print("PASS forged birth and unregistered path rejected; verified original broker and offline claim remain")
                replacement = invoke(upgrade=True)
                assert replacement.returncode == 0, replacement.stderr.decode("utf-8", errors="replace")
                assert kernel.WaitForSingleObject(old_handle, 5000) == 0, "Verified predecessor still running."
            second = json.loads(record.read_bytes())
            assert second["pid"] != first["pid"]
            verify_fixture(second, revised, origin)
            assert_retained()
            repeat = invoke(upgrade=True)
            assert repeat.returncode == 0 and json.loads(record.read_bytes()) == second
            verify_fixture(second, revised, origin)
            assert_retained()
            print(f"PASS v09 -> v09-r2, rejected forged birth/path, preserved offline claim, allocationPaused={allocation_paused}, stable r2 PID")
        finally:
            if record.exists():
                current = json.loads(record.read_bytes())
                target = Path(current["executable"]).resolve()
                if target not in (canonical.resolve(), revised.resolve()):
                    raise RuntimeError("Unexpected final fixture path; preserving process.")
                verify_fixture(current, target, origin, stop=True)


def run(output):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    scratch = output / ".build"
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="l-", dir=scratch) as folder:
        root = Path(folder) / "中文 工位"
        for component in ("broker-v09", "mcp-v06", "launcher"):
            shutil.copytree(output / "release" / component, root / "release" / component)
        shutil.copyfile(output / "AgentDesk.exe", root / "AgentDesk.exe")
        # Use actual runtime files. The test also works on build hosts that disallow junctions.
        installed = Path(shutil.which("dotnet.exe")).resolve().parent
        runtime = root / ".runtime"
        runtime.mkdir()
        shutil.copyfile(installed / "dotnet.exe", runtime / "dotnet.exe")
        for name in ("host/fxr", "shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App",
                     "shared/Microsoft.WindowsDesktop.App"):
            versions = [p for p in (installed / name).glob("8.0.*") if p.is_dir() and p.name[4:].isdigit()]
            version = max(versions, key=lambda p: int(p.name[4:]))
            shutil.copytree(version, runtime / name / version.name, copy_function=shutil.copyfile)
        seats = root / "seats.json"
        seats.write_text("[]", encoding="utf-8")
        record = root / "runtime/launcher.json"
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        origin = f"http://127.0.0.1:{port}"
        expected_broker = root / "release/broker-v09/AgentDesk.Broker.exe"
        command = [root / "AgentDesk.exe", "--root", root, "--port", str(port),
                   "--seats", seats, "--no-provision", "--no-browser"]

        def request(path, body=None, headers=None):
            headers = dict(headers or {})
            data = None
            if body is not None:
                headers["Content-Type"] = "application/json"
                data = json.dumps(body).encode("utf-8")
            with opener.open(urllib.request.Request(origin + path, data, headers), timeout=4) as response:
                return json.load(response)

        try:
            # The GUI bootstrap and its broker are detached. Give the process tree an independent console stream.
            subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                           check=True, timeout=45)
            info = json.loads(record.read_bytes())
            verify_fixture(info, expected_broker, origin)
            health = request("/api/health")
            assert health["ok"] is True and health["service"] == "AgentDesk" and health["version"] == 9
            key = root / "runtime/pool/bootstrap.token"
            options = json.loads((root / "mcp-config.local.json").read_bytes())["mcpServers"]["agentdesk"]
            assert Path(options["command"]) == root / "release/mcp-v06/AgentDesk.Mcp.exe"
            assert options["env"]["AGENTDESK_BROKER_URL"] == origin
            assert Path(options["env"]["AGENTDESK_BOOTSTRAP_FILE"]) == key
            assert Path(options["env"]["DOTNET_ROOT_X64"]) == runtime
            token = key.read_text().strip()
            assert token
            handoff = request("/api/ui/launch", {}, {"Authorization": "Bearer " + token})
            ui = request("/api/ui/session", {"ticket": handoff["ticket"]})
            state = request("/api/state", headers={"X-AgentDesk-UI": ui["uiToken"]})
            assert state["seats"] == state["tasks"] == state["queue"] == []
            assert state["settings"]["maxSeats"] == state["settings"]["capacityLimit"] == 0
            direct = [root / "release/launcher/AgentDesk.Launcher.exe", *command[1:]]
            repeat = subprocess.run(direct, capture_output=True, check=True, timeout=12)
            assert token.encode() not in repeat.stdout + repeat.stderr
            assert json.loads(record.read_bytes()) == info
            print("PASS portable launcher, Broker v9, zero-seat authenticated state, MCP configuration and verified process reuse")
        finally:
            if record.exists():
                verify_fixture(json.loads(record.read_bytes()), expected_broker, origin, stop=True)
        for paused in (False, True):
            retained_revision_upgrade(root, root.parent / f"retained-{paused}", origin, request, paused)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    run(parser.parse_args().output.resolve())
