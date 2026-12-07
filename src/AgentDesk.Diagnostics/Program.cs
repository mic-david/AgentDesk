using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentDesk.Diagnostics;

internal static partial class Program
{
    private const string CoreProvider = "Microsoft-Windows-RemoteDesktopServices-RdpCoreTS";
    private const string SessionProvider = "Microsoft-Windows-TerminalServices-LocalSessionManager";
    private const string MemoryProvider = "Microsoft-Windows-Resource-Exhaustion-Detector";
    private const string HeapSource = "Win32k";
    private const string GraphicsKernel = "Microsoft-Windows-DxgKrnl";
    private const string GraphicsChannel = GraphicsKernel + "-Admin";
    private const string CoreAdmin = CoreProvider + "/Admin";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> HeapErrorFields = new(StringComparer.OrdinalIgnoreCase)
        { "Error", "ErrorCode", "Status", "StatusCode", "HResult" };
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Reason", "ReasonCode", "DisconnectReason",
        "ExtendedDisconnectReason", "Error", "ErrorCode", "Status", "StatusCode", "HResult",
        "ResultCode", "ExceptionCode", "FaultingOffset", "FaultOffset", "ModuleOffset",
        "SystemCommitLimit", "SystemCommitCharge", "PhysicalMemorySize", "PhysicalMemoryUsage",
        "PagedPoolUsage", "NonPagedPoolUsage", "Processes", "ProcessCommitCharge"
    };
    private const int MaxFailuresPerSeat = 12;
    private const int HistoryHours = 24;
    private sealed record Graphics(int? Width, int? Height, bool? FrameBufferRedirectionRequested, bool? FrameBufferRedirectionReadBack);
    private sealed record Entry(DateTimeOffset Utc, string Name, int? Code, int? Extended, Graphics? Graphics);
    private sealed record Incident(DateTimeOffset StartUtc, DateTimeOffset DisconnectUtc, Entry[] Timeline);
    private sealed record JournalIncident(string Seat, string Journal, Incident Incident);
    private sealed record Selection(JournalIncident[] Failures, DateTimeOffset StartUtc, DateTimeOffset EndUtc, int EligibleFailures);
    private sealed record Source(string Channel, string Filter);
    private sealed record EventSummary(DateTime? Utc, int Id, long? RecordId, string? Provider,
        Dictionary<string, string> Fields,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        byte? TemplateVersion = null);
    private sealed record Result(string Channel, string Status, string? Hresult, List<EventSummary> Events);
    private sealed record Counts(int? ResourceExhaustion2004, int? DesktopHeap243);
    private sealed record GraphicsTiming(string Channel, DateTime Utc, int Id, long? RecordId, DateTime? FirstRecordedDwmFaultUtc,
        double? MillisecondsFromFirstRecordedDwmFault, double MillisecondsBeforeDisconnect);
    private sealed record Attempt(string Seat, string Journal, Incident Incident, Result[] Sources, Counts SystemEventCounts,
        GraphicsTiming[] GraphicsEventTiming);

    private static int Main(string[] args)
    {
        if (args.Length != 0) return 64;
        try
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            if (directory.Name != "diagnostics" || directory.Parent?.Name != "release") return 65;
            var root = directory.Parent.Parent ?? throw new InvalidDataException();
            var runtime = Path.Combine(root.FullName, "runtime");
            var outputFolder = Path.Combine(runtime, "diagnostics");
            foreach (string path in new[] { root.FullName, directory.Parent.FullName, directory.FullName,
                Path.Combine(root.FullName, "backend"), runtime })
                RejectLink(path);
            var selection = SelectFailures(ReadJournals(root.FullName));
            Directory.CreateDirectory(outputFolder);
            RejectLink(outputFolder);
            using var process = Process.GetCurrentProcess();
            var birth = process.StartTime.ToUniversalTime();
            Source[] sources =
            [
                new("Application", "((Provider[@Name='Application Error'] and EventID=1000) or "
                    + "(Provider[@Name='Windows Error Reporting'] and EventID=1001) or Provider[@Name='Desktop Window Manager'])"),
                new("System", $"((Provider[@Name='{MemoryProvider}'] and EventID=2004) or "
                    + $"((Provider[@Name='{HeapSource}'] or Provider[@EventSourceName='{HeapSource}']) and EventID=243))"),
                new(GraphicsChannel, $"(Provider[@Name='{GraphicsKernel}'] and (EventID=456 or EventID=457 or EventID=549))"),
                new(CoreAdmin, $"(Provider[@Name='{CoreProvider}'] and EventID=1)"),
                new(CoreProvider + "/Operational", $"(Provider[@Name='{CoreProvider}'] and (Level=1 or Level=2 or Level=3 or EventID=102 or EventID=131 or EventID=226))"),
                new(SessionProvider + "/Operational", $"(Provider[@Name='{SessionProvider}'] and (EventID=21 or EventID=22 or EventID=23 or EventID=24 or EventID=25 or EventID=39 or EventID=40))")
            ];
            var attempts = selection.Failures.Select(failure =>
            {
                var incident = failure.Incident;
                var records = sources.Select(source => Collect(incident.StartUtc, incident.DisconnectUtc, source)).ToArray();
                var app = records.Single(source => source.Channel == "Application");
                var firstDwm = app.Events.Where(e => e.Provider == "Application Error" && e.Id == 1000).Min(e => e.Utc);
                var timing = records.Where(s => s.Channel is GraphicsChannel or CoreAdmin)
                    .SelectMany(s => s.Events.Where(e => e.Utc.HasValue).Select(e =>
                        GraphicsTimeline(s.Channel, e.Utc!.Value, e.Id, e.RecordId, firstDwm, incident.DisconnectUtc.UtcDateTime)))
                    .OrderBy(row => row.Utc).ToArray();
                return new Attempt(failure.Seat, failure.Journal, incident, records,
                    SystemEventCounts(records.Single(source => source.Channel == "System")), timing);
            }).ToArray();
            var latest = attempts[0];
            var history = Collect(selection.StartUtc, selection.EndUtc, sources.Single(s => s.Channel == "System"), recentFirst: true);
            var report = new
            {
                schemaVersion = 3, latest.Seat, collectedUtc = DateTime.UtcNow, processId = process.Id,
                startedAtUtc = birth, startUtcTicks = birth.Ticks, sessionId = process.SessionId,
                latest.Journal, latest.Incident, latest.Sources, latest.SystemEventCounts, latest.GraphicsEventTiming,
                additionalFailures = attempts.Skip(1), selectedFailures = attempts.Length, selection.EligibleFailures,
                maxFailuresPerSeat = MaxFailuresPerSeat,
                systemHistory = new { selection.StartUtc, selection.EndUtc, history.Status, history.Hresult,
                    counts = SystemEventCounts(history),
                    events = history.Events.OrderBy(e => e.Utc).Select(e => new
                    {
                        e.Utc, e.Id, e.RecordId, e.Provider, e.Fields,
                        overlappingFailureWindows = Overlaps(e.Utc, selection.Failures)
                            .Select(f => new { f.Seat, f.Incident.StartUtc, f.Incident.DisconnectUtc })
                    }) },
                existingWerAttachments = CollectWer(attempts)
            };
            string name = $"{latest.Seat}-{birth.Ticks}-{process.Id}.json";
            using var output = new FileStream(Path.Combine(outputFolder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(output, report, Json);
            return 0;
        }
        catch (Exception) { return 1; }
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
    }

    private static Dictionary<string, IEnumerable<string>> ReadJournals(string root)
    {
        var journals = new Dictionary<string, IEnumerable<string>>();
        foreach (string version in new[] { "release-v05", "release-v04", "release" })
        foreach (string seat in new[] { "seat-04", "seat-05" })
        {
            string relative = $"backend/{version}/rdp-events-{seat}.jsonl";
            string path = Path.Combine(root, relative);
            try
            {
                RejectLink(Path.GetDirectoryName(path)!);
                RejectLink(path);
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            journals.Add(relative, ReadJournalLines(path));
        }
        return journals;
    }

    private static IEnumerable<string> ReadJournalLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static Selection SelectFailures(Dictionary<string, IEnumerable<string>> journals)
    {
        var failures = journals.SelectMany(pair =>
            ReadIncidents(pair.Value).Select(incident => new JournalIncident(
                Path.GetFileNameWithoutExtension(pair.Key)["rdp-events-".Length..], pair.Key, incident)))
            .OrderByDescending(failure => failure.Incident.DisconnectUtc)
            .DistinctBy(failure => (failure.Seat, failure.Incident.StartUtc, failure.Incident.DisconnectUtc)).ToArray();
        if (failures.Length == 0) throw new InvalidDataException("No recorded seat-04 or seat-05 failure.");
        var end = failures[0].Incident.DisconnectUtc;
        var start = end.AddHours(-HistoryHours);
        var eligible = failures.Where(f => f.Incident.DisconnectUtc >= start).ToArray();
        var selected = eligible.GroupBy(f => f.Seat).SelectMany(seat => seat.Take(MaxFailuresPerSeat))
            .OrderByDescending(f => f.Incident.DisconnectUtc).ToArray();
        return new Selection(selected, start, end, eligible.Length);
    }

    private static IEnumerable<JournalIncident> Overlaps(DateTime? utc, JournalIncident[] failures)
        => failures.Where(f => utc >= f.Incident.StartUtc.UtcDateTime && utc <= f.Incident.DisconnectUtc.UtcDateTime);

    private static IEnumerable<Incident> ReadIncidents(IEnumerable<string> lines)
    {
        var current = new List<Entry>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var item = doc.RootElement;
            string? name = item.GetProperty("name").GetString();
            if (name is not ("configured" or "connected" or "disconnected" or "login-complete" or "fatal-error")) continue;
            if (name == "configured") current.Clear();
            if (name != "configured" && current.Count == 0) continue;
            DateTimeOffset time = item.GetProperty("utc").GetDateTimeOffset().ToUniversalTime();
            int? Number(string key) => item.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int i) ? i : null;
            bool? Flag(string key) => item.TryGetProperty(key, out var bit) && bit.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? bit.GetBoolean() : null;
            Graphics? graphics = null;
            if (name == "configured" && item.TryGetProperty("requestedWidth", out _))
                graphics = new Graphics(Number("requestedWidth"), Number("requestedHeight"),
                    Flag("frameBufferRedirectionRequested"), Flag("frameBufferRedirectionReadBack"));
            current.Add(new Entry(time, name, Number("code"), Number("extended"), graphics));
            if (name is "disconnected" or "fatal-error")
            {
                // Cap collection even if a long-lived connection ends between retries.
                var start = current[0].Utc < time.AddMinutes(-3) ? time.AddMinutes(-3) : current[0].Utc;
                // Local/user/server disconnects after a successful login are routine unless an error was supplied.
                var terminal = current[^1];
                bool failed = name == "fatal-error" || !current.Any(e => e.Name == "login-complete")
                    || terminal.Code > 3 || terminal.Extended is not (null or 0 or 1 or 2 or 11 or 12);
                if (failed && time >= start) yield return new Incident(start, time, current.ToArray());
                current.Clear();
            }
        }
    }

    private static Counts SystemEventCounts(Result source)
    {
        int? Count(int id) => source.Status is "readable" or "no_matching_events"
            ? source.Events.Count(item => item.Id == id) : null;
        return new Counts(Count(2004), Count(243));
    }

    private static Result Collect(DateTimeOffset start, DateTimeOffset end, Source source, bool recentFirst = false)
    {
        var events = new List<EventSummary>();
        string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        string query = $"*[System[{source.Filter} and TimeCreated[@SystemTime >= '{Stamp(start)}' and @SystemTime <= '{Stamp(end)}']]]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(source.Channel, PathType.LogName, query) { ReverseDirection = recentFirst });
            for (int read = 0; read <= 512; read++)
            {
                using var item = reader.ReadEvent();
                if (item is null) return new Result(source.Channel, events.Count == 0 ? "no_matching_events" : "readable", null, events);
                if (read == 512) return new Result(source.Channel, "truncated", null, events);
                var data = XDocument.Parse(item.ToXml());
                var fields = source.Channel == CoreAdmin ? CoreGraphicsFields(data.Root!) : Fields(data, item.ProviderName);
                if (fields != null)
                    events.Add(new EventSummary(item.TimeCreated?.ToUniversalTime(), item.Id, item.RecordId, item.ProviderName, fields,
                        source.Channel is GraphicsChannel or CoreAdmin ? item.Version : null));
            }
            throw new InvalidOperationException();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or EventLogException or Win32Exception or System.Security.SecurityException)
        {
            string status = ex switch
            {
                UnauthorizedAccessException or System.Security.SecurityException => "access_denied",
                Win32Exception { NativeErrorCode: 5 } => "access_denied",
                EventLogNotFoundException => "channel_unavailable",
                _ => "query_failed"
            };
            return new Result(source.Channel, status, $"0x{ex.HResult:X8}", events);
        }
    }

    private static Dictionary<string, string>? Fields(XDocument xml, string? provider)
    {
        if (provider == GraphicsKernel) return GraphicsKernelFields(xml);
        bool appError = provider is "Application Error" or "Windows Error Reporting";
        bool isDwm = provider == "Desktop Window Manager";
        bool wer = provider == "Windows Error Reporting";
        bool heap = string.Equals(provider, HeapSource, StringComparison.OrdinalIgnoreCase) ||
            xml.Root!.Elements().Where(e => e.Name.LocalName == "System").Elements()
                .Any(e => e.Name.LocalName == "Provider" && (string?)e.Attribute("EventSourceName") == HeapSource);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in xml.Root!.Elements().Where(e => e.Name.LocalName is "EventData" or "UserData"))
        foreach (var node in group.Descendants().Where(e => !e.HasElements))
        {
            var key = node.Name.LocalName == "Data" ? (string?)node.Attribute("Name") : node.Name.LocalName;
            if (key == null) continue;
            var value = node.Value.Trim();
            bool session = key.Equals("SessionID", StringComparison.OrdinalIgnoreCase)
                || key.Equals("WtsSessionId", StringComparison.OrdinalIgnoreCase)
                || ((provider == SessionProvider || heap) && key.Equals("Session", StringComparison.OrdinalIgnoreCase));
            bool faultProcess = provider == "Application Error"
                && (key.Equals("ProcessId", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("FaultingProcessId", StringComparison.OrdinalIgnoreCase));
            bool heapProcess = heap && (key.Equals("ProcessId", StringComparison.OrdinalIgnoreCase)
                || key.Equals("PID", StringComparison.OrdinalIgnoreCase));
            if (session || faultProcess || heapProcess)
            {
                bool hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                if (uint.TryParse(hex ? value.AsSpan(2) : value.AsSpan(),
                    hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    fields.TryAdd(session ? "wtsSessionId" : heapProcess ? "processId" : "faultingProcessId",
                        number.ToString(CultureInfo.InvariantCulture));
                continue;
            }
            if (heap && !HeapErrorFields.Contains(key)) continue;
            if (appError && (key.Equals("ReportId", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ReportIdentifier", StringComparison.OrdinalIgnoreCase)
                || key.Equals("IntegratorReportId", StringComparison.OrdinalIgnoreCase)))
            {
                if (Guid.TryParse(value, out var reportId) && reportId != Guid.Empty) fields["reportId"] = reportId.ToString("D");
                continue;
            }
            if (appError && (key is "AppName" or "ApplicationName" || wer && key == "P1"))
            {
                if (string.Equals(value, "dwm.exe", StringComparison.OrdinalIgnoreCase))
                {
                    isDwm = true;
                    fields["AppName"] = "dwm.exe";
                }
                continue;
            }
            if (appError && (key is "ModuleName" or "FaultingModuleName" || wer && key == "P4"))
            {
                if (Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]{1,64}\.(?:dll|exe)\z", RegexOptions.IgnoreCase)) fields["ModuleName"] = value;
                continue;
            }
            if (wer && key == "P7") key = "ExceptionCode";
            if (wer && key == "P8") key = "FaultingOffset";
            if (!Names.Contains(key)) continue;
            if (key.Equals("ProcessCommitCharge", StringComparison.OrdinalIgnoreCase)
                && !node.Ancestors().Any(e => e.Name.LocalName == "SystemInfo")) continue;
            if (Regex.IsMatch(value, @"\A-?(?:0[xX][0-9a-fA-F]{1,16}|[0-9]{1,20}|[0-9a-fA-F]{8,16})\z"))
                fields.TryAdd(key, value);
        }
        return appError && !isDwm ? null : fields;
    }
}
