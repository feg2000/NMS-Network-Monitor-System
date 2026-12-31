using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>Describes traps in words.</summary>
public static class TrapText
{
    private const string IfIndex = "1.3.6.1.2.1.2.2.1.1", UpTime = "1.3.6.1.2.1.1.3.0", TrapOid = "1.3.6.1.6.3.1.1.4.1.0";

    private static readonly Dictionary<string, string> Standard = new()
    {
        ["1.3.6.1.6.3.1.1.5.1"] = "Restarted (cold start)", ["1.3.6.1.6.3.1.1.5.2"] = "Restarted (warm start)",
        ["1.3.6.1.6.3.1.1.5.3"] = "Link down", ["1.3.6.1.6.3.1.1.5.4"] = "Link up",
        ["1.3.6.1.6.3.1.1.5.5"] = "Someone used a wrong SNMP login",
    };

    public static string Describe(NmsConfig config, string oid, IReadOnlyDictionary<string, string> variables)
    {
        var name = Standard.GetValueOrDefault(oid) ?? config.TrapRules.FirstOrDefault(r => r.Oid == oid)?.Name;
        var text = string.IsNullOrEmpty(name) ? $"Trap {oid}" : name;
        if (Interface(variables) is { Length: > 0 } index) text += $", interface {index}";
        return Words(variables) is { } words ? $"{text}: {words}" : text;
    }

    public static string Interface(IReadOnlyDictionary<string, string> variables) =>
        variables.FirstOrDefault(v => DeviceRules.IsUnder(v.Key, IfIndex)).Value ?? "";

    /// <summary>The first variable that contains readable words, which is often the device's own explanation.</summary>
    public static string? Words(IReadOnlyDictionary<string, string> variables)
    {
        var words = variables.Where(v => v.Key is not (UpTime or TrapOid)).Select(v => v.Value.Trim())
            .FirstOrDefault(v => v.Length > 3 && v.Any(char.IsLetter) && v.All(ch => !char.IsControl(ch)));
        return words?.Length > 200 ? words[..200] : words;
    }

    /// <summary>The same for repetitions of one trap. The uptime is left out, because it always differs.</summary>
    public static string Fingerprint(string oid, IReadOnlyDictionary<string, string> variables) =>
        oid + "|" + string.Join('|', variables.Where(v => v.Key != UpTime).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"));
}
