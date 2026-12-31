using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Snmp;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <param name="Stamp">The device's uptime when it sent the trap, which tells copies from repetitions.</param>
public sealed record TrapMessage(string Device, string Oid, Dictionary<string, string> Variables, string Stamp);

/// <summary>Receives SNMP traps and accepts only those that match a known device and its credential.</summary>
public sealed class TrapReceiver(ConfigStore config, ServerOptions options, EventLog events, ILogger<TrapReceiver> log)
{
    private const string LinkTraps = "1.3.6.1.6.3.1.1.5";
    public const string LinkUp = LinkTraps + ".4";
    private const string TrapOid = "1.3.6.1.6.3.1.1.4.1.0";
    private long _accepted, _rejected;

    public long Accepted => Interlocked.Read(ref _accepted);
    public long Rejected => Interlocked.Read(ref _rejected);

    public async Task RunAsync(Action<TrapMessage> handle, CancellationToken ct)
    {
        var settings = config.Current.System.Traps;
        if (!settings.Enabled) return;
        var port = options.TrapPort ?? settings.Port;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20 };
        try { socket.Bind(new IPEndPoint(IPAddress.Parse(settings.Address), port)); }
        catch (SocketException ex)
        {
            log.LogError("Traps are not received: UDP port {Port} cannot be opened ({Reason}). Polling still works.", port, ex.SocketErrorCode);
            return;
        }

        var buffer = new byte[65535];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct);
                var source = ((IPEndPoint)received.RemoteEndPoint).Address;
                if (Read(config.Current, buffer, received.ReceivedBytes, source) is { } trap)
                {
                    Interlocked.Increment(ref _accepted);
                    handle(trap);
                }
                else
                {
                    Interlocked.Increment(ref _rejected);
                    events.AddRejected(EventKind.Trap, "traps", source.ToString(), WhyRejected(config.Current, source), DateTimeOffset.UtcNow);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _rejected);
                log.LogDebug(ex, "Ignored an unreadable trap.");
            }
        }
    }

    private static string WhyRejected(ActiveConfig current, IPAddress source)
    {
        var text = source.ToString();
        return current.Config.Devices.Count(d => d.Address == text && d.Enabled) switch
        {
            0 => "no device has this address",
            1 => "its SNMP login does not match the device's credential, or it is not a readable trap",
            _ => "several devices share this address",
        };
    }

    /// <summary>Returns null for anything that is not a trap from a known device with the right credential.</summary>
    public static TrapMessage? Read(ActiveConfig current, byte[] data, int length, IPAddress source)
    {
        var text = source.ToString();
        var devices = current.Config.Devices.Where(d => d.Address == text && d.Enabled && d.Credential is not null).Take(2).ToList();

        // Two devices behind one address cannot be told apart, so guessing would be wrong.
        if (devices.Count != 1) return null;
        var access = current.Access(devices[0].Credential!);

        var message = MessageFactory.ParseMessages(data, 0, length, access.Users).FirstOrDefault();
        if (message is null || !access.Trusts(message)) return null;
        var variables = message.Pdu().Variables.Select(SnmpSession.Row).GroupBy(r => r.Oid).ToDictionary(g => g.Key, g => g.First().Text);
        var oid = message switch
        {
            TrapV1Message { Generic: GenericCode.EnterpriseSpecific } v1 => $"{SnmpSession.Text(v1.Enterprise)}.0.{v1.Specific}",
            TrapV1Message v1 => $"{LinkTraps}.{(int)v1.Generic + 1}",
            TrapV2Message v2 => SnmpSession.Text(v2.Enterprise),
            _ when message.TypeCode() == SnmpType.TrapV2Pdu => variables.GetValueOrDefault(TrapOid),
            _ => null,
        };
        var stamp = message switch
        {
            TrapV1Message v1 => v1.TimeStamp.ToString(),
            TrapV2Message v2 => v2.TimeStamp.ToString(),
            _ => variables.GetValueOrDefault("1.3.6.1.2.1.1.3.0", ""),
        };
        return oid is null ? null : new(devices[0].Id, oid, variables, stamp);
    }
}
