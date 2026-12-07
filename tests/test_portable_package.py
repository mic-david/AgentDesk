"""Offline release tests. The only process launched by AgentDesk.exe is a local probe."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import PortablePackage as portable


def put(root, name, content=b"public fixture"):
    dest = root / name
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_bytes(content)
    return dest


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name) / "AgentDesk"
        self.sdk = Path(self.temp.name) / "sdk"
        self.zip = Path(self.temp.name) / "release.zip"
        self.version = "8.0.30"
        for name in portable.PRODUCT_FILES:
            put(self.root, name)
        for name in portable.PRODUCT_FILES:
            if name.endswith(".example"):
                shutil.copyfile(portable.ROOT / name, self.root / name)
        put(self.root, "backend/release-v09/rdp-connect.json",
            b'{"Server":"127.0.0.2","Port":3389,"EnableCredSsp":true}')
        for name in ("dotnet.exe", "LICENSE.txt", "ThirdPartyNotices.txt", "host/fxr/8.0.30/hostfxr.dll"):
            put(self.sdk, name)
        for name in portable.FRAMEWORKS:
            base = f"shared/{name}/{self.version}/"
            target = ".NETCoreApp,Version=v8.0/win-x64"
            deps = {"runtimeTarget": {"name": target}, "targets": {
                target: {f"{name}.Runtime.win-x64/{self.version}": {"runtime": {"Example.dll": {}}}}}}
            put(self.sdk, base + name + ".deps.json", json.dumps(deps).encode())
            put(self.sdk, base + name + ".runtimeconfig.json", b"{}")
            put(self.sdk, base + "Example.dll")

    def build(self):
        # Synthetic packages exercise archive selection. The real input used by the build
        # command always goes through Authenticode, and the separate probe runs a real host.
        with patch.object(portable, "verify_runtime_binaries"), \
             patch.object(portable, "compile_bootstrap", side_effect=lambda root, path: path.write_bytes(b"fixture")):
            portable.build(self.root, self.sdk, self.zip)

    def test_archive_allowlist_hash_and_repeatability(self):
        secret = b"SYNTHETIC_PRIVATE_TOKEN_CANARY"
        for name in ("runtime/pool/bootstrap.token", "runtime/pool/pool.json", "mcp-config.local.json",
                     "acceptance/screenshots/desktop.png", "release/broker-v08/AgentDesk.Broker.exe",
                     "release/broker-v09/wwwroot/screenshot.png", "release/broker-v09/private.dll",
                     "release/broker-v09/AgentDesk.Broker.pdb", "backend/release-v09/seat.json",
                     "tools/setup/setup.log", "vendor/termwrap/x64/extra.exe", "Debug.cmd"):
            put(self.root, name, secret)
        for name in ("sdk/8.0.400/host.dll", "shared/Microsoft.NETCore.App/8.0.30/private.dll"):
            put(self.sdk, name, secret)
        self.build()
        first = self.zip.read_bytes()
        snapshot = hashlib.sha256(first).hexdigest()
        self.assertEqual(self.zip.with_name("release.zip.sha256").read_text().split()[0], snapshot)
        self.build()
        self.assertEqual(self.zip.read_bytes(), first)
        with zipfile.ZipFile(self.zip) as archive:
            self.assertTrue(all(secret not in archive.read(name) for name in archive.namelist()))
            self.assertIn("AgentDesk/AgentDesk.exe", archive.namelist())
            self.assertIn("AgentDesk/.runtime/host/fxr/8.0.30/hostfxr.dll", archive.namelist())
        with zipfile.ZipFile(self.zip, "a") as archive:
            archive.writestr("AgentDesk/runtime/pool/bootstrap.token", secret)
        with self.assertRaisesRegex(ValueError, "allowlist"):
            portable.verify_archive(self.zip)

    def test_rejects_credential_profile_and_missing_prerequisite(self):
        put(self.root, "backend/release-v09/rdp-connect.json",
            b'{"Server":"127.0.0.2","Port":3389,"EnableCredSsp":true,"Password":"canary"}')
        with self.assertRaisesRegex(ValueError, "RDP profile"):
            self.build()
        (self.root / "vendor/termwrap/x64/TermWrap.dll").unlink()
        with self.assertRaisesRegex(ValueError, "TermWrap"):
            self.build()
        self.assertFalse(self.zip.exists())

    def test_rejects_manifest_hash_mismatch(self):
        self.build()
        corrupt = self.zip.with_name("corrupt.zip")
        with zipfile.ZipFile(self.zip) as original, zipfile.ZipFile(corrupt, "w") as other:
            for item in original.infolist():
                data = original.read(item)
                if item.filename == "AgentDesk/AgentDesk.exe":
                    data = b"changed"
                other.writestr(item, data)
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            portable.verify_archive(corrupt)

    def test_rejects_private_token_in_named_template(self):
        example = "mcp-config.stdio.json.example"
        data = json.loads((self.root / example).read_bytes())
        data["env"]["AGENTDESK_BOOTSTRAP_TOKEN"] = "1" * 64
        put(self.root, example, json.dumps(data).encode())
        with self.assertRaisesRegex(ValueError, "Private value"):
            self.build()


@unittest.skipUnless(os.name == "nt", "Windows x64 process test")
class BootstrapTests(unittest.TestCase):
    def test_private_runtime_and_arguments(self):
        scratch = portable.ROOT / ".build"
        scratch.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=scratch) as work:
            temp = Path(work)
            root = temp / "便携 工位 & windows"
            root.mkdir()
            bootstrap = root / "AgentDesk.exe"
            portable.compile_bootstrap(portable.ROOT, bootstrap)
            image = bootstrap.read_bytes()
            pe = struct.unpack_from("<I", image, 0x3C)[0]
            self.assertEqual(struct.unpack_from("<H", image, pe + 24 + 68)[0], 2)  # Windows GUI
            self.assertIn(b'asInvoker', image)
            other = temp / "relocated" / "AgentDesk.exe"
            other.parent.mkdir()
            portable.compile_bootstrap(portable.ROOT, other)
            self.assertEqual(image, other.read_bytes())

            host = portable.sdk_host()
            patch = portable.common_patch(host.parent)
            local = root / ".runtime"
            runtime = portable.runtime_layout(patch, lambda n: (host.parent / n).read_bytes(),
                                              lambda n: (host.parent / n).is_file())
            # Copy files rather than linking back to the global runtime.
            for name in runtime:
                target = local / name
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(host.parent / name, target)
            installs = subprocess.check_output([local / "dotnet.exe", "--list-runtimes"], text=True, encoding="utf-8")
            self.assertEqual({row.split()[0] for row in installs.splitlines()}, set(portable.FRAMEWORKS))
            # The native muxer substitutes '?' for non-ANSI characters in redirected stdout.
            # The managed probe below reports the exact Unicode path it actually loaded.
            self.assertTrue(all(temp.name in row and patch in row for row in installs.splitlines()))
            self.assertFalse((local / "sdk").exists())

            source = temp / "probe"
            put(source, "NuGet.Config", b'<configuration><packageSources><clear/></packageSources></configuration>')
            put(source, "AgentDesk.Launcher.csproj", b'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType>
              </PropertyGroup></Project>''')
            put(source, "Program.cs", b'''
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var result = new { args, workingDirectory = Environment.CurrentDirectory,
    root = Environment.GetEnvironmentVariable("DOTNET_ROOT"), x64 = Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"),
    lookup = Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP"), framework = RuntimeEnvironment.GetRuntimeDirectory() };
File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "probe.json"), JsonSerializer.Serialize(result));
if (args.Length == 3 && args[1] == "--probe-exit") Environment.Exit(int.Parse(args[2]));
if (args.Length == 2 && args[1] == "--probe-fail") {
 Console.Write(new string('x', 50000));
 Console.Error.Write(new string('y', 50000));
 Console.Error.WriteLine("\\nSTARTUP_FAILURE_\\u4e2d\\u6587"); Environment.Exit(1);
}''')
            destination = root / "release/launcher"
            build_env = dict(os.environ, DOTNET_CLI_HOME=str(temp / "cli"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                             DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1",
                             DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0", MSBuildEnableWorkloadResolver="false",
                             DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true")
            subprocess.run([host, "publish", "AgentDesk.Launcher.csproj", "--configfile", "NuGet.Config",
                            "--disable-build-servers", "--no-self-contained", "-p:NuGetAudit=false", "-m:1",
                            "-c", "Release", "-o", destination], cwd=source, env=build_env, check=True, timeout=120)
            args = ["--no-browser", "--no-provision", "中文 路径\\", 'before\\\\"after', "", "&|%PATH%"]
            env = dict(os.environ, DOTNET_ROOT_X64=str(host.parent), DOTNET_ROOT=str(host.parent),
                       DOTNET_MULTILEVEL_LOOKUP="1")
            subprocess.run([bootstrap, *args], cwd=temp, env=env, check=True, timeout=30,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            result = json.loads((destination / "probe.json").read_bytes())
            self.assertEqual(result["args"], ["--upgrade", *args])
            self.assertEqual(Path(result["workingDirectory"]), root)
            self.assertEqual(Path(result["root"]), local)
            self.assertEqual(Path(result["x64"]), local)
            self.assertEqual(result["lookup"], "0")
            self.assertEqual(Path(result["framework"]), local / "shared/Microsoft.NETCore.App" / patch)
            for status in (4, 5):
                run = subprocess.run([bootstrap, "--probe-exit", str(status)], cwd=temp, env=env, timeout=10)
                self.assertEqual(run.returncode, status)
            self.check_seat_agent_process_options(root, destination, temp, patch)
            self.assertFalse((root / "runtime").exists())
            self.check_startup_failure_capture(root, temp)


    def check_startup_failure_capture(self, root, temp):
        # Invoke the non-UI launcher boundary directly. An error must drain large
        # output, preserve UTF-8 details and create a log even before Broker startup.
        source = put(temp, "StartupFailureHarness.cs", '''
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
class StartupFailureHarness {
 static int Main(string[] args) {
  string root = args[0];
  var assembly = Assembly.LoadFile(Path.Combine(root, "AgentDesk.exe"));
  var run = assembly.GetType("Program", true).GetMethod("RunLauncher", BindingFlags.NonPublic | BindingFlags.Static);
  var start = new ProcessStartInfo(Path.Combine(root, "release", "launcher", "AgentDesk.Launcher.exe"), "--upgrade --probe-fail");
  start.UseShellExecute = false; start.CreateNoWindow = true; start.WorkingDirectory = root;
  start.EnvironmentVariables["DOTNET_ROOT"] = Path.Combine(root, ".runtime");
  start.EnvironmentVariables["DOTNET_ROOT_X64"] = Path.Combine(root, ".runtime");
  object[] call = { start, root, null };
  int result = (int)run.Invoke(null, call);
  string detail = (string)call[2];
  string logfile = Path.Combine(root, "runtime", "launcher.log");
  if (result != 1 || !File.Exists(logfile)) return 81;
  if (!detail.Contains("STARTUP_FAILURE_中文") || !detail.Contains("launcher.log")) return 82;
  string saved = File.ReadAllText(logfile, System.Text.Encoding.UTF8);
  if (!saved.Contains("STARTUP_FAILURE_中文") || saved.Length > 34000) return 83;
  return 0;
 }
}'''.encode("utf-8"))
        target = temp / "StartupFailureHarness.exe"
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([compiler, "/nologo", "/codepage:65001", "/target:exe", "/platform:x64", "/out:" + str(target),
                        source], check=True, timeout=20)
        subprocess.run([target, root], cwd=temp, check=True, timeout=20)

    def check_seat_agent_process_options(self, root, launcher_fixture, temp, patch):
        # Only the process-options factory is invoked. The packaged executable under
        # test is a renamed copy of the JSON-writing probe, with no WTS or RDP code.
        fake_host = root / "backend/release-v09"
        shutil.copytree(launcher_fixture, fake_host)
        (fake_host / "probe.json").unlink()
        (fake_host / "AgentDesk.Launcher.exe").rename(fake_host / "MultiSessionSeatHost.exe")
        harness_source = put(temp, "InspectStart.cs", b'''
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
class InspectStart {
    static int Main(string[] args) {
        string root = Path.GetFullPath(args[0]);
        var assembly = Assembly.LoadFile(Path.Combine(root, "AgentDesk.exe"));
        var factory = assembly.GetType("Program", true).GetMethod("SeatAgentStartInfo",
            BindingFlags.Static | BindingFlags.NonPublic);
        var options = (ProcessStartInfo)factory.Invoke(null, new object[] { root, "seat-02", 407 });
        string expected = Path.Combine(root, "backend", "release-v09", "MultiSessionSeatHost.exe");
        if (options.FileName != expected || options.UseShellExecute || !options.CreateNoWindow) return 81;
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(expected), "AgentDesk.Launcher.dll"))) return 82;
        using (var probe = Process.Start(options)) {
            if (!probe.WaitForExit(8000)) return 83;
            return probe.ExitCode;
        }
    }
}''')
        harness = temp / "InspectStart.exe"
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([compiler, "/nologo", "/target:exe", "/platform:x64", "/out:" + str(harness),
                        harness_source], cwd=temp, check=True, timeout=20)
        invalid = str(temp / "absent-global-runtime")
        env = dict(os.environ, DOTNET_ROOT=invalid, DOTNET_ROOT_X64=invalid, DOTNET_MULTILEVEL_LOOKUP="1")
        subprocess.run([harness, root], cwd=temp, env=env, check=True, timeout=12)
        result = json.loads((fake_host / "probe.json").read_bytes())
        self.assertEqual(result["args"], ["--agent", "--seat", "seat-02", "--parent-session", "407"])
        self.assertEqual(Path(result["workingDirectory"]), fake_host)
        self.assertEqual(Path(result["x64"]), root / ".runtime")
        self.assertEqual(Path(result["root"]), root / ".runtime")
        self.assertEqual(result["lookup"], "0")
        self.assertEqual(Path(result["framework"]), root / ".runtime/shared/Microsoft.NETCore.App" / patch)


if __name__ == "__main__":
    unittest.main()
