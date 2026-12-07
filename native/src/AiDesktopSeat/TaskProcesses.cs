using System.Diagnostics;
using System.Globalization;

namespace AiDesktopSeat;

internal sealed class TaskProcesses
{
    private readonly Dictionary<string, Run> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CleanupResult> _completed = new(StringComparer.Ordinal);
    private readonly int _sessionId = Process.GetCurrentProcess().SessionId;

    private sealed record CleanupResult(bool Cleaned, int[] Terminated, int[] AlreadyExited);
    private sealed class Run
    {
        public bool Closing;
        public List<OwnedProcess> Processes { get; } = new();
    }
    private sealed class OwnedProcess(Process instance)
    {
        public Process Instance { get; } = instance;
        public bool CloseRequested;
    }

    private static void ValidateTaskId(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || taskId.Length > 128)
            throw new ArgumentException("Invalid taskId.");
    }

    // UseShellExecute=false creates the executable directly. Keep its actual kernel handle.
    // Shell activation of document associations could reuse an unrelated application.
    internal object Launch(string taskId, string target, string? args, string? directory)
    {
        ValidateTaskId(taskId);
        var info = new ProcessStartInfo(target, args ?? "") { UseShellExecute = false };
        if (!string.IsNullOrWhiteSpace(directory)) info.WorkingDirectory = directory;
        lock (_tasks)
        {
            if (_completed.ContainsKey(taskId)) throw new InvalidOperationException("Task already cleaned.");
            if (!_tasks.TryGetValue(taskId, out var run)) _tasks.Add(taskId, run = new());
            if (run.Closing) throw new InvalidOperationException("Task cleanup has started.");
            var process = Process.Start(info) ?? throw new InvalidOperationException("Application did not start.");
            run.Processes.Add(new OwnedProcess(process));
            _ = process.Handle;
            if (!process.HasExited && process.SessionId != _sessionId)
                throw new InvalidOperationException("Started process belongs to another session.");
            return new { started = true, pid = process.Id, target, sessionId = _sessionId,
                startUtcTicks = process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) };
        }
    }

    internal object Cleanup(string taskId)
    {
        ValidateTaskId(taskId);
        lock (_tasks)
        {
            if (_completed.TryGetValue(taskId, out var previous)) return previous;
            var terminated = new List<int>();
            var exited = new List<int>();
            if (_tasks.TryGetValue(taskId, out var run))
            {
                run.Closing = true;
                foreach (var owned in run.Processes)
                {
                    var process = owned.Instance;
                    if (process.HasExited || owned.CloseRequested) continue;
                    if (process.SessionId != _sessionId || process.Id == Environment.ProcessId)
                        throw new InvalidOperationException("Task process session mismatch.");
                    try
                    {
                        process.Refresh();
                        owned.CloseRequested = process.CloseMainWindow();
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                var waiting = new List<int>();
                var timer = Stopwatch.StartNew();
                foreach (var owned in run.Processes)
                {
                    var process = owned.Instance;
                    int remaining = Math.Max(0, 2500 - (int)timer.ElapsedMilliseconds);
                    if (!process.HasExited && (!owned.CloseRequested || !process.WaitForExit(remaining)))
                    {
                        waiting.Add(process.Id);
                        continue;
                    }
                    if (owned.CloseRequested) terminated.Add(process.Id); else exited.Add(process.Id);
                }
                if (waiting.Count != 0)
                    throw new InvalidOperationException($"Task apps still running ({string.Join(", ", waiting)}). Save or close them in the workstation and retry cleanup.");
                foreach (var owned in run.Processes) owned.Instance.Dispose();
                _tasks.Remove(taskId);
            }
            var result = new CleanupResult(true, terminated.ToArray(), exited.ToArray());
            if (_completed.Count >= 512) _completed.Remove(_completed.Keys.First());
            _completed.Add(taskId, result);
            return result;
        }
    }
}
