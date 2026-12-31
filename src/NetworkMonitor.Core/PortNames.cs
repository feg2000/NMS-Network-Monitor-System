using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace NetworkMonitor.Core;

/// <summary>
/// Compares port names. Equipment writes the same port in several ways, such as Gi1/0/2 in one table
/// and GigabitEthernet1/0/2 in another.
/// </summary>
public static partial class PortNames
{
    // The same few names occur on every device and are compared all the time.
    private const int CacheLimit = 50_000;
    private static readonly ConcurrentDictionary<string, string> Cache = [];

    public static string Key(string name)
    {
        if (Cache.TryGetValue(name, out var key)) return key;
        key = Read(name);
        if (Cache.Count < CacheLimit) Cache[name] = key;
        return key;
    }

    private static string Read(string name)
    {
        var match = Pattern().Match(name.Trim());
        return match.Success
            ? (match.Groups[1].Value[..Math.Min(2, match.Groups[1].Length)] + match.Groups[2].Value).ToLowerInvariant()
            : name.Trim().ToLowerInvariant();
    }

    public static bool Same(string a, string b) => a == b || Key(a) == Key(b);

    [GeneratedRegex(@"^([A-Za-z]+)[\s-]*(\d[\d/.:]*)$")]
    private static partial Regex Pattern();
}
