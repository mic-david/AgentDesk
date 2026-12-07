using System;
using System.Diagnostics;
using System.IO;

// Shared by the inbox Framework setup helper and the .NET preflight.
internal static class WindowsSystemBinary
{
    internal static bool IsAuthentic(string path)
    {
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var pe = new BinaryReader(file))
            {
                if (file.Length < 64 || pe.ReadUInt16() != 0x5a4d) return false;
                file.Position = 0x3c;
                int offset = pe.ReadInt32();
                if (offset < 0 || offset > file.Length - 6) return false;
                file.Position = offset;
                if (pe.ReadUInt32() != 0x4550 || pe.ReadUInt16() != 0x8664) return false;

                // Windows PowerShell's catalog-aware OS-binary classification is also used
                // immediately before the registry transaction. Keep the PE locked throughout.
                string home = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0");
                var start = new ProcessStartInfo(Path.Combine(home, "powershell.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.SystemDirectory,
                    Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"" +
                        "$ErrorActionPreference='Stop';$env:PSModulePath=[IO.Path]::Combine($PSHOME,'Modules');" +
                        "$s=Microsoft.PowerShell.Security\\Get-AuthenticodeSignature -LiteralPath $env:AGENTDESK_SIGNATURE_FILE;" +
                        "if($s.Status -eq 'Valid' -and $s.IsOSBinary){exit 0};exit 1\""
                };
                start.EnvironmentVariables["PSModulePath"] = Path.Combine(home, "Modules");
                start.EnvironmentVariables["AGENTDESK_SIGNATURE_FILE"] = Path.GetFullPath(path);
                using (var process = Process.Start(start))
                {
                    if (process == null) return false;
                    if (process.WaitForExit(6000)) return process.ExitCode == 0;
                    process.Kill();
                    return false;
                }
            }
        }
        catch (Exception) { return false; }
    }
}
