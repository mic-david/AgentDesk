"""Probe a published Windows host without a console, RDP, or a running controller."""

import argparse
import json
from pathlib import Path
import socket
import subprocess
import shutil
import tempfile


def invoke(host, *arguments):
    return subprocess.run(
        [str(host), *arguments],
        creationflags=subprocess.CREATE_NO_WINDOW,
        stdin=subprocess.DEVNULL,
        capture_output=True,
        encoding="utf-8",
        timeout=12,
        check=False,
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path)
    parser.add_argument("--expect-operator", action="store_true", help="verify the native operator build")
    parser.add_argument("--expect-protocol", type=int, choices=(5, 6), default=5,
                        help="required launch protocol (defaults to 5 for existing release checks)")
    args = parser.parse_args()
    host = args.host.resolve(strict=True)

    probe = invoke(host, "--pool-probe")
    if probe.returncode or probe.stderr:
        raise RuntimeError(f"pool probe failed ({probe.returncode}): {probe.stderr}")
    capabilities = json.loads(probe.stdout)
    if capabilities["launchProtocolVersion"] != args.expect_protocol or capabilities["maxSeats"] != 16:
        raise RuntimeError("unexpected published host capability report")
    print(f"PASS published WinExe returns protocol {args.expect_protocol} and capacity 16 through redirected pipes")
    if args.expect_operator:
        if capabilities.get("nativeOperator") is not True:
            raise RuntimeError("the packaged controller does not support native operator windows")
        print("PASS published WinExe advertises native operator mode")
        if capabilities["sessionId"] > 0:
            # The parent-session gate makes this incapable of starting a worker on the current desktop.
            with tempfile.TemporaryDirectory() as isolated:
                candidate = Path(isolated) / host.name
                shutil.copyfile(host, candidate)
                denied = invoke(candidate, "--agent", "--seat", "seat-01", "--parent-session", str(capabilities["sessionId"]))
                if denied.returncode != 7:
                    raise RuntimeError("worker started on the parent session")
                log = Path(isolated, "agent-start-seat-01.jsonl")
                stages = [json.loads(line) for line in log.read_text(encoding="utf-8-sig").splitlines()]
                if stages[0]["stage"] != "managed-entry" or stages[-1]["stage"] != "managed-exit" or stages[-1]["code"] != 7:
                    raise RuntimeError("the real managed agent entry did not record its refusal")
                if any(set(line) - {"utc", "stage", "pid", "session", "parent", "code"} for line in stages):
                    raise RuntimeError("the worker diagnostic exceeded its fixed data schema")
            print("PASS real worker entry rejects parent session and writes bounded startup diagnostics")
        if capabilities["appContainer"]:
            # The invalid seat ID also makes this incapable of launching a workstation outside the sandbox.
            blocked = invoke(host, "--pool", "--seat", "invalid/seat", "--operator-start")
            if blocked.returncode != 7:
                raise RuntimeError("sandboxed operator launch passed the native desktop-context guard")
            print("PASS sandboxed operator launch rejected before any window or connection")

    base = ["--ensure-seat", "16", "--check-only", "--peer-seats", ""]
    invalid = invoke(host, *base, "--controller-port", "17900")
    if invalid.returncode != 2 or not invalid.stderr.strip() or invalid.stdout:
        raise RuntimeError("invalid controller port must fail on stderr before provisioning")
    print("PASS published check-only mode rejects a noncanonical controller port")

    if args.expect_protocol >= 6:
        # This test process is not the registered packaged broker, even on a normal console.
        unowned = invoke(host, "--ensure-seat", "16", "--controller-port", "18016", "--peer-seats", "16",
                         "--task-wake", "--wake-task-id", "a" * 32, "--wake-attempt-id", "b" * 32)
        if unowned.returncode != 2 or unowned.stdout or not unowned.stderr.strip():
            raise RuntimeError("an unregistered process obtained task-start authority")
        print("PASS a validly formed task request from an unregistered process fails before contacting any seat")

    # Keep the test endpoint conclusively offline, including the interval between
    # checking availability and the helper's HTTP request. Never query a live seat.
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as offline:
        offline.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        offline.bind(("127.0.0.1", 18016))
        checked = invoke(host, *base, "--controller-port", "18016",
                         "--initial-width", "800", "--initial-height", "600", "--enable-frame-buffer-redirection")
    if checked.returncode or checked.stderr:
        raise RuntimeError(f"offline check failed ({checked.returncode}): {checked.stderr}")
    result = json.loads(checked.stdout)
    if result["seatId"] != "seat-16" or result["ready"] is not False or result["verifiedPeers"] != 0:
        raise RuntimeError("offline probe did not report the requested isolated seat")
    print("PASS published check-only mode accepts the opt-in display profile on an isolated offline seat")


if __name__ == "__main__":
    main()
