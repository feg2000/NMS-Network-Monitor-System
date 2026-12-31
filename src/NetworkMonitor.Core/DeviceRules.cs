using System.Globalization;
using System.Text.RegularExpressions;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

public static class DeviceRules
{
    /// <summary>Finds the device type for an SNMP identity. The longest sysObjectID prefix wins.</summary>
    public static DeviceTypeDef? Identify(IEnumerable<DeviceTypeDef> types, DeviceIdentity identity)
    {
        DeviceTypeDef? best = null;
        var bestScore = -1;
        foreach (var type in types)
        foreach (var rule in type.Identify)
        {
            if (rule.SysObjectId is not null && !IsUnder(identity.SysObjectId, rule.SysObjectId)) continue;
            if (rule.SysDescr is not null && !DescriptionMatches(identity.SysDescr, rule.SysDescr)) continue;

            // Description text only breaks ties between equally specific OIDs.
            var score = (rule.SysObjectId?.Split('.').Length ?? 0) * 2 + (rule.SysDescr is null ? 0 : 1);
            if (score > bestScore) (best, bestScore) = (type, score);
        }
        return best;
    }

    public static bool IsUnder(string? oid, string prefix) =>
        oid is not null && (oid == prefix || oid.StartsWith(prefix + ".", StringComparison.Ordinal));

    private static bool DescriptionMatches(string? description, string pattern)
    {
        try
        {
            return description is not null && Regex.IsMatch(description, pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static bool Matches(MatchDef match, string id, string? type, string? site, IReadOnlyCollection<string> tags) =>
        (match.Types.Count == 0 || type is not null && match.Types.Contains(type))
        && (match.Sites.Count == 0 || site is not null && match.Sites.Contains(site))
        && (match.Tags.Count == 0 || match.Tags.Any(tags.Contains))
        && (match.Devices.Count == 0 || match.Devices.Any(p => Wildcard(p, id)));

    public static bool Matches(MatchDef match, DeviceStatus d) => Matches(match, d.Id, d.Type, d.Site, d.Tags);

    private static bool Wildcard(string pattern, string id) => pattern.Contains('*')
        ? Regex.IsMatch(id, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$")
        : pattern == id;

    /// <summary>Formats a value using the metric's states, decimals and unit.</summary>
    public static string Format(MetricDef? metric, double value, bool withUnit = true)
    {
        if (metric?.Kind == MetricKind.State)
            return metric.States.TryGetValue((int)value, out var state)
                ? state.Name
                : value.ToString(CultureInfo.InvariantCulture);
        var text = value.ToString("F" + (metric?.Decimals ?? 1), CultureInfo.InvariantCulture);
        if (!withUnit || string.IsNullOrEmpty(metric?.Unit)) return text;
        return metric.Unit == "%" ? text + "%" : $"{text} {metric.Unit}";
    }
}

/// <summary>Turns ever-increasing counters into per-second rates.</summary>
public sealed class CounterRates
{
    private readonly Dictionary<string, (double Raw, DateTimeOffset Time)> _last = [];

    /// <summary>Returns null for the first reading and after a counter reset.</summary>
    public double? Next(string key, double raw, DateTimeOffset time)
    {
        var known = _last.TryGetValue(key, out var last);
        _last[key] = (raw, time);
        var seconds = (time - last.Time).TotalSeconds;
        return known && raw >= last.Raw && seconds > 0 ? (raw - last.Raw) / seconds : null;
    }
}
