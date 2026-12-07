"""Exercise the published stdio process against a loopback, two-task broker fixture."""
import argparse
import base64
import json
import os
import queue
import socket
import secrets
import struct
import subprocess
import threading
import tempfile
import time
import urllib.request
import urllib.error
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def png(width, height):
    def chunk(kind, data):
        return (struct.pack(">I", len(data)) + kind + data +
                struct.pack(">I", zlib.crc32(kind + data)))
    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    pixels = (b"\0" * (1 + width * 3)) * height
    raw = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) +
           chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))
    return base64.b64encode(raw).decode()


class Fixture(BaseHTTPRequestHandler):
    tasks = {}
    acquired = {}
    calls = []
    signals = []
    cold = False
    startup_posts = []
    reservations = []
    failed_captures = set()
    valid_frame = True
    bootstrap = secrets.token_hex(32)

    def log_message(self, *args):
        pass

    def answer(self, payload, code=200):
        data = json.dumps(payload, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def dispatch(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        if self.path == "/api/tasks/acquire":
            if self.headers.get("Authorization") != "Bearer " + self.bootstrap:
                return self.answer(dict(code="forbidden"), 403)
            req = body["clientId"], body["requestId"]
            assert len(req[1]) >= 32
            if req not in self.acquired:
                tid = "task" + str(len(self.tasks) + 1)
                self.acquired[req] = tid
                self.tasks[tid] = dict(taskId=tid, status="queued", seatId=None, leaseGeneration=0,
                                       displayGeneration=0, heartbeatTimeoutSeconds=45, availableActions=["screenshot", "mouse_move",
                                       "mouse_click", "mouse_scroll", "mouse_drag", "mouse_pos", "keyboard_type",
                                       "keyboard_hotkey", "keyboard_press", "app_launch", "window_list", "window_focus",
                                       "selftest_open", "selftest_read", "selftest_close"],
                                       leaseToken="private-token-SECRET-" + tid)
                if self.cold:
                    self.reservations.append(tid)
                    self.tasks[tid]["startup"] = dict(seatId="seat-cold", phase="reserved",
                        message="Native workstation reserved", canRetry=False, canRequestUnlock=False)
            return self.answer(self.tasks[self.acquired[req]])
        parts = self.path.split("/")
        assert parts[1:3] == ["api", "tasks"]
        task = self.tasks[parts[3]]
        if self.headers.get("Authorization") != "Bearer " + task["leaseToken"]:
            return self.answer(dict(code="forbidden"), 403)
        if len(parts) == 4:
            return self.answer({k: v for k, v in task.items() if k != "leaseToken"})
        if body["leaseGeneration"] != task["leaseGeneration"]:
            return self.answer(dict(code="stale_lease"), 409)
        if "displayGeneration" in body and not isinstance(body["displayGeneration"], int):
            return self.answer(dict(code="invalid_request"), 400)
        if parts[4] == "retry-startup":
            assert self.cold and set(body) == {"leaseGeneration", "requestUnlock"}
            unlock = body["requestUnlock"]
            allow = "canRequestUnlock" if unlock else "canRetry"
            current = task.get("startup")
            check_assigned = current is None and unlock and task["status"] in ("running","waiting") and task["taskId"] in self.failed_captures
            if not check_assigned and (not current or not current[allow]):
                return self.answer(dict(code="startup_not_retryable"), 409)
            self.startup_posts.append((task["taskId"], unlock))
            if check_assigned:
                task["status"] = "paused"
                task["startup"] = dict(phase="reserved", seatId=task["seatId"], canRetry=False, canRequestUnlock=False)
            else:
                current.update(phase="unlocking" if unlock else "starting", canRetry=False, canRequestUnlock=False)
            task["leaseGeneration"] += 1
            return self.answer({k: v for k, v in task.items() if k != "leaseToken"})
        if parts[4] in ("heartbeat", "disconnect"):
            self.signals.append((task["taskId"], parts[4], body["leaseGeneration"]))
            if parts[4] == "disconnect":
                task["status"] = "ended" if task["status"] == "queued" else "paused"
            return self.answer({k: v for k, v in task.items() if k != "leaseToken"})
        if parts[4] != "actions":
            task["status"] = {"complete": "completed", "cancel": "ended", "waiting": "waiting",
                              "checkpoint": "queued"}[parts[4]]
            if parts[4] == "waiting" and not body["waiting"]:
                task["status"] = "running"
            if parts[4] == "checkpoint":
                assert body["requestId"] == task.pop("checkpointRequestId")
                task["checkpointRef"] = body["checkpointRef"]
            if self.cold and parts[4] in ("cancel", "complete"):
                task.update(startup=None, seatId=None)
                if task["taskId"] in self.reservations:
                    self.reservations.remove(task["taskId"])
            return self.answer(dict(ok=True))
        action, args = body["action"], body["args"]
        if action == "mouse_move" and body["displayGeneration"] != task["displayGeneration"]:
            return self.answer(dict(code="stale_display"), 409)
        self.calls.append((task["taskId"], action, args))
        data = args
        if action == "screenshot":
            if task["taskId"] in self.failed_captures:
                return self.answer(dict(code="backend_unavailable"), 503)
            data = dict(imageBase64=png(8, 6) if self.valid_frame else "8" * 24,
                        width=8, height=6, mimeType="image/png")
        return self.answer(dict(leaseGeneration=task["leaseGeneration"],
                                displayGeneration=task["displayGeneration"], data=data))

    do_GET = do_POST = dispatch


class Client:
    def __init__(self, executable, endpoint, credential, timeout=8):
        command = [str(executable), "--stdio"]
        if executable.suffix == ".dll":
            command.insert(0, "dotnet")
        self.proc = subprocess.Popen(command, env={**os.environ, "AGENTDESK_BROKER_URL": endpoint,
                                     "AGENTDESK_BOOTSTRAP_FILE": str(credential)},
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.ids = 0
        self.timeout = timeout
        self.responses = queue.Queue()

        def read():
            for line in self.proc.stdout:
                self.responses.put(line)
        threading.Thread(target=read, daemon=True).start()

    def raw(self, line):
        self.proc.stdin.write(line + b"\n")
        self.proc.stdin.flush()

    def send(self, method, params=None, notify=False):
        payload = dict(jsonrpc="2.0", method=method)
        if not notify:
            self.ids += 1
            payload["id"] = self.ids
        if params is not None:
            payload["params"] = params
        self.raw(json.dumps(payload, ensure_ascii=False).encode())
        return self.ids

    def receive(self, request_id):
        line = self.responses.get(timeout=self.timeout)
        assert b"private-token-SECRET-" not in line
        assert Fixture.bootstrap.encode() not in line
        result = json.loads(line)
        assert result["id"] == request_id, result
        return result

    def rpc(self, method, params=None):
        return self.receive(self.send(method, params))

    def tool(self, name, args, *, error=False):
        reply = self.rpc("tools/call", dict(name=name, arguments=args))["result"]
        assert reply["isError"] is error, (name, reply)
        if error:
            return reply["content"][0]["text"]
        result = json.loads(reply["content"][0]["text"])
        if name == "desk_observe":
            assert reply["content"][1] == dict(type="image", mimeType="image/png", data=png(8, 6))
        return result

    def close(self):
        self.proc.stdin.close()
        self.proc.wait(timeout=8)
        assert self.proc.returncode == 0
        assert not self.proc.stderr.read(), "unexpected process diagnostics"


def run(executable):
    directory = tempfile.TemporaryDirectory(prefix="agentdesk-mcp-fixture-")
    credential = Path(directory.name) / "bootstrap.token"
    credential.write_text(Fixture.bootstrap, encoding="ascii")
    server = ThreadingHTTPServer(("127.0.0.1", 0), Fixture)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    endpoint = f"http://127.0.0.1:{server.server_port}"
    client = Client(executable, endpoint, credential)
    other = Client(executable, endpoint, credential)
    try:
        for c, version in [(client, "2025-11-25"), (other, "2024-11-05")]:
            assert c.rpc("tools/list")["error"]["code"] == -32002
            initialization = c.rpc("initialize", dict(protocolVersion=version, capabilities={},
                                   clientInfo=dict(name="smoke", version="1")))
            assert initialization["result"]["protocolVersion"] == version
            c.send("notifications/initialized", notify=True)
        listed = client.rpc("tools/list")["result"]["tools"]
        assert {t["name"] for t in listed} == {"desk_acquire", "desk_act", "desk_observe", "desk_task_status",
                "desk_wait", "desk_capabilities", "desk_checkpoint", "desk_complete", "desk_cancel", "desk_set_waiting",
                "desk_heartbeat", "desk_retry_startup"}
        client.raw(b'{"bad":')
        assert client.receive(None)["error"]["code"] == -32700
        client.raw(b'{"jsonrpc":"2.0","method":"ping","id":1,"id":2}')
        assert client.receive(None)["error"]["code"] == -32700
        client.raw(b" " * (1024 * 1024 + 1))
        assert client.receive(None)["error"]["code"] == -32700
        assert client.rpc("ping")["result"] == {}
        a = dict(requestKey="alpha", title="验证 文本")
        first = client.tool("desk_acquire", a)
        assert first["autoWakeSupported"] is False and first["startupState"] == "feature_unavailable"
        assert "feature_unavailable" in client.tool("desk_retry_startup",
            dict(taskId=first["taskId"], leaseGeneration=first["leaseGeneration"]), error=True)
        assert client.tool("desk_acquire", a) == first
        client.tool("desk_acquire", dict(requestKey="alpha", title="other"), error=True)
        second = client.tool("desk_acquire", dict(requestKey="beta", title="写作"))
        first_id, second_id = first["taskId"], second["taskId"]
        unknown = dict(taskId=first_id)
        other.tool("desk_task_status", unknown, error=True)
        delay = client.tool("desk_wait", dict(taskId=first_id, timeoutMs=40))
        assert delay["status"] == "queued"
        pending = client.send("tools/call", dict(name="desk_wait", arguments=dict(taskId=first_id, timeoutMs=15000)))
        assert client.rpc("ping")["result"] == {}
        client.send("notifications/cancelled", dict(requestId=pending), notify=True)
        assert client.receive(pending)["error"]["code"] == -32800
        for tid, gen in [(first_id, 2), (second_id, 9)]:
            Fixture.tasks[tid].update(status="running", seatId="seat-" + tid, leaseGeneration=gen,
                                      displayGeneration=4)
            description = client.tool("desk_capabilities", dict(taskId=tid))
            assert "keyboard_type" in description["actionSchemas"]
        action = dict(taskId=first_id, leaseGeneration=2, displayGeneration=4, action="mouse_move", args=dict(x=7, y=5))
        client.tool("desk_act", action, error=True)
        frame = client.tool("desk_observe", dict(taskId=first_id))
        assert frame == dict(taskId=first_id, leaseGeneration=2, displayGeneration=4, width=8, height=6)
        client.tool("desk_act", dict(action, args=dict(x=8, y=5)), error=True)
        client.tool("desk_act", dict(action, args=dict(x=0, y=-1)), error=True)
        client.tool("desk_act", dict(action, displayGeneration=3), error=True)
        client.tool("desk_act", dict(action, taskId=second_id, leaseGeneration=9), error=True)
        assert client.tool("desk_act", action)["data"] == dict(x=7, y=5)
        schemas = client.tool("desk_capabilities", dict(taskId=first_id))["actionSchemas"]
        assert "down" not in schemas["mouse_click"]["properties"]["action"]["enum"]
        client.tool("desk_act", dict(action, action="mouse_click", args=dict(action="down", button="left")), error=True)
        Fixture.tasks[first_id]["availableActions"].append("mouse_hold")
        schemas = client.tool("desk_capabilities", dict(taskId=first_id))["actionSchemas"]
        assert "down" in schemas["mouse_click"]["properties"]["action"]["enum"]
        sample_actions = [
            ("mouse_click", dict(x=2, y=1, action="down", button="left")),
            ("mouse_click", dict(x=2, y=1, action="up", button="left")),
            ("mouse_click", dict(x=5, y=4, action="double", button="right")),
            ("mouse_drag", dict(x1=1, y1=2, x2=6, y2=4, steps=8, durationMs=150)),
            ("mouse_scroll", dict(deltaY=-120)), ("mouse_pos", {}),
            ("keyboard_hotkey", dict(keys=["ctrl", "s"])), ("keyboard_press", dict(key="enter")),
            ("app_launch", dict(target="example.exe", args="--demo")), ("window_list", {}),
            ("window_focus", dict(title="测试窗口")),
            ("selftest_open", {}), ("selftest_read", {}), ("selftest_close", {}),
        ]
        for name, args in sample_actions:
            params = dict(taskId=first_id, leaseGeneration=2, action=name, args=args)
            if name in ("mouse_click", "mouse_scroll", "mouse_drag"):
                params["displayGeneration"] = 4
            assert client.tool("desk_act", params)["data"] == args
        Fixture.tasks[first_id]["displayGeneration"] = 5
        assert "stale_display" in client.tool("desk_act", action, error=True)
        client.tool("desk_observe", dict(taskId=first_id))
        Fixture.valid_frame = False
        client.tool("desk_observe", dict(taskId=first_id), error=True)
        client.tool("desk_act", dict(action, displayGeneration=5), error=True)
        Fixture.valid_frame = True
        unicode_text = "第二个工位\n测试 🎨"
        assert client.tool("desk_act", dict(taskId=second_id, leaseGeneration=9, action="keyboard_type",
                                            args=dict(text=unicode_text)))["data"]["text"] == unicode_text
        assert (second_id, "keyboard_type", dict(text=unicode_text)) in Fixture.calls
        Fixture.tasks[second_id]["leaseGeneration"] = 11
        assert "stale_lease" in client.tool("desk_complete", dict(taskId=second_id, leaseGeneration=9), error=True)
        client.tool("desk_task_status", dict(taskId=second_id))
        assert client.tool("desk_complete", dict(taskId=second_id, leaseGeneration=11))["status"] == "completed"
        ref = dict(taskId=first_id, leaseGeneration=2)
        assert client.tool("desk_set_waiting", dict(ref, waiting=True))["status"] == "waiting"
        assert client.tool("desk_set_waiting", dict(ref, waiting=False))["status"] == "running"
        Fixture.tasks[first_id]["checkpointRequestId"] = "checkpoint-1"
        assert client.tool("desk_task_status", dict(taskId=first_id))["checkpointRequestId"] == "checkpoint-1"
        ack = client.tool("desk_checkpoint", dict(ref, requestId="checkpoint-1", checkpointRef="doc-3"))
        assert ack["status"] == "queued" and ack["checkpointRef"] == "doc-3"
        assert client.tool("desk_cancel", dict(taskId=first_id, leaseGeneration=2))["status"] == "ended"
        third = client.tool("desk_acquire", dict(requestKey="background", title="Background liveness"))
        third_id = third["taskId"]
        assert client.tool("desk_heartbeat", dict(taskId=third_id, leaseGeneration=0))["status"] == "queued"
        Fixture.tasks[third_id].update(status="running", seatId="new-seat", leaseGeneration=15)
        deadline = time.monotonic() + 13
        while (third_id, "heartbeat", 15) not in Fixture.signals and time.monotonic() < deadline:
            time.sleep(0.1)
        assert (third_id, "heartbeat", 15) in Fixture.signals
        client.close()
        assert (third_id, "disconnect", 15) in Fixture.signals
        assert Fixture.tasks[third_id]["status"] == "paused" and Fixture.tasks[third_id]["seatId"] == "new-seat"
        other.close()
        print("PASS: MCP lifecycle, bounded frames, schemas, idempotent acquire, cancellable waits, two-task routing, image and input validation, generations, Unicode, cleanup")
    finally:
        for c in [client, other]:
            if c.proc.poll() is None:
                c.proc.kill()
                c.proc.wait(timeout=5)
        server.shutdown()
        server.server_close()
        directory.cleanup()


def run_cold(executable):
    class ColdFixture(Fixture):
        tasks, acquired, startup_posts, reservations, calls = {}, {}, [], [], []
        cold = True

    server = ThreadingHTTPServer(("127.0.0.1", 0), ColdFixture)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    endpoint = f"http://127.0.0.1:{server.server_port}"
    clients = []
    try:
        with tempfile.TemporaryDirectory(prefix="agentdesk-cold-mcp-") as root:
            credential = Path(root) / "bootstrap.token"
            credential.write_text(ColdFixture.bootstrap, encoding="ascii")
            wrong = Path(root) / "wrong.token"
            wrong.write_text(secrets.token_hex(32), encoding="ascii")
            for file in (credential, credential, wrong):
                c = Client(executable, endpoint, file)
                clients.append(c)
                info = c.rpc("initialize", dict(protocolVersion="2025-11-25", capabilities={},
                             clientInfo=dict(name="cold-smoke",version="1")))["result"]
                assert info["serverInfo"]["version"] == "0.6.0"
                c.send("notifications/initialized", notify=True)
            owner, other, denied = clients
            acquire = dict(requestKey="cold-1", title="Observe an automatically prepared workstation")
            assert "403" in denied.tool("desk_acquire", acquire, error=True)
            assert ColdFixture.reservations == []

            start = owner.tool("desk_acquire", acquire)
            key = start["taskId"]
            ref = dict(taskId=key)
            task = ColdFixture.tasks[key]
            assert start["autoWakeSupported"] and start["status"] == "queued" and start["seatId"] is None
            assert (start["startupState"], start["startup"]["phase"], start["nextAction"]) == ("starting", "reserved", "desk_wait")
            assert owner.tool("desk_acquire", acquire) == start and ColdFixture.reservations == [key]
            assert owner.tool("desk_capabilities", ref)["actionSchemas"] == {}
            owner.tool("desk_observe", ref, error=True)
            owner.tool("desk_act", {**ref, "leaseGeneration":0, "action":"keyboard_type", "args":{"text":"fixture"}}, error=True)
            other.tool("desk_retry_startup", {**ref, "leaseGeneration":0}, error=True)
            owner.tool("desk_retry_startup", {**ref, "leaseGeneration":0,"seatId":"seat-other"}, error=True)
            owner.tool("desk_retry_startup", {**ref, "leaseGeneration":0,"password":"synthetic-field"}, error=True)
            assert not ColdFixture.calls and not ColdFixture.startup_posts

            task["startup"].update(phase="starting", message="Awaiting Windows status; password=fixture-value",
                                   futureSecret="private-token-SECRET-undisclosed")
            state = owner.tool("desk_wait", {**ref,"timeoutMs":5000})
            assert state["startup"]["phase"] == "starting" and "If Windows" in state["startupNotice"]
            assert "fixture-value" not in state["startup"]["message"] and "futureSecret" not in state["startup"]

            task["startup"].update(phase="blocked", message="A startup prerequisite failed", canRetry=True)
            for _ in range(2):
                state = owner.tool("desk_wait", {**ref,"timeoutMs":5000})
                assert state["startupState"] == "failed" and state["nextAction"] == "desk_retry_startup"
            assert not ColdFixture.startup_posts, "Reads must not replay a failed startup"
            task["leaseGeneration"] = 1
            assert "409" in owner.tool("desk_retry_startup", {**ref,"leaseGeneration":0}, error=True)
            owner.tool("desk_task_status", ref)
            retry = owner.tool("desk_retry_startup", {**ref,"leaseGeneration":1})
            assert retry["startup"]["phase"] == "starting" and ColdFixture.startup_posts == [(key,False)]
            owner.tool("desk_retry_startup", {**ref,"leaseGeneration":2}, error=True)

            task["startup"].update(phase="blocked", message="Windows desktop is locked", canRequestUnlock=True)
            locked = owner.tool("desk_task_status", ref)
            assert locked["nextAction"] == "request_windows_unlock"
            owner.tool("desk_retry_startup", {**ref,"leaseGeneration":2}, error=True)
            unlock = owner.tool("desk_retry_startup", {**ref,"leaseGeneration":2, "requestUnlock":True})
            assert unlock["startupState"] == "awaiting_windows_credentials"
            assert unlock["nextAction"] == "enter_credentials_in_windows" and unlock["seatId"] is None
            owner.tool("desk_observe",ref,error=True)
            assert not ColdFixture.calls, "No screenshot or input reaches the Windows credential surface"
            assert ColdFixture.startup_posts == [(key,False),(key,True)]

            # Simulate the worker's native validation after the human finishes the Windows dialog.
            # There is deliberately no client-side operation to dismiss or return from that dialog.
            task["startup"].update(phase="verifying")
            checking = owner.tool("desk_wait", {**ref,"timeoutMs":3000})
            assert checking["startup"]["phase"] == "verifying" and checking["nextAction"] == "desk_wait"
            task.update(status="running", seatId="seat-cold", startup=None, leaseGeneration=4, displayGeneration=1)
            ready = owner.tool("desk_wait", {**ref,"timeoutMs":3000})
            assert (ready["startupState"],ready["nextAction"]) == ("ready","desk_observe")
            owner.tool("desk_retry_startup",{**ref,"leaseGeneration":4,"requestUnlock":True},error=True)
            assert owner.tool("desk_observe",ref)["width"] == 8
            ColdFixture.failed_captures.add(key)
            owner.tool("desk_observe",ref,error=True)
            assigned_check = owner.tool("desk_task_status",ref)
            assert assigned_check["canCheckAssignedDesktop"] and assigned_check["nextAction"] == "verify_assigned_desktop"
            owner.tool("desk_act", {**ref, "leaseGeneration":4, "action":"keyboard_type", "args":{"text":"fixture"}}, error=True)
            probe = owner.tool("desk_retry_startup",{**ref,"leaseGeneration":4,"requestUnlock":True})
            assert probe["status"] == "paused" and probe["startup"]["phase"] == "reserved"
            task["startup"].update(phase="blocked",canRequestUnlock=True,message="Confirmed locked desktop")
            assert owner.tool("desk_task_status",ref)["nextAction"] == "request_windows_unlock"
            owner.tool("desk_retry_startup",{**ref,"leaseGeneration":5,"requestUnlock":True})
            ColdFixture.failed_captures.remove(key)
            task.update(status="running", startup=None, leaseGeneration=7)
            assert owner.tool("desk_wait",{**ref,"timeoutMs":2000})["startupState"] == "ready"
            assert owner.tool("desk_observe",ref)["height"] == 6
            assert owner.tool("desk_complete", {**ref,"leaseGeneration":7})["startupState"] == "terminal"

            cancelled = other.tool("desk_acquire",dict(requestKey="cold-2",title="Cancel reserved startup"))
            key2 = cancelled["taskId"]
            assert ColdFixture.reservations == [key2]
            assert other.tool("desk_cancel",dict(taskId=key2,leaseGeneration=0))["status"] == "ended"
            assert ColdFixture.reservations == [] and ColdFixture.startup_posts == [(key,False),(key,True),(key,True),(key,True)]
            print("PASS: v06 MCP default cold reservation, phase-aware wait, blocked/no replay, guarded retry, "
                  "local-only Windows sign-in, automatic ready, credential fencing, ownership, stale generations and cancellation")
    finally:
        for c in clients:
            c.close()
        server.shutdown()
        server.server_close()


def real_queue(executable, broker):
    # Use an isolated state directory and empty seat configuration. Never touch the operator's pool.
    with tempfile.TemporaryDirectory(prefix="agentdesk-mcp-test-") as root:
        config = Path(root) / "seats.json"
        config.write_text("[]", encoding="utf-8")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        endpoint = f"http://127.0.0.1:{port}"
        command = [str(broker), "--port", str(port), "--state", root, "--seats", str(config), "--no-provision"]
        if broker.suffix == ".dll":
            command.insert(0, "dotnet")
        with open(Path(root) / "broker.log", "wb") as log:
            proc = subprocess.Popen(command, stdout=log, stderr=log,
                                    env={**os.environ, "AGENTDESK_BOOTSTRAP_FILE": str(Path(root) / "bootstrap.token")})
            client = None
            try:
                for _ in range(100):
                    if proc.poll() is not None:
                        raise RuntimeError("Isolated broker exited during startup.")
                    try:
                        with urllib.request.urlopen(endpoint + "/api/health", timeout=0.5) as response:
                            assert json.load(response)["service"] == "AgentDesk"
                            break
                    except OSError:
                        time.sleep(0.05)
                else:
                    raise RuntimeError("Timed out waiting for isolated broker.")
                request = urllib.request.Request(endpoint + "/api/tasks/acquire", data=json.dumps(dict(
                    clientId="untrusted", agentName="untrusted", title="no secret")).encode(), headers={"Content-Type":"application/json"})
                try:
                    urllib.request.urlopen(request, timeout=3).close()
                    raise AssertionError("Unauthenticated acquire succeeded")
                except urllib.error.HTTPError as error:
                    assert error.code == 403, error.code
                client = Client(executable, endpoint, Path(root) / "bootstrap.token")
                client.rpc("initialize", dict(protocolVersion="2025-11-25", capabilities={},
                                              clientInfo=dict(name="queue-smoke", version="1")))
                client.send("notifications/initialized", notify=True)
                first = client.tool("desk_acquire", dict(requestKey="actual", title="真实 Broker 排队",
                                                        agentName="stdio-smoke", supportsCheckpoint=True))
                assert first["status"] == "queued" and first["seatId"] is None
                assert first["capabilities"] == ["checkpoint"]
                args = dict(taskId=first["taskId"])
                assert client.tool("desk_wait", {**args, "timeoutMs": 100})["status"] == "queued"
                assert client.tool("desk_capabilities", args)["actionSchemas"] == {}
                client.tool("desk_observe", args, error=True)
                epoch = dict(**args, leaseGeneration=first["leaseGeneration"])
                client.tool("desk_complete", epoch, error=True)
                assert client.tool("desk_cancel", epoch)["status"] == "ended"
                assert client.tool("desk_task_status", args)["status"] == "ended"
                detached = client.tool("desk_acquire", dict(requestKey="queued-detach", title="断开连接"))
                assert detached["heartbeatTimeoutSeconds"] == 45
                assert client.tool("desk_heartbeat", dict(taskId=detached["taskId"],
                                   leaseGeneration=detached["leaseGeneration"]))["status"] == "queued"
                client.close()
                saved = json.loads((Path(root) / "pool.json").read_text(encoding="utf-8-sig"))
                assert saved["tasks"][detached["taskId"]]["status"] == "ended"
                print("PASS: real isolated Kestrel broker + MCP stdio acquire, capability discovery, queue polling, denied observation/completion, cancellation, heartbeat and disconnect")
            finally:
                if client is not None and client.proc.poll() is None:
                    client.proc.kill()
                    client.proc.wait(timeout=5)
                proc.terminate()
                proc.wait(timeout=8)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("executable", type=Path, help="Path to built AgentDesk.Mcp.exe or AgentDesk.Mcp.dll")
    parser.add_argument("--broker", type=Path, help="Also start a temporary real broker on a private port with zero seats")
    options = parser.parse_args()
    run(options.executable.resolve())
    run_cold(options.executable.resolve())
    if options.broker:
        real_queue(options.executable.resolve(), options.broker.resolve())
