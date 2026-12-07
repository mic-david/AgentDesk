using System.Globalization;
using System.Xml.Linq;

namespace AgentDesk.Diagnostics;

internal static partial class Program
{
    private static GraphicsTiming GraphicsTimeline(string channel, DateTime utc, int id, long? recordId, DateTime? firstDwm, DateTime disconnect)
    {
        double? relative = firstDwm.HasValue ? Math.Round((utc - firstDwm.Value).TotalMilliseconds, 3) : null;
        return new GraphicsTiming(channel, utc, id, recordId, firstDwm, relative, Math.Round((disconnect - utc).TotalMilliseconds, 3));
    }

    private static Dictionary<string, string>? CoreGraphicsFields(XElement root)
    {
        var ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        if (system?.Element(ns + "Channel")?.Value != CoreAdmin || system.Element(ns + "EventID")?.Value != "1") return null;
        var fields = new Dictionary<string, string>();
        if (system.Element(ns + "Version")?.Value != "0") return fields;
        var code = root.Element(ns + "EventData")?.Elements(ns + "Data")
            .FirstOrDefault(data => (string?)data.Attribute("Name") == "HresultCode" && !data.HasElements);
        if (code != null && GraphicsUInt32(code.Value.Trim(), true, out uint number)) fields["HresultCode"] = $"0x{number:X8}";
        return fields;
    }

    private static Dictionary<string, string>? GraphicsKernelFields(XDocument xml)
    {
        var root = xml.Root!;
        var ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        if (system?.Element(ns + "Channel")?.Value != GraphicsChannel ||
            !int.TryParse(system.Element(ns + "EventID")?.Value, out int id) || id is not (456 or 457 or 549)) return null;
        var fields = new Dictionary<string, string>();
        // Templates in dxgkrnl.sys 10.0.26100.9974: 456/457 v0, 549 v1.
        if (system?.Element(ns + "Version")?.Value != (id == 549 ? "1" : "0")) return fields;
        var payload = root.Element(ns + "EventData");
        if (payload == null) return fields;
        foreach (var node in payload.Elements(ns + "Data"))
        {
            string? name = (string?)node.Attribute("Name");
            if (name != "Status" && !(id == 549 && name is "GraphicsVendorId" or "FailureReason")) continue;
            if (node.HasElements || !GraphicsUInt32(node.Value.Trim(), name == "Status", out uint number)) continue;
            fields.TryAdd(name!, name == "FailureReason" ? number.ToString(CultureInfo.InvariantCulture) : $"0x{number:X8}");
        }
        return fields;
    }

    private static bool GraphicsUInt32(string value, bool status, out uint number)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
        if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return true;
        if (status && value.Length == 8 && value.Any(c => c is >= 'A' and <= 'F' or >= 'a' and <= 'f'))
            return uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
        if (status && value.StartsWith('-') && int.TryParse(value, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out int signed))
        {
            number = unchecked((uint)signed);
            return true;
        }
        return false;
    }
}
