using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;

namespace NetworkMonitor.Simulator;

/// <summary>Runs every simulated SNMP device of a scenario.</summary>
public sealed class SimulatedNetwork : IAsyncDisposable
{
    private readonly Scenario _scenario;
    private readonly Dictionary<string, Agent> _agents = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private readonly DateTime _start = DateTime.UtcNow;
    private long _requests;

    public SimulatedNetwork(Scenario scenario)
    {
        _scenario = scenario;
        var topology = new Topology(scenario);
        var user = new OctetString(scenario.V3.User);
        var privacy = new AESPrivacyProvider(new OctetString(scenario.V3.PrivacyPassphrase),
            new SHA256AuthenticationProvider(new OctetString(scenario.V3.AuthPassphrase)));

        foreach (var device in scenario.Devices.Where(d => d.Kind is not null))
            _agents[device.Id] = new(device, scenario, topology, user, privacy, () => (DateTime.UtcNow - _start).TotalSeconds,
                () => Interlocked.Increment(ref _requests));
        foreach (var agent in _agents.Values) _tasks.Add(agent.RunAsync(_stop.Token));
    }

    public long Requests => Interlocked.Read(ref _requests);
    public void SetOffline(string device, bool offline) => _agents[device].Offline = offline;
    public void SetValue(string device, string oid, double? value) => _agents[device].Override(oid, value);

    /// <summary>Changes a port's state and sends the matching linkDown or linkUp trap.</summary>
    public async Task SetPort(string device, int port, bool up)
    {
        _agents[device].Override($"1.3.6.1.2.1.2.2.1.8.{port}", up ? null : 2);
        await SendPortTrap(device, port, up);
    }

    private async Task SendPortTrap(string device, int port, bool up)
    {
        await SendLog(device, up ? 5 : 3, $"%LINK-3-UPDOWN: Interface ge{port}, changed state to {(up ? "up" : "down")}");
        foreach (var target in _scenario.TrapTargets)
            await _agents[device].SendTrap(IPEndPoint.Parse(target), up ? "1.3.6.1.6.3.1.1.5.4" : "1.3.6.1.6.3.1.1.5.3", port);
    }

    public async Task SendTrap(string device, string oid, string text)
    {
        foreach (var target in _scenario.TrapTargets) await _agents[device].SendTrap(IPEndPoint.Parse(target), oid, text);
    }

    /// <summary>Sends a log message in the style of a switch.</summary>
    public async Task SendLog(string device, int level, string text)
    {
        var line = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"<{23 * 8 + level}>{DateTime.Now:MMM d HH:mm:ss.fff}: {text}");
        foreach (var target in _scenario.LogTargets) await _agents[device].Send(IPEndPoint.Parse(target), System.Text.Encoding.UTF8.GetBytes(line));
    }

    /// <summary>Connects a device: the switch port comes up and its tables list the new device.</summary>
    public async Task PlugIn(string device)
    {
        _scenario.Devices.Single(d => d.Id == device).Unplugged = false;
        if (_agents.TryGetValue(device, out var plugged)) plugged.Offline = false;
        Rewire();
        foreach (var link in new Topology(_scenario).Links(device))
            if (_agents.ContainsKey(link.Peer)) await SetPort(link.Peer, link.PeerPort, up: true);
    }

    /// <summary>Pulls the device's cables: it falls silent and the ports at the other end go down.</summary>
    public async Task Unplug(string device)
    {
        var links = new Topology(_scenario).Links(device).ToList();
        if (_agents.TryGetValue(device, out var agent)) agent.Offline = true;
        _scenario.Devices.Single(d => d.Id == device).Unplugged = true;
        Rewire();
        foreach (var link in links.Where(l => _agents.ContainsKey(l.Peer))) await SendPortTrap(link.Peer, link.PeerPort, up: false);
    }

    public void LearnAddress(string device)
    {
        _scenario.Devices.Single(d => d.Id == device).AddressKnown = true;
        Rewire();
    }

    private void Rewire()
    {
        var topology = new Topology(_scenario);
        foreach (var agent in _agents.Values) agent.Load(topology);
    }

    public async Task RunFaultsAsync(CancellationToken ct)
    {
        var active = new HashSet<Fault>();
        while (!ct.IsCancellationRequested)
        {
            var second = (DateTime.UtcNow - _start).TotalSeconds % _scenario.Faults.CycleSeconds;
            foreach (var fault in _scenario.Faults.Events)
            {
                var on = second >= fault.At && second < fault.At + fault.For;
                if (fault.PlugIn)
                {
                    if (on && active.Add(fault))
                    {
                        Console.WriteLine($"{DateTime.Now:T}  plugged in: {fault.Device}");
                        await PlugIn(fault.Device);
                    }
                    continue;
                }
                if (fault.Trap is not null)
                {
                    if (on ? active.Add(fault) : active.Remove(fault) && false) await SendTrap(fault.Device, fault.Trap, fault.Text);
                    continue;
                }
                if (fault.Log is not null)
                {
                    if (on ? active.Add(fault) : active.Remove(fault) && false) await SendLog(fault.Device, (int)fault.Value, fault.Log);
                    continue;
                }
                if (on ? !active.Add(fault) : !active.Remove(fault)) continue;
                Console.WriteLine($"{DateTime.Now:T}  {(on ? "fault" : "fixed")}: {fault.Device} "
                    + (fault.Offline ? "offline" : fault.Port is { } p ? $"port {p} down" : $"{fault.Oid} = {fault.Value}"));
                if (fault.Offline) SetOffline(fault.Device, on);
                else if (fault.Port is { } port) await SetPort(fault.Device, port, !on);
                else if (fault.Oid is not null) SetValue(fault.Device, fault.Oid, on ? fault.Value : null);
            }
            await Task.Delay(500, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_tasks);
        foreach (var agent in _agents.Values) agent.Dispose();
    }
}

/// <summary>Works out which port of a device leads to every other device.</summary>
internal sealed class Topology
{
    public readonly record struct Link(string Device, int Port, string Peer, int PeerPort);

    public Dictionary<string, SimDevice> Devices { get; }
    private readonly ILookup<string, Link> _links;

    public Topology(Scenario scenario)
    {
        Devices = scenario.Devices.ToDictionary(d => d.Id);
        _links = scenario.Links.Where(l => !Devices[l[0]].Unplugged && !Devices[l[2]].Unplugged).SelectMany(l => new Link[]
        {
            new(l[0], int.Parse(l[1]), l[2], int.Parse(l[3])),
            new(l[2], int.Parse(l[3]), l[0], int.Parse(l[1])),
        }).ToLookup(l => l.Device);
    }

    public IEnumerable<Link> Links(string device) => _links[device];

    /// <summary>MAC table: every device within reach, with the local port that leads to it.</summary>
    public Dictionary<string, int> Reach(string device)
    {
        var ports = new Dictionary<string, int>();
        var queue = new Queue<(string Device, int Port)>();
        foreach (var link in _links[device])
            if (ports.TryAdd(link.Peer, link.Port)) queue.Enqueue((link.Peer, link.Port));

        // In load tests, full tables for every device would need gigabytes of memory.
        if (Devices.Count > 500) return ports;
        while (queue.TryDequeue(out var item))
            foreach (var link in _links[item.Device])
                if (link.Peer != device && ports.TryAdd(link.Peer, item.Port)) queue.Enqueue((link.Peer, item.Port));
        return ports;
    }

    public static byte[] Mac(SimDevice d) => [0x02, 0x00, .. IPAddress.Parse(d.Address).GetAddressBytes()];
}

internal sealed class Agent : IDisposable
{
    private sealed class OidComparer : IComparer<uint[]>
    {
        public int Compare(uint[]? a, uint[]? b) => a.AsSpan().SequenceCompareTo(b);
    }

    private static readonly OidComparer Order = new();
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Scenario _scenario;
    private readonly SimDevice _device;
    private readonly OctetString _user;
    private readonly IPrivacyProvider _privacy;
    private readonly UserRegistry _users = new();
    private readonly OctetString _engine;
    private readonly Func<double> _clock;
    private readonly Action _count;
    private volatile (uint[][] Oids, Func<ISnmpData>[] Values)[] _mib = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> _overrides = [];

    public volatile bool Offline;

    public Agent(SimDevice device, Scenario scenario, Topology topology, OctetString user, IPrivacyProvider privacy,
        Func<double> clock, Action count)
    {
        (_device, _scenario, _user, _privacy, _clock, _count) = (device, scenario, user, privacy, clock, count);
        _users.Add(user, privacy);
        _engine = new OctetString([0x80, 0, 0x7E, 0xD9, 3, .. Topology.Mac(device)]);

        Load(topology);

        if (OperatingSystem.IsWindows())
            _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);   // ignore "port unreachable" replies
        _socket.Bind(new IPEndPoint(IPAddress.Parse(device.Address), scenario.SnmpPort));
    }

    public void Load(Topology topology)
    {
        var mib = new SortedList<uint[], Func<ISnmpData>>(Order);
        foreach (var (oid, value) in Mib(topology)) mib[oid.Split('.').Select(uint.Parse).ToArray()] = value;
        _mib = [([.. mib.Keys], [.. mib.Values])];
    }

    public void Override(string oid, double? value)
    {
        if (value is { } v) _overrides[oid] = v;
        else _overrides.TryRemove(oid, out _);
    }

    private IEnumerable<(string, Func<ISnmpData>)> Mib(Topology topology)
    {
        static Func<ISnmpData> Text(string s) => Raw(System.Text.Encoding.ASCII.GetBytes(s));
        static Func<ISnmpData> Raw(byte[] b) { var data = new OctetString(b); return () => data; }
        static Func<ISnmpData> Int(int i) { var data = new Integer32(i); return () => data; }
        static string PortName(int port) => $"ge{port}";
        Func<ISnmpData> Live(string oid, Func<double> value) => () => new Integer32((int)Math.Round(_overrides.GetValueOrDefault(oid, value())));

        var kind = _scenario.Kinds[_device.Kind!];
        yield return ("1.3.6.1.2.1.1.1.0", Text(kind.SysDescr));
        yield return ("1.3.6.1.2.1.1.2.0", () => new ObjectIdentifier(kind.SysObjectId));
        yield return ("1.3.6.1.2.1.1.3.0", () => new TimeTicks((uint)(_clock() * 100)));
        yield return ("1.3.6.1.2.1.1.5.0", Text(_device.Id));

        for (var port = 1; port <= _device.Ports; port++)
        {
            var status = $"1.3.6.1.2.1.2.2.1.8.{port}";
            var linked = topology.Links(_device.Id).Any(l => l.Port == port);
            yield return (status, Live(status, () => linked ? 1 : 2));
            yield return ($"1.3.6.1.2.1.31.1.1.1.1.{port}", Text(PortName(port)));
        }

        var phase = Math.Abs(_device.Address.GetHashCode()) % 100;
        foreach (var value in kind.Values)
        {
            for (var port = 1; port <= (value.Oid.Contains("{port}") ? _device.Ports : 1); port++)
            {
                var oid = value.Oid.Replace("{port}", $"{port}");
                if (value.Text is not null)
                {
                    yield return (oid, Text(value.Text));
                    continue;
                }
                double Wave() => value.Wave * Math.Sin(2 * Math.PI * (_clock() + phase) / value.Period);
                if (value.Type == ValueType.Integer) yield return (oid, Live(oid, () => value.Value + Wave()));
                else
                {
                    // The integral of the rate, so the counter only ever rises. Each port has its own share and rhythm.
                    var (share, shift) = value.Oid.Contains("{port}") ? (0.3 + port * 7 % 10 * 0.07, port * 17.0) : (1, 0);
                    double Angle(double time) => Math.Cos(2 * Math.PI * (time + shift) / value.Period);
                    double Total() => share * (value.Value * _clock() - value.Wave * value.Period / (2 * Math.PI) * (Angle(_clock()) - Angle(0)));
                    yield return oid.StartsWith("1.3.6.1.2.1.31.")
                        ? (oid, () => new Counter64((ulong)Total()))
                        : (oid, () => new Counter32((uint)((ulong)Total() % uint.MaxValue)));
                }
            }
        }

        if (_device.Lldp)
        {
            yield return ("1.0.8802.1.1.2.1.3.2.0", Raw(Topology.Mac(_device)));
            for (var port = 1; port <= _device.Ports; port++)
                yield return ($"1.0.8802.1.1.2.1.3.7.1.3.{port}", Text(PortName(port)));
            foreach (var link in topology.Links(_device.Id).Where(l => topology.Devices[l.Peer].Lldp))
            {
                var peer = topology.Devices[link.Peer];
                var row = $"0.{link.Port}.1";
                yield return ($"1.0.8802.1.1.2.1.4.1.1.4.{row}", Int(4));
                yield return ($"1.0.8802.1.1.2.1.4.1.1.5.{row}", Raw(Topology.Mac(peer)));
                yield return ($"1.0.8802.1.1.2.1.4.1.1.6.{row}", Int(5));
                yield return ($"1.0.8802.1.1.2.1.4.1.1.7.{row}", Text(PortName(link.PeerPort)));
                yield return ($"1.0.8802.1.1.2.1.4.1.1.9.{row}", Text(peer.Id));
                yield return ($"1.0.8802.1.1.2.1.4.2.1.3.{row}.1.4.{peer.Address}", Int(2));
            }
        }

        if (_device.Ports <= 1) yield break;
        for (var port = 1; port <= _device.Ports; port++) yield return ($"1.3.6.1.2.1.17.1.4.1.2.{port}", Int(port));
        foreach (var (id, port) in topology.Reach(_device.Id))
        {
            var peer = topology.Devices[id];
            yield return ($"1.3.6.1.2.1.17.4.3.1.2.{string.Join('.', Topology.Mac(peer))}", Int(port));
            if (peer.AddressKnown) yield return ($"1.3.6.1.2.1.4.22.1.2.1.{peer.Address}", Raw(Topology.Mac(peer)));
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(65535, pinned: true);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct);
                if (Offline) continue;
                _count();
                foreach (var message in MessageFactory.ParseMessages(buffer, 0, received.ReceivedBytes, _users))
                    if (Answer(message) is { } response)
                        await _socket.SendToAsync(response.ToBytes(), SocketFlags.None, received.RemoteEndPoint, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex) { Console.WriteLine($"{_device.Id}: ignored a bad request: {ex.Message}"); }
        }
    }

    private ISnmpMessage? Answer(ISnmpMessage request)
    {
        if (request.Version == VersionCode.V3 != _device.V3) return null;
        if (!_device.V3)
            return request.Community().ToString() != _scenario.Community
                ? null
                : new ResponseMessage(request.RequestId(), request.Version, request.Community(), ErrorCode.NoError, 0, Rows(request));

        if (request.Parameters.UserName.ToString().Length == 0)
            return Report(request, "1.3.6.1.6.3.15.1.1.4.0");
        if (request.Parameters.UserName != _user || request is MalformedMessage)
            return Report(request, "1.3.6.1.6.3.15.1.1.3.0");

        var pdu = new ResponsePdu(request.RequestId(), ErrorCode.NoError, 0, Rows(request));
        return new ResponseMessage(VersionCode.V3,
            new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), Levels.Authentication | Levels.Privacy),
            new SecurityParameters(_engine, new Integer32(1), new Integer32((int)_clock()), _user,
                _privacy.AuthenticationProvider.CleanDigest, _privacy.Salt),
            new Scope(_engine, OctetString.Empty, pdu), _privacy, true, null);
    }

    private ReportMessage Report(ISnmpMessage request, string reason)
    {
        var plain = DefaultPrivacyProvider.DefaultPair;
        var pdu = new ReportPdu(request.RequestId(), ErrorCode.NoError, 0, [new Variable(new ObjectIdentifier(reason), new Counter32(1))]);
        return new(VersionCode.V3, new Header(new Integer32(request.MessageId()), new Integer32(Messenger.MaxMessageSize), 0),
            new SecurityParameters(_engine, new Integer32(1), new Integer32((int)_clock()), OctetString.Empty,
                plain.AuthenticationProvider.CleanDigest, plain.Salt),
            new Scope(_engine, OctetString.Empty, pdu), plain, null);
    }

    private List<Variable> Rows(ISnmpMessage request)
    {
        var (oids, values) = _mib[0];
        var asked = request.Pdu().Variables;
        var result = new List<Variable>();
        if (request.Pdu().TypeCode == SnmpType.GetRequestPdu)
        {
            foreach (var v in asked)
            {
                var i = Array.BinarySearch(oids, v.Id.ToNumerical(), Order);
                result.Add(new(v.Id, i >= 0 ? values[i]() : new NoSuchObject()));
            }
            return result;
        }

        var repeat = request.Pdu().TypeCode == SnmpType.GetBulkRequestPdu ? request.Pdu().ErrorIndex.ToInt32() : 1;
        foreach (var v in asked)
        {
            var i = Array.BinarySearch(oids, v.Id.ToNumerical(), Order);
            i = i >= 0 ? i + 1 : ~i;
            for (var n = 0; n < repeat; n++, i++)
            {
                if (i >= oids.Length)
                {
                    result.Add(new(v.Id, new EndOfMibView()));
                    break;
                }
                result.Add(new(new ObjectIdentifier(oids[i]), values[i]()));
            }
        }
        return result;
    }

    public Task SendTrap(IPEndPoint target, string oid, int port) =>
        SendTrap(target, oid, new Variable(new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.1.{port}"), new Integer32(port)));

    public Task SendTrap(IPEndPoint target, string oid, string text) =>
        SendTrap(target, oid, new Variable(new ObjectIdentifier("1.3.6.1.4.1.32473.10.9.1.0"), new OctetString(text)));

    private async Task SendTrap(IPEndPoint target, string oid, Variable variable)
    {
        List<Variable> variables = [variable];
        var trap = new TrapV2Message(Messenger.NextRequestId, VersionCode.V2, new OctetString(_scenario.Community),
            new ObjectIdentifier(oid), (uint)(_clock() * 100), variables);
        await _socket.SendToAsync(trap.ToBytes(), SocketFlags.None, target);
    }

    public async Task Send(IPEndPoint target, byte[] data) => await _socket.SendToAsync(data, SocketFlags.None, target);

    public void Dispose() => _socket.Dispose();
}
