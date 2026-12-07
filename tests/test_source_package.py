import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest
import zipfile


root = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("source_package", root / "Package.py")
package = importlib.util.module_from_spec(spec)
spec.loader.exec_module(package)


class SourceDistribution(unittest.TestCase):
    def test_reproducible_and_private(self):
        with tempfile.TemporaryDirectory() as scratch:
            staging = Path(scratch) / "checkout"
            for name in package.contents(root):
                destination = staging / name
                destination.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(root / name, destination)
            traps = ["runtime/pool/bootstrap.token", "mcp-config.local.json", "src/AgentDesk.Core/bin/Secret.cs",
                     "acceptance/live/private.png", "native/tests/checker-results/detail.json", "release/broker-v08/debug.exe"]
            for name in traps:
                file = staging / name
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_text("private fixture", encoding="utf-8")
            out = Path(scratch) / "source.zip"
            digest = package.build(staging, out)
            self.assertEqual(digest, package.build(staging, out))
            with zipfile.ZipFile(out) as archive:
                self.assertTrue(all("AgentDesk/" + p not in archive.namelist() for p in traps))
                self.assertIn("AgentDesk/native/src/AiDesktopSeat/AiDesktopSeat.csproj", archive.namelist())
            (staging / "README.md").write_text("changed", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "differs"):
                package.verify(staging, out)


if __name__ == "__main__":
    unittest.main()
