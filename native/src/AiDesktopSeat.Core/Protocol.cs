using System.Buffers.Binary;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiDesktopSeat.Core;

public static class SeatConstants
{
    public static bool IsLoginManagementPath(string path) =>
        path is "/status" or "/seat/login" or "/seat/viewonly" or "/seat/hide" or "/seat/readiness" or "/seat/operator" or "/seat/operator-hide";

    public const int DefaultHttpPort = 17890;
    public const string DefaultHostUrl = "http://127.0.0.1:17890";
    public static string SeatId { get; private set; } = "seat-01";
    public static string BootstrapRunValueName => "MultiSessionSeat_" + SeatId;
    public static void ConfigureSeat(string seatId) {
        if (!System.Text.RegularExpressions.Regex.IsMatch(seatId,"^[a-zA-Z0-9-]{1,32}$")) throw new ArgumentException("Invalid seat ID");
        SeatId=seatId;
    }

    public static string GetPipeName()
    {
        using var id = WindowsIdentity.GetCurrent();
        string sid = id.User?.Value ?? Environment.UserName;
        string safe = new string(sid.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return $"MultiSessionSeat_{SeatId}_{safe}";
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };
}

public sealed class PipeRequest
{
    public string Action { get; set; } = "";
    public JsonElement? Params { get; set; }
    public DateTimeOffset? ExpectedAgentStartedAt { get; set; }
}

public sealed class PipeResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public object? Data { get; set; }

    public static PipeResponse Success(object? data = null) => new() { Ok = true, Data = data };
    public static PipeResponse Fail(string error) => new() { Ok = false, Error = error };
}

public sealed class AgentHelloInfo
{
    public int PoolProtocolVersion { get; set; }
    public int ProcessId { get; set; }
    public int SessionId { get; set; }
    public uint ActiveConsoleSessionId { get; set; }
    public bool IsRemoteSession { get; set; }
    public string UserName { get; set; } = "";
    public string UserSid { get; set; } = "";
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public int VirtualLeft { get; set; }
    public int VirtualTop { get; set; }
    public int DpiX { get; set; }
    public int DpiY { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
}

public sealed class GpuAdapterInfo
{
    public int Index { get; set; }
    public string Description { get; set; } = "";
    public uint VendorId { get; set; }
    public uint DeviceId { get; set; }
    public ulong DedicatedVideoMemoryMB { get; set; }
    public ulong SharedSystemMemoryMB { get; set; }
    public bool IsSoftware { get; set; }
    public string Luid { get; set; } = "";
    public int OutputCount { get; set; }
}

public sealed class GpuReport
{
    public List<GpuAdapterInfo> Adapters { get; set; } = new();
    public string? DefaultD3D11Adapter { get; set; }
    public bool DefaultD3D11IsHardware { get; set; }
    public string? DefaultD3D11FeatureLevel { get; set; }
    public string? DefaultD3D11Error { get; set; }
    public bool DxgiDuplicationSupported { get; set; }
    public string? DxgiDuplicationOutputAdapter { get; set; }
    public string? DxgiDuplicationError { get; set; }
}

public sealed class ScreenshotResult
{
    public string Engine { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Dpi { get; set; }
    public long CaptureMs { get; set; }
    public long EncodeMs { get; set; }
    public bool IsAllBlack { get; set; }
    public string MimeType { get; set; } = "image/png";
    public string ImageBase64 { get; set; } = "";
    public string? FallbackNote { get; set; }
}

public sealed class WindowInfo
{
    public long Hwnd { get; set; }
    public string Title { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public int ProcessId { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsForeground { get; set; }
    public bool IsMinimized { get; set; }
}

public static class FramedStream
{
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    public static async Task WriteJsonAsync<T>(Stream stream, T payload, CancellationToken ct = default)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, SeatConstants.JsonOptions);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<string?> ReadStringAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct)) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len <= 0 || len > MaxMessageBytes)
            throw new InvalidDataException($"Invalid frame length: {len}");
        byte[] body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct)) return null;
        return Encoding.UTF8.GetString(body);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
