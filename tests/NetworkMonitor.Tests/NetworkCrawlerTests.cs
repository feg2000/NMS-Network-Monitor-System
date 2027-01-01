using System.Net;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Server.Monitoring;
using Xunit;

namespace NetworkMonitor.Tests;

public class NetworkCrawlerTests
{
    private sealed class FakeNetwork : ISnmpReader
    {
        private readonly Dictionary<string, (string Name, string Credential, List<SnmpRow> Rows)> _devices = [];
        public HashSet<string> Contacted { get; } = [];

        public FakeNetwork Device(string ip, string name, params SnmpRow[][] rows)
        {
            var chassis = new SnmpRow("1.0.8802.1.1.2.1.3.2.0", Mac(ip), "");
            _devices[ip] = (name, "good", [chassis, .. rows.SelectMany(r => r)]);
            return this;
        }

        public Task<DeviceIdentity?> IdentifyAsync(IPAddress address, int port, string credentialId, CancellationToken ct)
        {
            lock (Contacted) Contacted.Add(address.ToString());
            return Task.FromResult(_devices.TryGetValue(address.ToString(), out var d) && d.Credential == credentialId
                ? new DeviceIdentity("1.3.6.1.4.1.1", "test device", d.Name)
                : null);
        }

        public Task<IReadOnlyList<SnmpRow>> WalkAsync(IPAddress address, int port, string credentialId, string oid, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SnmpRow>>(
                [.. _devices[address.ToString()].Rows.Where(r => DeviceRules.IsUnder(r.Oid, oid))]);
    }

    private static byte[] Mac(string ip) => [2, 0, .. IPAddress.Parse(ip).GetAddressBytes()];
    private static SnmpRow Text(string oid, string text) => new(oid, System.Text.Encoding.ASCII.GetBytes(text), text);

    private static SnmpRow[] Port(int index, string name) =>
        [Text($"1.3.6.1.2.1.31.1.1.1.1.{index}", name), Text($"1.3.6.1.2.1.17.1.4.1.2.{index}", $"{index}")];

    private static SnmpRow[] Lldp(int localPort, string remoteIp, string remotePort) =>
    [
        new($"1.0.8802.1.1.2.1.4.1.1.5.0.{localPort}.1", Mac(remoteIp), ""),
        Text($"1.0.8802.1.1.2.1.4.1.1.6.0.{localPort}.1", "5"),
        Text($"1.0.8802.1.1.2.1.4.1.1.7.0.{localPort}.1", remotePort),
        Text($"1.0.8802.1.1.2.1.4.2.1.3.0.{localPort}.1.1.4.{remoteIp}", "2"),
    ];

    private static SnmpRow Fdb(string ip, int port) =>
        Text($"1.3.6.1.2.1.17.4.3.1.2.{string.Join('.', Mac(ip))}", $"{port}");

    private static SnmpRow Arp(string ip) => new($"1.3.6.1.2.1.4.22.1.2.1.{ip}", Mac(ip), "");

    private static Task<DiscoveryResult> Crawl(FakeNetwork network, Action<DiscoveryConfig>? change = null)
    {
        var options = new DiscoveryConfig { AllowedNetworks = ["10.0.0.0/24"] };
        change?.Invoke(options);
        return new NetworkCrawler(network, options, 161, ["bad", "good"])
            .RunAsync(IPAddress.Parse("10.0.0.1"), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RingIsWalkedOnceWithOneLinkPerCable()
    {
        var network = new FakeNetwork()
            .Device("10.0.0.1", "a", Port(1, "p1"), Port(2, "p2"), Lldp(1, "10.0.0.2", "p1"), Lldp(2, "10.0.0.3", "p2"))
            .Device("10.0.0.2", "b", Port(1, "p1"), Port(2, "p2"), Lldp(1, "10.0.0.1", "p1"), Lldp(2, "10.0.0.3", "p1"))
            .Device("10.0.0.3", "c", Port(1, "p1"), Port(2, "p2"), Lldp(1, "10.0.0.2", "p2"), Lldp(2, "10.0.0.1", "p2"));

        var result = await Crawl(network);

        Assert.Equal(["a", "b", "c"], result.Nodes.Select(n => n.Name).Order());
        Assert.Equal(3, result.Links.Count);
        Assert.All(result.Nodes, n => Assert.Equal("good", n.Credential));
    }

    [Fact]
    public async Task OneCableIsOneLinkEvenIfItsEndsWritePortNamesDifferently()
    {
        var network = new FakeNetwork()
            .Device("10.0.0.1", "a", Port(1, "Gi1/0/1"), Lldp(1, "10.0.0.2", "GigabitEthernet1/0/2"))
            .Device("10.0.0.2", "b", Port(1, "Gi1/0/2"), Lldp(1, "10.0.0.1", "GigabitEthernet1/0/1"));

        var link = Assert.Single((await Crawl(network)).Links);
        Assert.Equal(("Gi1/0/1", "Gi1/0/2"), (link.FromPort, link.ToPort));
    }

    [Fact]
    public async Task LeafWithoutLldpIsFoundFromMacAndArpTables()
    {
        var network = new FakeNetwork()
            .Device("10.0.0.1", "root", Port(1, "p1"), Lldp(1, "10.0.0.2", "up"), [Arp("10.0.0.9"), Fdb("10.0.0.9", 1)])
            .Device("10.0.0.2", "edge", Port(1, "up"), Port(7, "p7"), Lldp(1, "10.0.0.1", "p1"),
                [Fdb("10.0.0.1", 1), Fdb("10.0.0.9", 7)]);

        var result = await Crawl(network);

        var leaf = Assert.Single(result.Nodes, n => n.Address!.ToString() == "10.0.0.9");
        Assert.Null(leaf.Identity);
        Assert.NotNull(leaf.Note);
        var link = Assert.Single(result.Links, l => l.To == leaf.Key);
        Assert.Equal(("10.0.0.2", "p7", "mac"), (link.From, link.FromPort, link.Source));
    }

    [Theory]
    [InlineData("192.168.1.10/24", "192.168.1.0/24")]
    [InlineData(" 10.20.30.40/8 ", "10.0.0.0/8")]
    [InlineData("203.0.113.7/32", "203.0.113.7/32")]
    [InlineData("192.168.1.0", null)]
    [InlineData("192.168.1/24", null)]
    [InlineData("192.168.1.0/33", null)]
    [InlineData("fd00::/64", null)]
    [InlineData("", null)]
    public void NetworksAreUnderstoodAsPeopleWriteThem(string text, string? network) => Assert.Equal(network, NetworkRanges.Normalise(text));

    [Fact]
    public void AnAllowedNetworkCannotBeTheWholeInternet()
    {
        Assert.NotNull(NetworkRanges.Problem("0.0.0.0/0"));
        Assert.NotNull(NetworkRanges.Problem("128.0.0.0/1"));
        Assert.Null(NetworkRanges.Problem("192.168.1.10/24"));
        Assert.True(NetworkRanges.Contains(["10.0.0.0/8", "192.168.1.10/24"], "192.168.1.200"));
        Assert.False(NetworkRanges.Contains(["192.168.1.0/24"], "192.168.2.1"));
        Assert.False(NetworkRanges.Contains(["192.168.1.0/24"], "not an address"));
    }

    [Fact]
    public async Task AddressesOutsideTheAllowedNetworksAreShownButNeverContacted()
    {
        var network = new FakeNetwork()
            .Device("10.0.0.1", "root", Port(1, "p1"), Lldp(1, "192.168.1.1", "x"))
            .Device("192.168.1.1", "outside");

        var result = await Crawl(network);

        Assert.Equal(2, result.Nodes.Count);
        Assert.DoesNotContain("192.168.1.1", network.Contacted);
    }

    [Fact]
    public async Task CheckingOneSwitchFindsTheNewDeviceWithoutReadingKnownOnes()
    {
        var network = new FakeNetwork()
            .Device("10.0.0.1", "edge", Port(1, "up"), Port(7, "p7"), Lldp(1, "10.0.0.2", "p1"), [Fdb("10.0.0.2", 1), Fdb("10.0.0.9", 7)])
            .Device("10.0.0.2", "router", Port(1, "p1"), Lldp(1, "10.0.0.1", "up"), [Arp("10.0.0.9")]);
        var crawler = new NetworkCrawler(network, new() { AllowedNetworks = ["10.0.0.0/24"] }, 161, ["good"],
            known: new HashSet<IPAddress> { IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2") });
        await crawler.ReadAddressesAsync(IPAddress.Parse("10.0.0.2"), 161, "good", TestContext.Current.CancellationToken);

        var result = await crawler.RunAsync(IPAddress.Parse("10.0.0.1"), TestContext.Current.CancellationToken);

        // The edge switch knew only the hardware address; the router supplied the IP address.
        Assert.True(result.Nodes.Single(n => n.Address!.ToString() == "10.0.0.9").Silent);
        Assert.Contains(result.Links, l => l.FromPort == "p7" && l.To == "10.0.0.9");
        Assert.DoesNotContain("10.0.0.2", network.Contacted);
    }

    [Fact]
    public async Task DepthAndDeviceLimitsStopTheWalk()
    {
        FakeNetwork Chain() => new FakeNetwork()
            .Device("10.0.0.1", "a", Port(1, "p1"), Lldp(1, "10.0.0.2", "p1"))
            .Device("10.0.0.2", "b", Port(1, "p1"), Port(2, "p2"), Lldp(1, "10.0.0.1", "p1"), Lldp(2, "10.0.0.3", "p1"))
            .Device("10.0.0.3", "c", Port(1, "p1"), Lldp(1, "10.0.0.2", "p2"));

        var shallow = Chain();
        await Crawl(shallow, o => o.MaxDepth = 1);
        Assert.DoesNotContain("10.0.0.3", shallow.Contacted);

        var limited = await Crawl(Chain(), o => o.MaxDevices = 2);
        Assert.Equal(2, limited.Nodes.Count);
        Assert.Contains(limited.Warnings, w => w.Contains("maxDevices"));
    }

    [Fact]
    public async Task ServerWithoutPingStillDeliversWhatItFound()
    {
        var found = new DiscoveryResult([.. Enumerable.Range(1, 3).Select(i => new DiscoveredNode { Key = $"10.0.0.{i}", Address = IPAddress.Parse($"10.0.0.{i}"), Silent = true })], [], []);

        var pinged = await DiscoveryRunner.PingSilentAsync(found, new(), _ => throw new PingUnavailable("Not found."), TestContext.Current.CancellationToken);

        Assert.Empty(pinged);
        Assert.Contains("iputils", Assert.Single(found.Warnings));
    }
}
