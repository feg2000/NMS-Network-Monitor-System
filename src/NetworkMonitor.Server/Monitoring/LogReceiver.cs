using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using NetworkMonitor.Core;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <param name="Raw">Fingerprint of the message as sent, and Via the server that received it. Together they tell copies from repetitions.</param>
public sealed record LogMessage(string Device, int Level, int Facility, string Program, string Text, string Raw, string Via);

/// <summary>
/// Receives the devices' own log messages (syslog over UDP). They carry no proof of who sent them, so they are only
/// accepted from addresses of known devices.
/// </summary>
public sealed class LogReceiver(ConfigStore config, ServerOptions options, EventLog events, ILogger<LogReceiver> log)
{
    private long _accepted, _rejected;

    public long Accepted => Interlocked.Read(ref _accepted);
    public long Rejected => Interlocked.Read(ref _rejected);

    public async Task RunAsync(Action<LogMessage> handle, CancellationToken ct)
    {
        var settings = config.Current.System.Logs;
        if (!settings.Enabled) return;
        var port = options.LogPort ?? settings.Port;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 8 << 20 };
        try { socket.Bind(new IPEndPoint(IPAddress.Parse(settings.Address), port)); }
        catch (SocketException ex)
        {
            log.LogError("Log messages are not received: UDP port {Port} cannot be opened ({Reason}). Everything else still works.", port, ex.SocketErrorCode);
            return;
        }

        var buffer = new byte[65535];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct);
                var source = ((IPEndPoint)received.RemoteEndPoint).Address.ToString();
                var devices = config.Current.ByAddress[source].Take(2).ToList();
                if (devices.Count != 1)
                {
                    Interlocked.Increment(ref _rejected);
                    events.AddRejected(EventKind.Log, "log messages", source, devices.Count == 0 ? "no device has this address" : "several devices share this address", DateTimeOffset.UtcNow);
                    continue;
                }
                Interlocked.Increment(ref _accepted);
                var data = buffer.AsMemory(0, received.ReceivedBytes);
                if (LogText.Parse(data.Span) is not { } line || line.Level > config.Current.LeastLogLevel) continue;
                handle(new(devices[0].Id, line.Level, line.Facility, line.Program, line.Text, Convert.ToHexString(SHA256.HashData(data.Span))[..24], options.NodeId));
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _rejected);
                log.LogDebug(ex, "Ignored an unreadable log message.");
            }
        }
    }
}
