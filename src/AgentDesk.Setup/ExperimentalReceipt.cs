using System.Globalization;
using System.Text.Json;

namespace AgentDesk.Compatibility;

internal sealed record ExperimentalReceipt(string Status, bool SingleSeatVerified, bool TwoSeatVerified,
    int[] VerifiedSessions, DateTimeOffset VerifiedAt, string? FailureReason)
{
    internal const int SchemaVersion = 2;

    internal static string FixedFailureReason(string? reason) => reason switch
    {
        "工位身份或控制器实例未通过核验。" or
        "多个工位共享 Windows 会话或代理进程。" or
        "工位画面或键鼠能力未通过核验。" or
        "自测期间安装状态发生变化，请重新检查。" or
        "自测过程中工位容量、会话或控制器已变化，请重新验证。" or
        "自测后工位会话或控制器已变化，请重新验证。" or
        "工位启动或身份核验失败。请查看监控室中的本机启动报告。" => reason,
        _ => "独立子会话、就绪桌面、实时画面或键鼠能力未通过本机核验。"
    };

    internal static ExperimentalReceipt? Read(string path, string? termsrvHash, string? termWrapHash,
        string? zydisHash, DateTimeOffset? preparedAt, DateTimeOffset? installBoot, DateTimeOffset observedAt,
        DateTimeOffset? revalidatedAt = null)
    {
        try
        {
            if (preparedAt is null || installBoot is null || preparedAt < installBoot ||
                revalidatedAt < preparedAt || revalidatedAt > observedAt) return null;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 32768) return null;
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().All(p => keys.Add(p.Name))) return null;

            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? Num(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : null;
            bool? Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            DateTimeOffset? Time(string name) => DateTimeOffset.TryParse(Str(name), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var stamp) ? stamp : null;
            bool SameHash(string name, string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit) &&
                string.Equals(Str(name), hash, StringComparison.OrdinalIgnoreCase);

            if (Num("schemaVersion") != SchemaVersion || Str("installMode") != "experimental" ||
                !SameHash("termsrvHash", termsrvHash) || !SameHash("termWrapHash", termWrapHash) || !SameHash("zydisHash", zydisHash) ||
                Time("installPreparedAt")?.ToUnixTimeMilliseconds() != preparedAt.Value.ToUnixTimeMilliseconds() ||
                Time("installBoot")?.ToUnixTimeMilliseconds() != installBoot.Value.ToUnixTimeMilliseconds()) return null;
            if (root.TryGetProperty("installRevalidatedAt", out var revalidation) && revalidation.ValueKind != JsonValueKind.Null &&
                Time("installRevalidatedAt") is null) return null;
            if (Time("installRevalidatedAt")?.ToUnixTimeMilliseconds() != revalidatedAt?.ToUnixTimeMilliseconds()) return null;

            if (Time("verifiedAtUtc") is not { } verifiedAt || verifiedAt < (revalidatedAt ?? preparedAt.Value) || verifiedAt > observedAt)
                return null;
            string? status = Str("status");
            if (status == "failed")
                return new(status, false, false, [], verifiedAt, FixedFailureReason(Str("failureReason")));
            if (status is not ("passed" or "single_seat_verified") || Flag("singleSeatVerified") != true ||
                !root.TryGetProperty("verifiedSessions", out var array) || array.ValueKind != JsonValueKind.Array)
                return null;
            int count = array.GetArrayLength();
            if (count is < 1 or > 16 || Num("verifiedSeatCount") != count || Flag("twoSeatVerified") != (count >= 2))
                return null;
            var sessions = new int[count];
            for (int i = 0; i < sessions.Length; i++)
            {
                var child = array[i];
                if (child.ValueKind != JsonValueKind.Number || !child.TryGetInt32(out sessions[i]) || sessions[i] <= 0)
                    return null;
            }
            if (sessions.Distinct().Count() != count) return null;
            return new(status, true, count >= 2, sessions, verifiedAt, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
        { return null; }
    }
}
