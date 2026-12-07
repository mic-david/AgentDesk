using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace AgentDesk.Mcp;

internal sealed record ImageFrame(int Width, int Height, string MimeType, string Base64)
{
    private static ToolError Invalid() => new("The broker returned a malformed screenshot or inconsistent pixel dimensions. Observe again.");

    internal static ImageFrame Parse(JsonObject data)
    {
        if (data["width"] is not JsonValue w || !w.TryGetValue<int>(out int width) ||
            data["height"] is not JsonValue h || !h.TryGetValue<int>(out int height) ||
            width is <= 0 or > 32768 || height is <= 0 or > 32768 || (long)width * height > 100_000_000 ||
            data["mimeType"] is not JsonValue m || !m.TryGetValue<string>(out string? mime) ||
            data["imageBase64"] is not JsonValue b || !b.TryGetValue<string>(out string? encoded) ||
            encoded.Length is < 16 or > 28_000_000) throw Invalid();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw Invalid(); }
        var dimensions = mime switch { "image/png" => PngSize(bytes), "image/jpeg" => JpegSize(bytes), _ => throw Invalid() };
        if (dimensions != (width, height)) throw Invalid();
        return new(width, height, mime, encoded);
    }

    private static (int, int) PngSize(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 45 || !bytes[..8].SequenceEqual(signature) ||
            BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) != 13 || !bytes[12..16].SequenceEqual("IHDR"u8))
            throw Invalid();
        var size = (BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..]));
        int offset = 8;
        bool hasData = false;
        while (offset <= bytes.Length - 12)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
            if (count < 0 || count > bytes.Length - offset - 12) throw Invalid();
            var name = bytes.Slice(offset + 4, 4);
            if (name.SequenceEqual("IDAT"u8) && count > 0) hasData = true;
            offset += count + 12;
            if (name.SequenceEqual("IEND"u8))
                return count == 0 && hasData && offset == bytes.Length ? size : throw Invalid();
        }
        throw Invalid();
    }

    private static (int, int) JpegSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9)
            throw Invalid();
        int offset = 2;
        (int, int)? dimensions = null;
        while (offset < bytes.Length - 3)
        {
            if (bytes[offset++] != 0xff) throw Invalid();
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset >= bytes.Length - 2) throw Invalid();
            byte marker = bytes[offset++];
            int count = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (count < 2 || count > bytes.Length - offset) throw Invalid();
            if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xc8 or 0xcc))
            {
                if (count < 8) throw Invalid();
                dimensions = (BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]));
            }
            if (marker == 0xda && dimensions.HasValue && offset + count < bytes.Length - 2) return dimensions.Value;
            offset += count;
        }
        throw Invalid();
    }
}
