using System.Net;
using System.Net.NetworkInformation;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>This server cannot use ping at all, which says nothing about the device.</summary>
public sealed class PingUnavailable(string reason)
    : InvalidOperationException($"This server cannot use ping. On Linux, install it (package iputils or iputils-ping). {reason}");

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
            catch (Exception ex) when (((ex as PingException)?.InnerException ?? ex) is PlatformNotSupportedException or UnauthorizedAccessException)
            {
                throw new PingUnavailable(ex.GetBaseException().Message);
            }
            catch (PingException) { }
        }
        return null;
    }
}
