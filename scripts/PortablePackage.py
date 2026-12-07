"""Build and verify the Windows x64 AgentDesk binary release. Requires Python 3.11+."""
import argparse
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import tomllib
import zipfile


ROOT = Path(__file__).resolve().parents[1]
VERSION = (ROOT / "VERSION").read_text(encoding="ascii").strip()
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", VERSION):
    raise ValueError("Invalid public release version.")
ARCHIVE = ROOT / "dist" / f"AgentDesk-v{VERSION}-win-x64.zip"
MANIFEST = "release-manifest.json"
FRAMEWORKS = ("Microsoft.NETCore.App", "Microsoft.AspNetCore.App", "Microsoft.WindowsDesktop.App")
SUFFIXES = (".exe", ".dll", ".deps.json", ".runtimeconfig.json")
COMPONENTS = {
    "release/broker-v09": "AgentDesk.Broker",
    "release/launcher": "AgentDesk.Launcher",
    "release/mcp-v06": "AgentDesk.Mcp",
    "tools/setup": "AgentDesk.Setup",
}
PRODUCT_FILES = {
    f"{directory}/{name}{suffix}"
    for directory, name in COMPONENTS.items() for suffix in SUFFIXES
} | {
    "release/broker-v09/AgentDesk.Core.dll",
    "backend/release-v09/MultiSessionSeatHost.exe",
    "backend/release-v09/rdp-connect.json",
    "tools/setup/AgentDesk.BackendSetup.exe",
    "assets/brand/README.md", "assets/brand/agentdesk-symbol.png", "assets/brand/agentdesk.ico",
    "README.md", "README.zh-CN.md", "assets/brand/agentdesk-logo-color.png",
    "VERSION", "deploy.md", "CHANGELOG.md", "SECURITY.md", "LICENSE", "THIRD-PARTY-NOTICES.md",
    "docs/agent-prompt.zh-CN.txt", "docs/client-routing.zh-CN.md",
    "docs/setup/windows-validation.zh-CN.md", "docs/setup/first-run.zh-CN.md", "docs/setup/compatibility-policy.zh-CN.md", "docs/setup/local-adaptation-prompt.zh-CN.txt",
    "tools/diagnostics/Collect-Compatibility.ps1", "tools/diagnostics/Collect-Compatibility.cmd",
    "mcp-config.claude.json.example", "mcp-config.codex.toml.example",
    "mcp-config.stdio.json.example", "mcp-config.vscode.json.example",
    "vendor/termwrap/Backend.ps1", "vendor/termwrap/backend-manifest.json",
    "vendor/termwrap/x64/TermWrap.dll", "vendor/termwrap/x64/Zydis.dll",
    "vendor/termwrap/LICENSE-TermWrap.txt", "vendor/termwrap/LICENSE-Zydis.txt",
    "vendor/termwrap/LICENSE-Zycore.txt",
} | {
    "release/broker-v09/wwwroot/" + name
    for name in ("frames.css", "frames.js", "index.html", "monitor.css", "monitor.js", "agentdesk-symbol.png", "favicon.ico")
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sdk_host():
    host = shutil.which("dotnet.exe")
    require(host, "Build host needs an x64 .NET 8 SDK on PATH.")
    return Path(host)


def compile_bootstrap(root, target):
    # Compile against the desktop's inbox .NET Framework. Roslyn's deterministic
    # output keeps rebuilds byte-identical without making the SDK an end-user dependency.
    framework = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
    host = sdk_host()
    sdk = host.resolve().parent / "sdk"
    compilers = [(int(version.name.split(".")[2]), version / "Roslyn/bincore/csc.dll")
                 for version in sdk.glob("8.0.*") if re.fullmatch(r"8\.0\.\d+", version.name)
                 and (version / "Roslyn/bincore/csc.dll").is_file()]
    require(compilers, "Install an x64 .NET 8 SDK on the build host.")
    compiler = max(compilers)[1]
    subprocess.run([
        host, compiler, "/nologo", "/noconfig", "/nostdlib+", "/target:winexe",
        "/platform:x64", "/deterministic+", "/optimize+", "/codepage:65001",
        "/reference:" + str(framework / "mscorlib.dll"), "/reference:" + str(framework / "System.dll"),
        "/win32icon:" + str(root / "assets/brand/agentdesk.ico"),
        "/out:" + str(target), "Program.cs",
    ], cwd=root / "src/AgentDesk.Bootstrap", check=True)


def common_patch(root):
    parents = [root / "host/fxr", *(root / "shared" / name for name in FRAMEWORKS)]
    choices = set.intersection(*[
        {p.name for p in parent.glob("8.0.*") if p.is_dir() and re.fullmatch(r"8\.0\.\d+", p.name)}
        for parent in parents
    ])
    require(choices, "No matching x64 .NET 8 host, Core, ASP.NET and Windows Desktop patch in " + str(root))
    return max(choices, key=lambda version: int(version.split(".")[-1]))


def runtime_layout(patch, read, exists):
    require(re.fullmatch(r"8\.0\.\d+", patch), "Unsupported runtime patch.")
    files = {"dotnet.exe", f"host/fxr/{patch}/hostfxr.dll", "LICENSE.txt", "ThirdPartyNotices.txt"}
    if exists("shared/eula.txt"):
        files.add("shared/eula.txt")
    target = ".NETCoreApp,Version=v8.0/win-x64"
    for name in FRAMEWORKS:
        base = f"shared/{name}/{patch}/"
        deps = base + name + ".deps.json"
        files.update((deps, base + name + ".runtimeconfig.json"))
        metadata = json.loads(read(deps))
        require(metadata["runtimeTarget"]["name"] == target, f"Expected x64 runtime in {deps}")
        packages = metadata["targets"][target]
        package_name = f"{name}.Runtime.win-x64/{patch}"
        require(set(packages) == {package_name}, f"Unexpected package or runtime version in {deps}")
        package = packages[package_name]
        for group in ("runtime", "native", "resources"):
            for entry in package.get(group, {}):
                # Microsoft .deps files use file names and one locale directory for satellites.
                require(re.fullmatch(r"(?:[A-Za-z0-9-]+/)?[A-Za-z0-9_.+-]+\.(dll|exe)", entry),
                        f"Invalid runtime dependency name in {deps}")
                files.add(base + entry)
        for extra in (".version", "THIRD-PARTY-NOTICES.txt"):
            if exists(base + extra):
                files.add(base + extra)
    return files


def verify_runtime_binaries(paths, root):
    with (root / "dotnet.exe").open("rb") as executable:
        require(executable.read(2) == b"MZ", "Invalid dotnet.exe.")
        executable.seek(0x3C)
        executable.seek(struct.unpack("<I", executable.read(4))[0])
        require(executable.read(6) == b"PE\0\0\x64\x86", "The bundled dotnet.exe must be x64.")
    verify = r"""
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
$files = [Console]::In.ReadToEnd() | ConvertFrom-Json
foreach ($p in $files) {
    $s = Get-AuthenticodeSignature -LiteralPath $p
    if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
        throw ('Microsoft Authenticode verification failed for ' + $p)
    }
}
"""
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    binaries = sorted(str(root / name) for name in paths if name.endswith((".dll", ".exe")))
    # Windows PowerShell 5.1 must load its own security module, including when
    # the build has been invoked from PowerShell 7 with a different PSModulePath.
    environment = dict(os.environ, PSModulePath=str(powershell.parent / "Modules"))
    subprocess.run([powershell, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", verify],
                   input=json.dumps(binaries, ensure_ascii=True).encode("ascii"), env=environment, check=True)


def validate_profile(data):
    profile = json.loads(data)
    require(set(profile) == {"Server", "Port", "EnableCredSsp"} and
            isinstance(profile["Server"], str) and ipaddress.ip_address(profile["Server"]).is_loopback and
            type(profile["Port"]) is int and 1 <= profile["Port"] <= 65535 and
            profile["EnableCredSsp"] is True, "RDP profile must contain only a loopback server, port and CredSSP.")


def validate_templates(read):
    expected_env = {"AGENTDESK_BROKER_URL", "AGENTDESK_BOOTSTRAP_FILE", "DOTNET_ROOT_X64", "DOTNET_ROOT"}
    for name in sorted(n for n in PRODUCT_FILES if n.endswith(".example")):
        text = read(name).decode("utf-8-sig")
        require(not re.search(r"(?i)(?:[0-9a-f]{64}|[a-z]:\\+users\\+|sk-[a-z0-9_-]{16,})", text),
                "Private value in template: " + name)
        if ".toml." in name:
            template = tomllib.loads(text)["mcp_servers"]["agentdesk"]
        else:
            template = json.loads(text)
            if ".claude." in name:
                template = template["mcpServers"]["agentdesk"]
            elif ".vscode." in name:
                template = template["servers"]["agentdesk"]
        require(set(template) <= {"type", "command", "args", "env"} and template["args"] == ["--stdio"],
                "Unexpected command options in template: " + name)
        environment = template["env"]
        require(set(environment) == expected_env and environment["AGENTDESK_BROKER_URL"] == "http://127.0.0.1:17900"
                and environment["AGENTDESK_BOOTSTRAP_FILE"].endswith(r"\runtime\pool\bootstrap.token")
                and environment["DOTNET_ROOT_X64"] == environment["DOTNET_ROOT"]
                and environment["DOTNET_ROOT"].endswith(r"\.runtime")
                and template["command"].endswith(r"\release\mcp-v06\AgentDesk.Mcp.exe"),
                "Incorrect portable runtime, credentials or MCP command in template: " + name)


def regular_file(root, name):
    path = root / name
    require(path.is_file() and path.resolve() == root.resolve() / name,
            f"Missing file or unexpected link: {name}")
    return path


def zip_entry(name):
    entry = zipfile.ZipInfo("AgentDesk/" + name, (2000, 1, 1, 0, 0, 0))
    entry.create_system = 3
    entry.external_attr = 0o100644 << 16
    entry.compress_type = zipfile.ZIP_DEFLATED
    return entry


def write_archive(target, files, patch):
    manifest = {"version": VERSION, "rid": "win-x64", "runtimeVersion": patch, "files": []}
    with zipfile.ZipFile(target, "w") as archive:
        for name, source in sorted(files.items()):
            with source.open("rb") as incoming, archive.open(zip_entry(name), "w") as outgoing:
                digest = hashlib.sha256()
                size = 0
                while chunk := incoming.read(1024 * 1024):
                    outgoing.write(chunk)
                    digest.update(chunk)
                    size += len(chunk)
            manifest["files"].append({"path": name, "size": size, "sha256": digest.hexdigest()})
        archive.writestr(zip_entry(MANIFEST), json.dumps(manifest, indent=2).encode("utf-8") + b"\n")


def verify_archive(target):
    with zipfile.ZipFile(target) as archive:
        names = archive.namelist()
        require(len(names) == len(set(names)), "Duplicate archive path.")
        entries = set(names)
        prefix = "AgentDesk/"
        manifest = json.loads(archive.read(prefix + MANIFEST))
        require(manifest["version"] == VERSION and manifest["rid"] == "win-x64", "Wrong product version or RID.")
        runtime_prefix = prefix + ".runtime/"
        runtime = runtime_layout(manifest["runtimeVersion"], lambda name: archive.read(runtime_prefix + name),
                                 lambda name: runtime_prefix + name in entries)
        expected = PRODUCT_FILES | {"AgentDesk.exe"} | {".runtime/" + name for name in runtime}
        require(entries == {prefix + name for name in expected | {MANIFEST}}, "Archive differs from the release allowlist.")
        rows = manifest["files"]
        require([row["path"] for row in rows] == sorted(expected), "Incomplete or unsorted manifest.")
        for row in rows:
            info = archive.getinfo(prefix + row["path"])
            with archive.open(info) as stream:
                digest = hashlib.file_digest(stream, "sha256").hexdigest()
            require(info.file_size == row["size"] and digest == row["sha256"],
                    "Size or SHA-256 mismatch: " + row["path"])
        validate_profile(archive.read(prefix + "backend/release-v09/rdp-connect.json"))
        validate_templates(lambda name: archive.read(prefix + name))
        return len(rows)


def build(root, runtime, target):
    files = {name: regular_file(root, name) for name in sorted(PRODUCT_FILES)}
    validate_profile(files["backend/release-v09/rdp-connect.json"].read_bytes())
    validate_templates(lambda name: files[name].read_bytes())
    patch = common_patch(runtime)
    runtime_paths = runtime_layout(patch, lambda name: regular_file(runtime, name).read_bytes(),
                                   lambda name: (runtime / name).is_file())
    files.update({".runtime/" + name: regular_file(runtime, name) for name in runtime_paths})
    verify_runtime_binaries(runtime_paths, runtime)
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as staging:
        temp = Path(staging)
        bootstrap = temp / "AgentDesk.exe"
        compile_bootstrap(root, bootstrap)
        files["AgentDesk.exe"] = bootstrap
        packed = temp / "package.zip"
        write_archive(packed, files, patch)
        count = verify_archive(packed)
        with packed.open("rb") as stream:
            checksum = hashlib.file_digest(stream, "sha256").hexdigest()
        sidecar = temp / "sum.txt"
        sidecar.write_bytes(f"{checksum}  {target.name}\n".encode("utf-8"))
        packed.replace(target)
        sidecar.replace(target.with_name(target.name + ".sha256"))
    print(f"{target.name}  {count} files  .NET {patch}\nSHA-256 {checksum}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-root", type=Path, help="Microsoft x64 .NET 8 installation or unpacked official runtime root")
    parser.add_argument("--output", type=Path, default=ARCHIVE)
    parser.add_argument("--verify", metavar="ZIP", type=Path, help="verify an existing ZIP and its embedded file manifest")
    args = parser.parse_args()
    if args.verify:
        print(f"{verify_archive(args.verify)} files verified.")
    else:
        runtime = args.runtime_root or sdk_host().parent
        build(ROOT, runtime.resolve(), args.output.resolve())


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        sys.exit(f"Portable package failed: {error}")
