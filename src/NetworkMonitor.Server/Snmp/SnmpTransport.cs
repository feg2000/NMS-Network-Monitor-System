using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;

namespace NetworkMonitor.Server.Snmp;

/// <summary>
/// Sends all SNMP requests through a few shared sockets. Opening a socket for each request, as the
/// library does by itself, took more than half of the processor time with thousands of devices.
/// </summary>
public sealed class SnmpTransport : IDisposable
{
    private const int Sockets = 4;
    private const int IgnoreUnreachable = unchecked((int)0x9800000C);   // SIO_UDP_CONNRESET

    private static readonly Lazy<SnmpTransport> V4 = new(() => new(AddressFamily.InterNetwork));
    private static readonly Lazy<SnmpTransport> V6 = new(() => new(AddressFamily.InterNetworkV6));

    private readonly Lock _lock = new();
    private readonly Dictionary<IPEndPoint, List<ChannelWriter<byte[]>>> _waiting = [];
    private readonly Socket[] _sockets;
    private readonly CancellationTokenSource _stop = new();
    private int _next;

    public static SnmpTransport For(IPEndPoint device) => (device.AddressFamily == AddressFamily.InterNetworkV6 ? V6 : V4).Value;

    private SnmpTransport(AddressFamily family)
    {
        _sockets = [.. Enumerable.Range(0, Sockets).Select(_ =>
        {
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20, SendBufferSize = 1 << 20 };
            if (OperatingSystem.IsWindows()) socket.IOControl(IgnoreUnreachable, [0, 0, 0, 0], null);
            socket.Bind(new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0));
            return socket;
        })];
        foreach (var socket in _sockets) _ = Task.Run(() => Receive(socket));
    }

    /// <summary>Sends one request and waits for the reply that matches it. Late replies to earlier requests are ignored.</summary>
    public async Task<ISnmpMessage> ExchangeAsync(IPEndPoint device, byte[] request, UserRegistry users,
        Func<ISnmpMessage, bool> isReply, CancellationToken ct)
    {
        var replies = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        lock (_lock)
        {
            if (!_waiting.TryGetValue(device, out var list)) _waiting[device] = list = [];
            list.Add(replies.Writer);
        }
        try
        {
            var socket = _sockets[(uint)Interlocked.Increment(ref _next) % Sockets];
            await socket.SendToAsync(request, SocketFlags.None, device, ct);
            while (true)
            {
                var data = await replies.Reader.ReadAsync(ct);
                ISnmpMessage? message;
                try { message = MessageFactory.ParseMessages(data, 0, data.Length, users).FirstOrDefault(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
                if (message is not null && isReply(message)) return message;
            }
        }
        finally
        {
            lock (_lock)
            {
                var list = _waiting[device];
                list.Remove(replies.Writer);
                if (list.Count == 0) _waiting.Remove(device);
            }
        }
    }

    private async Task Receive(Socket socket)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(65535, pinned: true);
        var any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);

                // Only addresses with an open request are listened to; everything else is dropped here.
                lock (_lock)
                    if (_waiting.TryGetValue((IPEndPoint)received.RemoteEndPoint, out var list))
                    {
                        var data = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                        foreach (var writer in list) writer.TryWrite(data);
                    }
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var socket in _sockets) socket.Dispose();
    }
}
