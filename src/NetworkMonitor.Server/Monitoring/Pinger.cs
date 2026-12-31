using System.Net;
using System.Net.NetworkInformation;

namespace NetworkMonitor.Server.Monitoring;

public static class Pinger
{
    /// <summary>Returns the round-trip time in milliseconds, or null if there is no answer.</summary>
    public static async Task<double?> TryAsync(IPAddress address, TimeSpan timeout, int retries, CancellationToken ct)
    {
        using var ping = new Ping();
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            try
            {
                var reply = await ping.SendPingAsync(address, timeout, cancellationToken: ct);
                if (reply.Status == IPStatus.Success) return reply.RoundtripTime;
            }
            catch (PingException ex) when (ex.InnerException is not PlatformNotSupportedException and not UnauthorizedAccessException) { }
        }
        return null;
    }
}
