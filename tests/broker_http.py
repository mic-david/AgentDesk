"""Exercise actual HTTP binding, JSON response bodies, browser isolation and lease revocation.

Usage: python tests/broker_http.py <path to compiled AgentDesk.Broker.dll>
Uses six isolated controller addresses and a temporary state directory. Passing the test-only
AgentDesk.CleanupHttpHarness.dll also exercises the production route with synthetic window evidence.
"""
import json
from contextlib import ExitStack
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path


def main():
    dll = Path(sys.argv[1]).resolve(strict=True)
    synthetic_windows = dll.name == "AgentDesk.CleanupHttpHarness.dll"
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def request(path, body=None, headers=None, expected=200):
        options = dict(headers or {})
        data = json.dumps(body).encode() if body is not None else None
        if data is not None:
            options["Content-Type"] = "application/json"
        try:
            response = opener.open(urllib.request.Request(base + path, data=data, headers=options), timeout=4)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            assert response.status == expected, (response.status, path, data)
            return json.loads(data)

    with tempfile.TemporaryDirectory(prefix="agentdesk-http-") as root:
        directory = Path(root)
        config = directory / "seats.json"
        with ExitStack() as held:
            controllers = []
            while len(controllers) < 6:
                unused = held.enter_context(socket.socket())
                unused.bind(("127.0.0.1", 0))
                controller_port = unused.getsockname()[1]
                if controller_port == port:
                    continue
                name = "offline-test" if not controllers else f"offline-{len(controllers) + 1}"
                controllers.append({"id": name, "url": f"http://127.0.0.1:{controller_port}"})
            config.write_text(json.dumps(controllers), encoding="utf-8")
        # Restore a synthetic interrupted cleanup in the private test directory. The configured
        # controller sockets are offline, so a valid browser request must still withhold all titles.
        state_dir = directory / "state"
        state_dir.mkdir()
        retained_seat = controllers[1]["id"]
        retained_task = secrets.token_hex(16)
        identity = "isolated-cleanup-incarnation"
        seats = {c["id"]: {"id": c["id"]} for c in controllers}
        seats[retained_seat].update(taskId=retained_task, leaseGeneration=11, lastIdentity=identity, lastSessionId=888888)
        retained = {"id": retained_task, "clientId": "fixture", "agentName": "cleanup fixture", "title": "mock retained cleanup",
                    "status": "needs_attention", "pendingOutcome": "ended", "leaseGeneration": 11, "seatId": retained_seat,
                    "seatIdentity": identity, "tokenHash": secrets.token_hex(32), "baselineWindows": ["424242/9090", "424245/9200"],
                    "assignedController": {"pid": 424240, "instance": "isolated-controller", "wakeAttemptId": None}}
        seed = {"version": 1, "secret": secrets.token_hex(32), "settings": {"maxSeats": 4}, "tasks": {retained_task: retained},
                "seats": seats, "queue": [], "events": []}
        (state_dir / "pool.json").write_text(json.dumps(seed), encoding="utf-8")
        cmd = ["dotnet", str(dll), "--port", str(port), "--state", str(directory / "state"),
               "--seats", str(config), "--no-provision"]
        with subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as process:
            try:
                for _ in range(100):
                    try:
                        health = request("/api/health")
                        assert health["service"] == "AgentDesk" and health["version"] == 9
                        assert {"dynamicCapacity", "taskWake", "cleanupReport", "retainedSystemWindows"}.issubset(health["capabilities"])
                        break
                    except (urllib.error.URLError, ConnectionError):
                        if process.poll() is not None:
                            raise RuntimeError("Broker failed to start")
                        time.sleep(0.08)
                else:
                    raise TimeoutError("Broker health check timed out")
                request("/api/state", expected=403)
                request("/api/ui/session", headers={"Origin": "https://invalid.example"}, expected=403)
                request("/api/health", headers={"Host": "untrusted.invalid"}, expected=403)
                owner = {"Authorization": "Bearer " + (directory / "state" / "bootstrap.token").read_text().strip()}
                request("/api/ui/launch", {}, expected=403)
                launch = request("/api/ui/launch", {}, owner)
                ui = {"X-AgentDesk-UI": request("/api/ui/session", launch)["uiToken"]}
                request("/api/ui/session", launch, expected=403)
                seat = request("/api/state", headers=ui)["seats"][0]
                assert seat["canLogin"] is False and seat["nativeLogin"] is None
                guard = {"expectedTaskId": None, "leaseGeneration": seat["leaseGeneration"]}
                shutdown_path = "/api/ui/seats/offline-test/shutdown"
                assert not seat["canShutdown"] and seat["shutdownTarget"] is None
                assert seat["shutdownUnavailableReason"] and seat["shutdownStatus"] is None
                shutdown_target = {"identityTag": "A" * 64, "controllerInstance": secrets.token_hex(16),
                                   "controllerPid": 8101, "sessionId": 802, "agentPid": 8102,
                                   "agentStartUtcTicks": "638712864000000001"}
                confirmation = dict(guard, confirm=True, shutdownTarget=shutdown_target)
                for credentials in ({}, owner, dict(ui, Origin="https://invalid.example")):
                    request(shutdown_path, confirmation, credentials, expected=403)
                for malformed in (guard, dict(guard, shutdownTarget=shutdown_target), dict(guard, confirm=True),
                                  dict(confirmation, confirm=False), dict(confirmation, confirm="true"),
                                  dict(confirmation, shutdownTarget=dict(shutdown_target, agentStartUtcTicks=638712864000000001))):
                    request(shutdown_path, malformed, ui, expected=400)
                request(shutdown_path, confirmation, ui, expected=409)
                after_shutdown_request = request("/api/state", headers=ui)["seats"][0]
                assert after_shutdown_request["leaseGeneration"] == guard["leaseGeneration"]
                assert after_shutdown_request["shutdownStatus"] is None and not after_shutdown_request["online"]
                request("/api/ui/seats/offline-test/login", guard, expected=403)
                request("/api/ui/seats/offline-test/login", guard, ui, expected=409)
                request("/api/ui/seats/offline-test/login-return", guard, ui, expected=409)
                assert not seat["canStartLogin"] and seat["startupUnavailableReason"]
                request("/api/ui/seats/offline-test/start-login", guard, expected=403)
                request("/api/ui/seats/offline-test/start-login", guard, ui, expected=422)
                initial = request("/api/state", headers=ui)
                assert initial["settings"]["maxSeats"] == len(initial["seats"]) == 4
                for count in [6, 2, 6]:
                    assert request("/api/ui/settings", {"maxSeats": count}, ui)["ok"]
                    snapshot = request("/api/state", headers=ui)
                    assert snapshot["settings"]["capacityLimit"] == 6
                    assert snapshot["settings"]["maxSeats"] == len(snapshot["seats"]) == count
                    assert [s["id"] for s in snapshot["seats"]] == [s["id"] for s in controllers[:count]]
                    for s in snapshot["seats"]:
                        if synthetic_windows and s["id"] == retained_seat:
                            assert s["online"] and s["sessionId"] == 888888
                        else:
                            assert not s["online"] and s["sessionId"] is None
                request("/api/ui/settings", {"maxSeats": 7}, ui, expected=400)
                body = {"clientId": "test-client", "title": "HTTP integration", "agentName": "test"}
                request("/api/tasks/acquire", body, expected=403)
                request("/api/tasks/acquire/", body, expected=403)
                request("/api/tasks/acquire", body, {"Sec-Fetch-Site": "same-origin"}, expected=403)
                first = request("/api/tasks/acquire", body, owner)
                second = request("/api/tasks/acquire", dict(body, title="second"), owner)
                assert first["status"] == "queued" and first["leaseToken"] != second["leaseToken"]
                path = "/api/tasks/" + first["taskId"]
                lease = {"Authorization": "Bearer " + first["leaseToken"]}
                request(shutdown_path, confirmation, lease, expected=403)
                other = {"Authorization": "Bearer " + second["leaseToken"]}
                generation = {"leaseGeneration": first["leaseGeneration"]}
                report = f"/api/ui/seats/{retained_seat}/cleanup-report"
                def retained_view():
                    snapshot = request("/api/state", headers=ui)
                    return (next(t for t in snapshot["tasks"] if t["id"] == retained_task),
                            next(s for s in snapshot["seats"] if s["id"] == retained_seat))
                before_task, before_seat = retained_view()
                assert before_task["status"] == "needs_attention" and before_task["pendingOutcome"] == "ended"
                assert before_seat["taskId"] == retained_task
                report_guard = {"leaseGeneration": before_seat["leaseGeneration"], "expectedTaskId": retained_task}
                for credentials in ({}, owner, lease, dict(ui, Origin="https://invalid.example")):
                    request(report, report_guard, credentials, expected=403)
                for missing in (None, "", "  "):
                    request(report, dict(report_guard, expectedTaskId=missing), ui, expected=400)
                request(report, {"expectedTaskId": retained_task}, ui, expected=400)
                request(report, dict(report_guard, leaseGeneration="1"), ui, expected=400)
                request(report, dict(report_guard, expectedTaskId=first["taskId"]), ui, expected=409)
                request(report, dict(report_guard, leaseGeneration=report_guard["leaseGeneration"]-1), ui, expected=409)
                if synthetic_windows:
                    details = request(report, report_guard, ui)
                    assert (details["seatId"], details["taskId"], details["leaseGeneration"], details["sessionId"]) == (
                        retained_seat, retained_task, report_guard["leaseGeneration"], 888888)
                    assert details["baselinePresent"] and details["baselineCount"] == 2 and details["currentCount"] == 3
                    assert details["unchangedCount"] == 1 and [v["title"] for v in details["added"]] == ["new synthetic document", "synthetic input host"]
                    assert details["missing"] == [{"processId": 424245, "hwnd": 9200}]
                    assert len(details["current"]) == 3 and details["observedAt"]
                    assert [e["processId"] for e in details["retainedSystemWindows"]] == [424244], details["unresolvedReasons"]
                    assert [w["title"] for w in details["unresolvedAdded"]] == ["new synthetic document"]
                    assert len(details["unresolvedReasons"]) == 1 and not details["windowSetChangedDuringVerification"]
                    assert request(report, report_guard, ui)["retainedSystemWindows"] == details["retainedSystemWindows"]
                    print("PASS production report route retained only the verified synthetic system window and preserved the unknown")
                else:
                    withheld = request(report, report_guard, ui, expected=409)
                    assert not {"baseline", "current", "added", "missing"}.intersection(withheld)
                after_task, after_seat = retained_view()
                assert before_task == after_task and before_seat == after_seat
                request(path, headers=other, expected=401)
                retry = path + "/retry-startup"
                request(retry, generation, expected=401)
                request(retry, generation, other, expected=401)
                request(retry, {"leaseGeneration": first["leaseGeneration"] + 1}, lease, expected=409)
                request(retry, dict(generation, requestUnlock="true"), lease, expected=400)
                # These endpoints are offline and provisioning is disabled. An owner may not
                # open a native sign-in or claim another seat without a blocked reservation.
                request(retry, dict(generation, requestUnlock=True), lease, expected=409)
                request(retry, generation, lease, expected=409)
                assert request(path + "/heartbeat", generation, lease)["status"] == "queued"
                request(path + "/actions", dict(generation, action="screenshot", args={}), lease, expected=409)
                request(path + "/complete", generation, lease, expected=409)
                assert request(path + "/disconnect", generation, lease)["status"] == "ended"
                snapshot = request("/api/state", headers=ui)
                assert snapshot["queue"] == [second["taskId"]]
                assert first["leaseToken"] not in json.dumps(snapshot)
                duplicate = list(cmd)
                duplicate[duplicate.index("--state") + 1] = str(directory / "other-state")
                with socket.socket() as other:
                    other.bind(("127.0.0.1", 0))
                    duplicate[duplicate.index("--port") + 1] = str(other.getsockname()[1])
                result = subprocess.run(duplicate, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=8)
                assert result.returncode != 0 and b"already holds" in result.stderr, "Overlapping broker was not refused"
                print("PASS Kestrel capacity 4->6->2->6, UI and task credentials, cleanup report guards and read-only state, second-process exclusion")
            finally:
                process.terminate()
                process.wait(timeout=10)


if __name__ == "__main__":
    main()
