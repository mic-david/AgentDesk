"""Real loopback HTTP -> production Pool and cold dispatch, with synthetic replacement peers."""
import json
from pathlib import Path
import subprocess
import sys
import time
from urllib.request import build_opener, ProxyHandler, Request


def check(harness, fault, expected_verifications):
    with subprocess.Popen(["dotnet", str(harness), fault], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, text=True) as host:
        try:
            info = json.loads(host.stdout.readline())
            owner = Path(info["bootstrapFile"]).read_text().strip()
            opener = build_opener(ProxyHandler({}))

            def request(path, token, data=None):
                body = json.dumps(data).encode() if data is not None else None
                req = Request(info["endpoint"] + path, body, headers={"Content-Type": "application/json",
                                                                     "Authorization": "Bearer " + token})
                with opener.open(req, timeout=5) as reply:
                    return json.load(reply)

            task = request("/api/tasks/acquire", owner, {"clientId": "probe-test", "agentName": "fixture", "title": fault})
            path = "/api/tasks/" + task["taskId"]
            deadline = time.monotonic() + 8
            while True:
                state = request(path, task["leaseToken"])
                assert state["status"] == "queued" and state["seatId"] is None, state["status"]
                if state["startup"]["phase"] == "blocked":
                    break
                if time.monotonic() > deadline:
                    raise TimeoutError("The replacement peer was not blocked.")
                time.sleep(.025)
            assert state["startup"]["canRequestUnlock"] is False
            evidence = request("/test/evidence", owner)
            assert len(evidence["launches"]) == 1 and evidence["verifications"] == expected_verifications, evidence
            assert evidence["unlocks"] == evidence["inputs"] == 0
            assert request(path + "/cancel", task["leaseToken"], {"leaseGeneration": state["leaseGeneration"]})["status"] == "ended"
            print("PASS", fault, "receipt mismatch blocked assignment; no input.")
        finally:
            _, error = host.communicate("\n", timeout=8)
            assert host.returncode == 0, error


if __name__ == "__main__":
    dll = Path(sys.argv[1]).resolve(strict=True)
    check(dll, "--replace-before-probe", 0)
    check(dll, "--replace-at-verify", 1)
