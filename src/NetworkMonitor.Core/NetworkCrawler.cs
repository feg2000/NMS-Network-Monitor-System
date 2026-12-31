using System.Net;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core.Discovery;

public sealed record SnmpRow(string Oid, byte[] Bytes, string Text);

/// <summary>Read-only SNMP access used by discovery.</summary>
public interface ISnmpReader
{
    /// <summary>Returns null when the device does not answer with this credential.</summary>
    Task<DeviceIdentity?> IdentifyAsync(IPAddress address, int port, string credentialId, CancellationToken ct);

    /// <summary>Returns no rows when the device does not support the table.</summary>
    Task<IReadOnlyList<SnmpRow>> WalkAsync(IPAddress address, int port, string credentialId, string oid, CancellationToken ct);
}

public sealed class DiscoveredNode
{
    public required string Key { get; init; }
    public IPAddress? Address { get; set; }

    /// <summary>Hardware address, or another id the device gave its neighbours.</summary>
    public string? Chassis { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }

    /// <summary>Set only when the device answered SNMP.</summary>
    public DeviceIdentity? Identity { get; set; }
    public string? Credential { get; set; }
    public string? Parent { get; set; }
    public int Depth { get; set; }

    /// <summary>True if the device may be contacted but did not answer SNMP.</summary>
    public bool Silent { get; set; }

    /// <summary>Why the device was not queried or did not answer.</summary>
    public string? Note { get; set; }
}

public sealed record DiscoveredLink(string From, string FromPort, string To, string ToPort, string Source);
public sealed record DiscoveryResult(List<DiscoveredNode> Nodes, List<DiscoveredLink> Links, List<string> Warnings);
public sealed record DiscoveryProgress(int Found, int Waiting, string Current);

/// <summary>
/// Walks a network outward from one device by reading neighbour tables. It only contacts
/// addresses that devices report and that are inside the allowed networks; it never sweeps ranges.
/// Known devices, other than the root, are linked to but not read again.
/// </summary>
public sealed class NetworkCrawler(
    ISnmpReader snmp, DiscoveryConfig options, int port, IReadOnlyList<string> credentials,
    IProgress<DiscoveryProgress>? progress = null, IReadOnlySet<IPAddress>? known = null)
{
    private static class Oids
    {
        public const string LocalChassis = "1.0.8802.1.1.2.1.3.2";
        public const string LocalPort = "1.0.8802.1.1.2.1.3.7.1";
        public const string Remote = "1.0.8802.1.1.2.1.4.1.1";
        public const string RemoteAddress = "1.0.8802.1.1.2.1.4.2.1";
        public const string Cdp = "1.3.6.1.4.1.9.9.23.1.2.1.1";
        public const string Arp = "1.3.6.1.2.1.4.22.1.2";
        public const string IfName = "1.3.6.1.2.1.31.1.1.1.1";
        public const string BridgePort = "1.3.6.1.2.1.17.1.4.1.2";
        public const string Fdb = "1.3.6.1.2.1.17.4.3.1.2";
        public const string VlanFdb = "1.3.6.1.2.1.17.7.1.2.2.1.2";
    }

    private sealed record Neighbour(
        string LocalPort, string RemotePort, string? ChassisId, IPAddress? Address, string? Name, string? Description, string Source);

    private sealed record Scan(
        DeviceIdentity Identity, string Credential, string? ChassisId, List<Neighbour> Neighbours,
        Dictionary<string, IPAddress> Arp, Dictionary<string, List<string>> MacsByPort);

    private readonly List<IPNetwork> _allowed = [.. options.AllowedNetworks.Select(IPNetwork.Parse)];
    private readonly Dictionary<string, DiscoveredNode> _nodes = [];
    private readonly Dictionary<string, Scan> _scans = [];
    private readonly Dictionary<string, string> _keyByChassis = [];
    private readonly Dictionary<IPAddress, string> _keyByAddress = [];
    private readonly Dictionary<string, IPAddress> _arp = [];
    private readonly List<DiscoveredLink> _links = [];
    private readonly HashSet<string> _warnings = [];

    /// <summary>
    /// Reads the address table of another device first, usually the router. A switch often knows
    /// only the hardware address of what is connected to it.
    /// </summary>
    public async Task ReadAddressesAsync(IPAddress device, int devicePort, string credential, CancellationToken ct)
    {
        if (!IsAllowed(device)) return;
        foreach (var row in await snmp.WalkAsync(device, devicePort, credential, Oids.Arp, ct))
            if (row.Bytes.Length == 6 && AddressFromTail(Suffix(row, Oids.Arp)) is { } ip) _arp[Hex(row.Bytes)] = ip;
    }

    public async Task<DiscoveryResult> RunAsync(IPAddress root, CancellationToken ct)
    {
        if (!IsAllowed(root))
            throw new InvalidOperationException($"{root} is outside system.discovery.allowedNetworks.");

        var frontier = new List<DiscoveredNode> { AddNode(root, null, null, null, null)! };
        while (frontier.Count > 0)
        {
            var scans = await ScanAll(frontier, ct);
            var next = new List<DiscoveredNode>();

            // Register every scanned device first, so links between them resolve to one node each.
            foreach (var (node, scan) in scans)
                if (scan is not null) Register(node, scan);
            foreach (var (node, scan) in scans)
                if (scan is not null && _nodes.ContainsKey(node.Key))
                    foreach (var n in scan.Neighbours) Connect(node, n, next);

            // Forwarding tables are a fallback, used once the neighbour protocols find nothing new.
            if (next.Count == 0 && options.UseForwardingTables) AddFromForwardingTables(next);
            frontier = next;
        }

        if (_nodes[_nodes.Keys.First()].Identity is null)
            throw new InvalidOperationException($"{root} did not answer SNMP with any of the configured credentials.");
        return new([.. _nodes.Values], _links, [.. _warnings]);
    }

    private async Task<List<(DiscoveredNode Node, Scan? Scan)>> ScanAll(List<DiscoveredNode> nodes, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(options.MaxConcurrent);
        var waiting = nodes.Count;
        var tasks = nodes.Select(async node =>
        {
            await gate.WaitAsync(ct);
            try
            {
                progress?.Report(new(_nodes.Count, waiting, node.Name ?? node.Address?.ToString() ?? node.Key));
                return (node, await ScanDevice(node, ct));
            }
            finally
            {
                Interlocked.Decrement(ref waiting);
                gate.Release();
            }
        });
        return [.. await Task.WhenAll(tasks)];
    }

    private async Task<Scan?> ScanDevice(DiscoveredNode node, CancellationToken ct)
    {
        if (node.Address is not { } address)
        {
            node.Note = "No management address was reported.";
            return null;
        }
        if (!IsAllowed(address))
        {
            node.Note = "Outside the allowed networks, so it was not contacted.";
            return null;
        }
        if (node.Depth > options.MaxDepth)
        {
            node.Note = "Beyond maxDepth, so it was not contacted.";
            return null;
        }

        if (node.Depth > 0 && known?.Contains(address) == true) return null;

        // The credential that worked one hop closer is the most likely to work here.
        var parentCredential = node.Parent is null ? null : _nodes.GetValueOrDefault(node.Parent)?.Credential;
        foreach (var credential in credentials.OrderByDescending(c => c == parentCredential))
        {
            if (await snmp.IdentifyAsync(address, port, credential, ct) is not { } identity) continue;

            Task<IReadOnlyList<SnmpRow>> Walk(string oid) => snmp.WalkAsync(address, port, credential, oid, ct);
            var interfaces = (await Walk(Oids.IfName)).ToDictionary(r => Suffix(r, Oids.IfName), r => r.Text);
            var bridge = (await Walk(Oids.BridgePort))
                .ToDictionary(r => Suffix(r, Oids.BridgePort), r => interfaces.GetValueOrDefault(r.Text, r.Text));
            var chassis = (await Walk(Oids.LocalChassis)).FirstOrDefault(r => Suffix(r, Oids.LocalChassis) == "2.0" || r.Oid == Oids.LocalChassis + ".0");
            var neighbours = await Lldp(Walk, interfaces, bridge);
            neighbours.AddRange(await Cdp(Walk, interfaces));

            var arp = new Dictionary<string, IPAddress>();
            var macs = new Dictionary<string, List<string>>();
            if (options.UseForwardingTables)
            {
                foreach (var row in await Walk(Oids.Arp))
                    if (row.Bytes.Length == 6 && AddressFromTail(Suffix(row, Oids.Arp)) is { } ip)
                        arp[Hex(row.Bytes)] = ip;

                var table = await Walk(Oids.Fdb);
                if (table.Count == 0) table = await Walk(Oids.VlanFdb);
                foreach (var row in table)
                {
                    var mac = string.Concat(row.Oid.Split('.').TakeLast(6).Select(o => int.Parse(o).ToString("X2")));
                    if (row.Text == "0") continue;
                    var name = bridge.GetValueOrDefault(row.Text, row.Text);
                    if (!macs.TryGetValue(name, out var list)) macs[name] = list = [];
                    if (!list.Contains(mac)) list.Add(mac);
                }
            }
            return new(identity, credential, chassis is null ? null : Hex(chassis.Bytes), neighbours, arp, macs);
        }

        node.Silent = true;
        node.Note = "Did not answer SNMP with any of the configured credentials.";
        return null;
    }

    private static async Task<List<Neighbour>> Lldp(Func<string, Task<IReadOnlyList<SnmpRow>>> walk,
        Dictionary<string, string> interfaces, Dictionary<string, string> bridge)
    {
        var remote = await walk(Oids.Remote);
        if (remote.Count == 0) return [];

        var known = interfaces.Values.ToHashSet();
        var ports = new Dictionary<string, string>();
        foreach (var row in await walk(Oids.LocalPort))
        {
            // Column 3 is the port id and 4 its description; either may hold the interface name.
            var parts = Suffix(row, Oids.LocalPort).Split('.', 2);
            if (parts.Length == 2 && parts[0] is "3" or "4" && known.Contains(row.Text)) ports[parts[1]] = row.Text;
        }

        var addresses = new Dictionary<string, IPAddress>();
        foreach (var row in await walk(Oids.RemoteAddress))
        {
            // Index: column, timeMark, localPort, remoteIndex, addressSubtype, [length], address.
            var p = Suffix(row, Oids.RemoteAddress).Split('.');
            if (p.Length >= 9 && p[4] == "1" && AddressFromTail(string.Join('.', p)) is { } ip)
                addresses.TryAdd(string.Join('.', p[1..4]), ip);
        }

        var result = new List<Neighbour>();
        foreach (var group in remote.Select(r => (Row: r, Parts: Suffix(r, Oids.Remote).Split('.', 2)))
                     .Where(r => r.Parts.Length == 2).GroupBy(r => r.Parts[1]))
        {
            SnmpRow? Column(string id) => group.FirstOrDefault(r => r.Parts[0] == id).Row;
            var index = group.Key.Split('.');
            if (index.Length != 3) continue;
            var local = ports.GetValueOrDefault(index[1])
                ?? bridge.GetValueOrDefault(index[1]) ?? interfaces.GetValueOrDefault(index[1]) ?? index[1];

            // Port id subtype 3 is a MAC address; the description is more readable.
            var portId = Column("6")?.Text == "3" ? null : Column("7")?.Text;
            result.Add(new(local, FirstText(portId, Column("8")?.Text) ?? "",
                Column("5") is { } chassis ? Hex(chassis.Bytes) : null,
                addresses.GetValueOrDefault(group.Key), FirstText(Column("9")?.Text), FirstText(Column("10")?.Text), "lldp"));
        }
        return result;
    }

    private static async Task<List<Neighbour>> Cdp(Func<string, Task<IReadOnlyList<SnmpRow>>> walk, Dictionary<string, string> interfaces)
    {
        var result = new List<Neighbour>();
        foreach (var group in (await walk(Oids.Cdp)).Select(r => (Row: r, Parts: Suffix(r, Oids.Cdp).Split('.', 2)))
                     .Where(r => r.Parts.Length == 2).GroupBy(r => r.Parts[1]))
        {
            SnmpRow? Column(string id) => group.FirstOrDefault(r => r.Parts[0] == id).Row;
            var ifIndex = group.Key.Split('.')[0];
            var address = Column("4") is { Bytes.Length: 4 } a ? new IPAddress(a.Bytes) : null;
            result.Add(new(interfaces.GetValueOrDefault(ifIndex, ifIndex), Column("7")?.Text ?? "", null,
                address, FirstText(Column("6")?.Text), FirstText(Column("8")?.Text), "cdp"));
        }
        return result;
    }

    private void Register(DiscoveredNode node, Scan scan)
    {
        // The same device can be reached through two addresses; keep the first and point links at it.
        if (scan.ChassisId is not null && _keyByChassis.TryGetValue(scan.ChassisId, out var existing) && existing != node.Key
            && _nodes[existing].Identity is not null)
        {
            _nodes.Remove(node.Key);
            foreach (var address in _keyByAddress.Where(k => k.Value == node.Key).Select(k => k.Key).ToList())
                _keyByAddress[address] = existing;
            for (var i = _links.Count - 1; i >= 0; i--)
            {
                var link = _links[i];
                if (link.From != node.Key && link.To != node.Key) continue;
                _links.RemoveAt(i);
                AddLink(link with
                {
                    From = link.From == node.Key ? existing : link.From,
                    To = link.To == node.Key ? existing : link.To,
                });
            }
            return;
        }

        node.Identity = scan.Identity;
        node.Credential = scan.Credential;
        node.Name = FirstText(scan.Identity.SysName, node.Name);
        node.Description = FirstText(scan.Identity.SysDescr, node.Description);
        if (scan.ChassisId is not null)
        {
            _keyByChassis[scan.ChassisId] = node.Key;
            node.Chassis = scan.ChassisId;
        }
        _scans[node.Key] = scan;
        foreach (var (mac, ip) in scan.Arp) _arp.TryAdd(mac, ip);
    }

    private void Connect(DiscoveredNode node, Neighbour n, List<DiscoveredNode> next)
    {
        var address = n.Address ?? (n.ChassisId is null ? null : _arp.GetValueOrDefault(n.ChassisId));
        var key = Find(n.ChassisId, address);
        if (key is null)
        {
            var added = AddNode(address, n.ChassisId, n.Name, n.Description, node);
            if (added is null) return;
            next.Add(added);
            key = added.Key;
        }
        AddLink(new(node.Key, n.LocalPort, key, n.RemotePort, n.Source));
    }

    private void AddFromForwardingTables(List<DiscoveredNode> next)
    {
        foreach (var (key, scan) in _scans)
        {
            var linked = _links.Where(l => l.From == key).Select(l => l.FromPort)
                .Concat(_links.Where(l => l.To == key).Select(l => l.ToPort)).ToHashSet();
            foreach (var (portName, macs) in scan.MacsByPort.Where(p => !linked.Contains(p.Key)))
            {
                // Several addresses behind one port means an unmanaged switch; the wiring behind it is unknown.
                if (macs.Count > 1)
                {
                    _warnings.Add($"{_nodes[key].Name ?? key}: {macs.Count} devices are behind port {portName} through equipment that does not report its links.");
                    continue;
                }

                var address = _arp.GetValueOrDefault(macs[0]);
                var target = Find(macs[0], address);
                if (target == key) continue;
                if (target is null)
                {
                    var added = AddNode(address, macs[0], null, null, _nodes[key]);
                    if (added is null) return;
                    next.Add(added);
                    target = added.Key;
                }
                AddLink(new(key, portName, target, "", "mac"));
            }
        }
    }

    private string? Find(string? chassis, IPAddress? address) =>
        chassis is not null && _keyByChassis.TryGetValue(chassis, out var byChassis) ? byChassis
        : address is not null && _keyByAddress.TryGetValue(address, out var byAddress) ? byAddress
        : null;

    private DiscoveredNode? AddNode(IPAddress? address, string? chassis, string? name, string? description, DiscoveredNode? parent)
    {
        if (_nodes.Count >= options.MaxDevices)
        {
            _warnings.Add($"Stopped at the limit of {options.MaxDevices} devices (system.discovery.maxDevices).");
            return null;
        }

        var key = address?.ToString() ?? chassis ?? name ?? $"unknown-{_nodes.Count}";
        if (_nodes.TryGetValue(key, out var existing)) return existing;
        var node = new DiscoveredNode
        {
            Key = key, Address = address, Chassis = chassis, Name = name ?? address?.ToString() ?? chassis, Description = description,
            Parent = parent?.Key, Depth = parent is null ? 0 : parent.Depth + 1,
        };
        _nodes[key] = node;
        if (address is not null) _keyByAddress.TryAdd(address, key);
        if (chassis is not null) _keyByChassis.TryAdd(chassis, key);
        return node;
    }

    private void AddLink(DiscoveredLink link)
    {
        if (link.From == link.To) return;

        // Both ends report the same cable. Each device knows its own port name best, so that one is kept.
        for (var i = 0; i < _links.Count; i++)
        {
            var l = _links[i];
            if (l.From == link.To && l.To == link.From && Same(l.FromPort, link.ToPort) && Same(l.ToPort, link.FromPort))
            {
                _links[i] = l with
                {
                    FromPort = l.FromPort.Length > 0 ? l.FromPort : link.ToPort,
                    ToPort = link.FromPort.Length > 0 ? link.FromPort : l.ToPort,
                };
                return;
            }
            if (l.From == link.From && l.To == link.To && l.FromPort == link.FromPort) return;
        }
        _links.Add(link);

        static bool Same(string a, string b) => a.Length == 0 || b.Length == 0 || PortNames.Same(a, b);
    }

    private bool IsAllowed(IPAddress address) => _allowed.Any(n => n.Contains(address));
    private static string Suffix(SnmpRow row, string prefix) => row.Oid.Length > prefix.Length ? row.Oid[(prefix.Length + 1)..] : "";
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes);
    private static string? FirstText(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static IPAddress? AddressFromTail(string oid) =>
        IPAddress.TryParse(string.Join('.', oid.Split('.').TakeLast(4)), out var ip) ? ip : null;
}
