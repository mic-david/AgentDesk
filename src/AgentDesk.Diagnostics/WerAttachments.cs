using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentDesk.Diagnostics;

internal static partial class Program
{
    private const int ReportLimitPerBucket = 256;
    private const int AttachmentLimit = 32;
    private sealed record CrashEvent(string Seat, DateTimeOffset WindowStart, DateTimeOffset WindowEnd,
        DateTimeOffset Utc, long? RecordId, Guid? ReportId, uint? ProcessId, string Module, ulong Code, ulong Offset);
    private sealed record WerEvent(DateTimeOffset Utc, Guid ReportId, Guid? IntegratorId, uint? ProcessId,
        string Module, ulong Code, ulong Offset);
    private sealed record Match(string Seat, DateTimeOffset WindowStart, long? EventRecordId, string Basis);
    private sealed record Attachment(string? Name, string Extension, string Kind, long Bytes, DateTime LastWriteUtc);
    private sealed record Evidence(DateTimeOffset EventUtc, Guid ReportId, uint? ProcessId,
        List<Match> Matches, string AttachmentStatus, List<Attachment>? DirectAttachments);
    private sealed record Bucket(string Name, string Status, int FoldersChecked, int UnreadableReportTexts,
        List<Evidence> MatchedReports);

    private static Bucket[] CollectWer(Attempt[] attempts)
    {
        var crashes = new List<CrashEvent>();
        foreach (var attempt in attempts)
        foreach (var row in attempt.Sources.Single(source => source.Channel == "Application").Events)
        {
            var f = row.Fields;
            if (row.Utc is not { } utc || f.GetValueOrDefault("AppName") != "dwm.exe" ||
                f.GetValueOrDefault("ModuleName") is not { } module ||
                !Hex(f.GetValueOrDefault("ExceptionCode"), out var code) || !Hex(f.GetValueOrDefault("FaultingOffset"), out var offset)) continue;
            crashes.Add(new CrashEvent(attempt.Seat, attempt.Incident.StartUtc, attempt.Incident.DisconnectUtc, utc,
                row.RecordId, Id(f.GetValueOrDefault("reportId")), Pid(f.GetValueOrDefault("faultingProcessId")), module, code, offset));
        }

        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string wer = Path.Combine(common, "Microsoft", "Windows", "WER");
        var names = new[] { "ReportArchive", "ReportQueue" };
        if (crashes.Count == 0)
            return names.Select(n => new Bucket(n, "no_matching_application_evidence", 0, 0, [])).ToArray();
        try
        {
            RejectLink(common);
            RejectLink(Path.Combine(common, "Microsoft"));
            RejectLink(Path.Combine(common, "Microsoft", "Windows"));
            RejectLink(wer);
        }
        catch (Exception ex) when (FileIssue(ex))
        {
            return names.Select(n => new Bucket(n, FileStatus(ex), 0, 0, [])).ToArray();
        }
        return names.Select(n => InspectBucket(Path.Combine(wer, n), crashes.ToArray())).ToArray();
    }

    private static Bucket InspectBucket(string path, CrashEvent[] crashes)
    {
        var matched = new List<Evidence>();
        int checkedCount = 0, unreadable = 0;
        string status = "readable";
        try
        {
            RejectLink(path);
            var folders = new DirectoryInfo(path).EnumerateDirectories("AppCrash_dwm.exe_*", SearchOption.TopDirectoryOnly)
                .Where(folder => !folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(folder => folder.LastWriteTimeUtc).Take(ReportLimitPerBucket + 1).ToArray();
            if (folders.Length > ReportLimitPerBucket) status = "truncated";
            foreach (var folder in folders.Take(ReportLimitPerBucket))
            {
                checkedCount++;
                try
                {
                    RejectLink(folder.FullName);
                    var wer = ReadWer(Path.Combine(folder.FullName, "Report.wer"));
                    if (wer == null) continue;
                    var matches = MatchWer(wer, crashes);
                    if (matches.Count > 0) matched.Add(Inventory(folder, wer, matches));
                }
                catch (Exception ex) when (FileIssue(ex)) { unreadable++; }
            }
        }
        catch (Exception ex) when (FileIssue(ex)) { status = FileStatus(ex); }
        return new Bucket(Path.GetFileName(path), status, checkedCount, unreadable, matched);
    }

    private static bool FileIssue(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or InvalidDataException;
    private static string FileStatus(Exception ex) => ex switch
    {
        UnauthorizedAccessException or System.Security.SecurityException => "access_denied",
        DirectoryNotFoundException or FileNotFoundException => "not_found",
        InvalidDataException => "skipped",
        _ => "unavailable"
    };

    private static Guid? Id(string? value) => Guid.TryParse(value, out var guid) && guid != Guid.Empty ? guid : null;
    private static bool Hex(string? value, out ulong number) => ulong.TryParse(
        value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true ? value[2..] : value,
        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
    private static uint? Pid(string? value)
    {
        bool hex = value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true;
        return uint.TryParse(hex ? value![2..] : value, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out uint n) && n > 0 ? n : null;
    }

    private static WerEvent? ReadWer(string report)
    {
        RejectLink(report);
        using var stream = new FileStream(report, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 2 * 1024 * 1024) throw new InvalidDataException();
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            int split = line.IndexOf('=');
            if (split < 1) continue;
            string key = line[..split];
            if (key is "EventType" or "EventTime" or "ReportIdentifier" or "IntegratorReportIdentifier" or "ProcessId"
                or "AppProcessId" or "FaultingProcessId" or "Sig[0].Value" or "Sig[3].Value" or "Sig[6].Value" or "Sig[7].Value")
                fields[key] = line[(split + 1)..].Trim();
        }
        if (fields.GetValueOrDefault("EventType") != "APPCRASH" ||
            !string.Equals(fields.GetValueOrDefault("Sig[0].Value"), "dwm.exe", StringComparison.OrdinalIgnoreCase) ||
            Id(fields.GetValueOrDefault("ReportIdentifier")) is not { } reportId ||
            fields.GetValueOrDefault("Sig[3].Value") is not { } module ||
            !Hex(fields.GetValueOrDefault("Sig[6].Value"), out var code) || !Hex(fields.GetValueOrDefault("Sig[7].Value"), out var offset) ||
            !long.TryParse(fields.GetValueOrDefault("EventTime"), NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp) ||
            timestamp < 0 || timestamp > DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc()) return null;
        var eventTime = DateTime.FromFileTimeUtc(timestamp);
        return new WerEvent(eventTime, reportId, Id(fields.GetValueOrDefault("IntegratorReportIdentifier")),
            Pid(fields.GetValueOrDefault("FaultingProcessId")) ?? Pid(fields.GetValueOrDefault("AppProcessId")) ?? Pid(fields.GetValueOrDefault("ProcessId")),
            Path.GetFileName(module), code, offset);
    }

    private static List<Match> MatchWer(WerEvent wer, CrashEvent[] crashes)
    {
        var matches = new List<Match>();
        foreach (var crash in crashes)
        {
            if (wer.Utc < crash.WindowStart || wer.Utc > crash.WindowEnd || wer.Code != crash.Code || wer.Offset != crash.Offset ||
                !string.Equals(wer.Module, crash.Module, StringComparison.OrdinalIgnoreCase)) continue;
            bool exactId = crash.ReportId.HasValue && (crash.ReportId == wer.ReportId || crash.ReportId == wer.IntegratorId);
            if (crash.ReportId.HasValue && !exactId) continue;
            if (crash.ProcessId.HasValue && wer.ProcessId.HasValue && crash.ProcessId != wer.ProcessId) continue;
            if (!exactId && (wer.Utc - crash.Utc).Duration() > TimeSpan.FromSeconds(2)) continue;
            string basis = exactId ? "report_id_and_signature" : crash.ProcessId.HasValue && crash.ProcessId == wer.ProcessId
                ? "pid_time_and_signature" : "time_and_signature";
            matches.Add(new Match(crash.Seat, crash.WindowStart, crash.RecordId, basis));
        }
        return matches;
    }

    private static Evidence Inventory(DirectoryInfo folder, WerEvent wer, List<Match> matches)
    {
        var files = new List<Attachment>();
        try
        {
            foreach (var file in folder.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                string ext = file.Extension.ToLowerInvariant();
                if (ext is not (".dmp" or ".mdmp" or ".hdmp" or ".cab") || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (files.Count == AttachmentLimit) return new Evidence(wer.Utc, wer.ReportId, wer.ProcessId, matches, "truncated", files);
                string? name = Regex.IsMatch(file.Name, @"\A(?:WER[.-][0-9a-f.\-]+(?:\.tmp)?|dwm(?:\.exe)?(?:\.\d+)?|mini(?:dump)?|memory)\.(?:dmp|mdmp|hdmp|cab)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? file.Name : null;
                files.Add(new Attachment(name, ext, ext == ".cab" ? "cabinet_contents_unknown" : "dump", file.Length, file.LastWriteTimeUtc));
            }
            return new Evidence(wer.Utc, wer.ReportId, wer.ProcessId, matches, "readable", files);
        }
        catch (Exception ex) when (FileIssue(ex))
        {
            return new Evidence(wer.Utc, wer.ReportId, wer.ProcessId, matches, FileStatus(ex), null);
        }
    }
}
