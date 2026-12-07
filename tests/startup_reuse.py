"""Verify new-download reopening against an already running zero-seat instance."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import urllib.request

from launcher_current import verify_fixture
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import PortablePackage as portable


def run(output):
    staging = output / ".build"
    staging.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="reopen-", dir=staging) as scratch:
        base = Path(scratch)
        runtime = portable.sdk_host().parent
        patch = portable.common_patch(runtime)
        runtime_files = portable.runtime_layout(patch, lambda p: (runtime / p).read_bytes(), lambda p: (runtime / p).is_file())
        old, fresh = base / "original install", base / "new download"
        for target in (old, fresh):
            for name in ("broker-v09", "launcher", "mcp-v06"):
                shutil.copytree(output / "release" / name, target / "release" / name)
            shutil.copyfile(output / "AgentDesk.exe", target / "AgentDesk.exe")
            for name in runtime_files:
                file = target / ".runtime" / name
                file.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(runtime / name, file)
        seats = old / "zero-seats.json"
        seats.write_text("[]", encoding="utf-8")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        origin = f"http://127.0.0.1:{port}"
        record = old / "runtime/launcher.json"
        peer = None
        def launch(root, extra=(), gui=False):
            env = dict(os.environ, DOTNET_ROOT=str(root / ".runtime"), DOTNET_ROOT_X64=str(root / ".runtime"), DOTNET_MULTILEVEL_LOOKUP="0")
            app = root / "AgentDesk.exe" if gui else root / "release/launcher/AgentDesk.Launcher.exe"
            return subprocess.run([app, "--port", str(port), "--no-browser", *extra], env=env, cwd=root,
                                  capture_output=True, timeout=30)
        try:
            first = launch(old, ["--no-provision", "--seats", str(seats)])
            assert first.returncode == 0, first.stderr.decode("utf-8", errors="replace")
            peer = json.loads(record.read_bytes())
            registration = record.read_bytes()
            key = (old / "runtime/pool/bootstrap.token").read_bytes()
            pool = old / "runtime/pool/pool.json"
            original_pool = pool.read_bytes() if pool.exists() else None
            opened = launch(fresh)
            assert opened.returncode == 0, opened.stderr.decode("utf-8", errors="replace")
            assert key.strip() not in opened.stdout + opened.stderr
            assert record.read_bytes() == registration
            assert not (fresh / "runtime/pool/bootstrap.token").exists()
            assert not (fresh / "mcp-config.local.json").exists()
            assert launch(fresh, ["--root", str(fresh)]).returncode != 0
            assert launch(fresh, ["--no-provision"]).returncode != 0
            if original_pool is not None:
                assert pool.read_bytes() == original_pool
            # The actual GUI bootstrap must also return promptly while both streams
            # are drained. No browser or real desktop is opened by this fixture.
            reopened = launch(fresh, gui=True)
            assert reopened.returncode == 0, reopened.stderr.decode("utf-8", errors="replace")
            assert record.read_bytes() == registration
            forged = dict(peer, startedUtc="2000-01-01T00:00:00Z")
            record.write_text(json.dumps(forged), encoding="utf-8")
            try:
                rejected = launch(fresh)
                assert rejected.returncode != 0
                assert json.loads(record.read_bytes()) == forged
            finally:
                record.write_bytes(registration)
            with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(origin + "/api/health", timeout=3) as response:
                assert json.load(response)["ok"] is True
            verify_fixture(peer, old / "release/broker-v09/AgentDesk.Broker.exe", origin)
            print("PASS new-directory CLI and GUI reopen original account instance; PID/ledger preserved, no credential migration, forged registration rejected")
        finally:
            if peer:
                verify_fixture(peer, old / "release/broker-v09/AgentDesk.Broker.exe", origin, stop=True)


if __name__ == "__main__":
    run(Path(sys.argv[1]).resolve())
