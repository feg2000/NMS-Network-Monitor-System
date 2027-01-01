using System.Net;
using System.Net.Sockets;

namespace NetworkMonitor.Core.Discovery;

/// <summary>Networks such as 192.168.1.0/24, as people write them.</summary>
public static class NetworkRanges
{
    /// <summary>A wider range could hardly be the network of one organisation.</summary>
    public const int Widest = 8;

    /// <summary>Accepts any address of the network, so 192.168.1.10/24 means 192.168.1.0/24. Null if it is not valid.</summary>
    public static string? Normalise(string? text)
    {
        var parts = (text ?? "").Trim().Split('/');
        if (parts.Length != 2 || parts[0].Count(c => c == '.') != 3 || !IPAddress.TryParse(parts[0], out var address)
            || address.AddressFamily != AddressFamily.InterNetwork || !int.TryParse(parts[1], out var length) || length is < 0 or > 32) return null;
        var value = ToNumber(address) & (length == 0 ? 0 : uint.MaxValue << (32 - length));
        return $"{value >> 24}.{value >> 16 & 255}.{value >> 8 & 255}.{value & 255}/{length}";
    }

    public static string? Problem(string? network) =>
        Normalise(network) is not { } valid ? "Write the network as an address and a length, such as 192.168.1.0/24."
        : int.Parse(valid.Split('/')[1]) < Widest ? $"This is too wide. Use /{Widest} or a higher number."
        : null;

    public static bool Contains(IEnumerable<string> networks, string? address) =>
        IPAddress.TryParse(address, out var ip) && networks.Any(n => IPNetwork.TryParse(Normalise(n), out var network) && network.Contains(ip));

    /// <summary>The usual size of one local network. An administrator can change it.</summary>
    public static string Suggest(string address) => Normalise($"{address}/24")!;

    /// <summary>Addresses that are used only inside organisations, never on the internet.</summary>
    public static bool IsPrivate(string address) => Contains(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8", "169.254.0.0/16", "100.64.0.0/10"], address);

    private static uint ToNumber(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];
    }
}
