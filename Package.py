"""Create the reproducible AgentDesk public source distribution."""
import argparse
import hashlib
from pathlib import Path
import os
import re
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parent
VERSION = (ROOT / "VERSION").read_text(encoding="ascii").strip()
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", VERSION):
    raise ValueError("Invalid public release version.")
ARCHIVE = f"AgentDesk-v{VERSION}-source.zip"
FILES = {
    "README.zh-CN.md", "assets/brand/agentdesk-logo-color.png", "assets/brand/README.md", "assets/brand/agentdesk-symbol.png", "assets/brand/agentdesk.ico", "src/AgentDesk.Broker/wwwroot/agentdesk-symbol.png", "src/AgentDesk.Broker/wwwroot/favicon.ico",
    ".gitignore", ".gitattributes", ".github/workflows/build.yml", "global.json", "VERSION", "deploy.md", "CHANGELOG.md", "SECURITY.md", "LICENSE", "README.md", "THIRD-PARTY-NOTICES.md", "Package.py",
    "scripts/Build-Release.ps1", "scripts/backend-build.ps1", "scripts/Build-BackendSetup.ps1", "scripts/PortablePackage.py",
    "tests/test_portable_package.py", "tests/diagnostics-privacy.ps1", "tests/backend-transaction.ps1", "tests/agent_integration.py",
    "docs/setup/windows-validation.zh-CN.md", "docs/setup/compatibility-policy.zh-CN.md", "docs/setup/first-run.zh-CN.md", "docs/setup/local-adaptation-prompt.zh-CN.txt",
    "docs/agent-prompt.zh-CN.txt", "docs/client-routing.zh-CN.md",
    "tools/diagnostics/Collect-Compatibility.ps1", "tools/diagnostics/Collect-Compatibility.cmd",
    "native/rdp-connect.json",
    "acceptance/FixtureBuild/FixtureBuild.csproj", "acceptance/InputFixture/Program.cs",
    "tests/broker_http.py", "tests/test_source_package.py", "tests/launcher_current.py", "tests/startup_reuse.py",
    "mcp-config.claude.json.example", "mcp-config.codex.toml.example", "mcp-config.stdio.json.example",
    "mcp-config.vscode.json.example",
    "vendor/termwrap/Backend.ps1", "vendor/termwrap/backend-manifest.json",
    "vendor/termwrap/x64/TermWrap.dll", "vendor/termwrap/x64/Zydis.dll",
    "vendor/termwrap/LICENSE-TermWrap.txt", "vendor/termwrap/LICENSE-Zydis.txt", "vendor/termwrap/LICENSE-Zycore.txt",
}
PROJECTS = (
    "BackendSetup", "Bootstrap", "Broker", "Core", "Diagnostics", "Launcher", "Mcp", "PagefileTrial", "RendererTrial", "Setup",
)
TEST_PROJECTS = (
    "AdapterTests", "ClaimTests", "CleanupHttpHarness", "LauncherTests", "PagefileTrial.Tests", "ProvisionTests",
    "RendererTrial.Tests", "Setup.Tests", "Tests", "TextInputHostTests", "WakeHttpHarness",
)
PATTERNS = [
    *(f"src/AgentDesk.{project}/*{extension}" for project in PROJECTS for extension in (".cs", ".csproj")),
    *(f"tests/AgentDesk.{project}/*{extension}" for project in TEST_PROJECTS for extension in (".cs", ".csproj", ".py")),
    "src/AgentDesk.Broker/wwwroot/*.css", "src/AgentDesk.Broker/wwwroot/*.js", "src/AgentDesk.Broker/wwwroot/*.html",
    "src/AgentDesk.Mcp/tests/smoke.py", "src/AgentDesk.Mcp/tests/wake_http.py",
    "native/src/*/*.cs", "native/src/*/*.csproj", "native/tests/*.cs", "native/tests/*.csproj",
    "native/tests/*.py", "native/tests/*.ps1", "tests/monitor-*.test.cjs", "tests/support/*.cjs",
]


def check_private_text(data, name):
    text = data.decode("utf-8-sig")
    home = str(Path.home()).replace("\\", "/").casefold()
    if home not in ("/", ".") and home + "/" in text.replace("\\\\", "/").replace("\\", "/").casefold():
        raise ValueError(f"Local home directory in {name}")
    if re.search(r"\b[a-z]:/(?:users|documents and settings)/", text.replace("\\\\", "/").replace("\\", "/"), re.I):
        raise ValueError(f"Personal absolute path in {name}")
    if re.search(r"S-1-5-21-(?:\d{6,10}-){3}\d+", text, re.I):
        raise ValueError(f"Personal Windows SID in {name}")


def contents(root):
    names = set(FILES)
    for pattern in PATTERNS:
        names.update(p.relative_to(root).as_posix() for p in root.glob(pattern) if p.is_file())
    for project in PROJECTS:
        if not any(name.startswith(f"src/AgentDesk.{project}/") for name in names):
            raise ValueError(f"Source project missing: {project}")
    for project in TEST_PROJECTS:
        names.add(f"tests/AgentDesk.{project}/AgentDesk.{project}.csproj")
    names.update(("native/src/AiDesktopSeat/AiDesktopSeat.csproj", "native/tests/Tests.csproj",
                  "src/AgentDesk.Broker/wwwroot/index.html", "native/tests/TestPublishedHost.py"))
    return sorted(names)


def read_source(root, name):
    # Windows runners may place their temporary root behind a junction.
    # Resolve that trusted root before checking individual files for links.
    root = root.resolve(strict=True)
    path = root / name
    if path.resolve(strict=True) != path or not path.is_file():
        raise ValueError(f"Expected a regular source file: {name}")
    data = path.read_bytes()
    if path.suffix.lower() not in {".dll", ".exe", ".png", ".ico"}:
        check_private_text(data, name)
    return data


def verify(root, archive):
    names = contents(root)
    with zipfile.ZipFile(archive) as bundle:
        if bundle.namelist() != ["AgentDesk/" + name for name in names] or bundle.testzip():
            raise ValueError("Source ZIP layout or CRC mismatch.")
        for name in names:
            if bundle.read("AgentDesk/" + name) != read_source(root, name):
                raise ValueError("Source ZIP differs from this checkout: " + name)


def build(root, archive):
    archive.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=archive.parent, delete=False) as output:
        temporary = Path(output.name)
    try:
        with zipfile.ZipFile(temporary, "w") as bundle:
            for name in contents(root):
                info = zipfile.ZipInfo("AgentDesk/" + name, (1980, 1, 1, 0, 0, 0))
                info.create_system = 3
                info.external_attr = 0o100644 << 16
                bundle.writestr(info, read_source(root, name), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
        verify(root, temporary)
        os.replace(temporary, archive)
    finally:
        temporary.unlink(missing_ok=True)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    archive.with_suffix(".zip.sha256").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
    return digest


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    options = parser.add_mutually_exclusive_group()
    options.add_argument("--verify", type=Path, metavar="ZIP", help="compare the archive with this source checkout")
    options.add_argument("--output", type=Path, default=ROOT / "dist" / ARCHIVE)
    args = parser.parse_args()
    if args.verify:
        verify(ROOT, args.verify)
        print("Verified", args.verify)
    else:
        print(args.output, build(ROOT, args.output))
