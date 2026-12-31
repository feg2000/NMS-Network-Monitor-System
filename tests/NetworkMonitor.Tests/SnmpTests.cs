using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Server.Monitoring;
using NetworkMonitor.Server.Snmp;
using NetworkMonitor.Server.Storage;
using NetworkMonitor.Simulator;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Real SNMP over UDP between the server's client and the simulated airport.</summary>
public sealed class SnmpTests : IAsyncLifetime
{
    private const int Port = 21161;
    private static readonly CredentialDef V2 = new() { Id = "v2", Community = "public" };
    private static readonly CredentialDef V3 = new()
    {
        Id = "v3", Version = SnmpVersion.V3, User = "nms", Auth = SnmpAuth.Sha256, AuthPassphrase = "simulator-auth",
        Privacy = SnmpPrivacy.Aes128, PrivacyPassphrase = "simulator-privacy",
    };

    private SimulatedNetwork _network = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        var scenario = Scenario.Load(Path.Combine(AppContext.BaseDirectory, "network.yaml"));
        scenario.SnmpPort = Port;
        scenario.TrapTargets.Clear();
        _network = new(scenario);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _network.DisposeAsync();

    private static SnmpSession Session(string address, CredentialDef credential) =>
        new(new(IPAddress.Parse(address), Port), new(credential), TimeSpan.FromSeconds(1), retries: 1);

    [Fact]
    public async Task ReadsTheSameDataOverVersion2AndVersion3()
    {
        foreach (var (address, credential, name) in new[] { ("127.0.1.1", V2, "sw-01"), ("127.0.1.4", V3, "sw-04") })
        {
            var session = Session(address, credential);
            Assert.Equal(name, (await session.IdentifyAsync(Ct)).SysName);
            var ports = await session.WalkAsync("1.3.6.1.2.1.31.1.1.1.1", Ct);
            Assert.Equal(["ge1", "ge2", "ge3", "ge4", "ge5", "ge6", "ge7", "ge8"], ports.Select(p => SnmpSession.Row(p).Text));
            Assert.Single(await session.GetAsync(["1.3.6.1.2.1.1.3.0", "1.3.6.1.9.9.9.0"], Ct));
        }
    }

    [Fact]
    public async Task WrongCredentialsAndSilentDevicesFailWithoutHanging()
    {
        var wrong = new CredentialDef
        {
            Id = "x", Version = SnmpVersion.V3, User = "nms", Auth = SnmpAuth.Sha256, AuthPassphrase = "not the passphrase",
            Privacy = SnmpPrivacy.Aes128, PrivacyPassphrase = "simulator-privacy",
        };
        await Assert.ThrowsAsync<SnmpFailure>(() => Session("127.0.1.4", wrong).IdentifyAsync(Ct));
        _network.SetOffline("sw-01", true);
        await Assert.ThrowsAsync<SnmpFailure>(() => Session("127.0.1.1", V2).IdentifyAsync(Ct));
    }

    [Fact]
    public async Task OnlyGenuineTrapsAreAccepted()
    {
        var config = new NmsConfig
        {
            System = new(), Credentials = [V2, V3],
            Devices = [new() { Id = "a", Address = "10.0.0.1", Credential = "v2" }, new() { Id = "b", Address = "10.0.0.2", Credential = "v3" }],
        };
        var active = new ActiveConfig(config, new(), "", "");
        var linkDown = new ObjectIdentifier("1.3.6.1.6.3.1.1.5.3");
        List<Variable> port = [new(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.1.3"), new Integer32(3))];
        string? Read(byte[] data, string from) => TrapReceiver.Read(active, data, data.Length, IPAddress.Parse(from))?.Oid;

        byte[] V2Trap(string community) => new TrapV2Message(1, VersionCode.V2, new OctetString(community), linkDown, 1, port).ToBytes();
        Assert.Equal("1.3.6.1.6.3.1.1.5.3", Read(V2Trap("public"), "10.0.0.1"));
        Assert.Null(Read(V2Trap("wrong"), "10.0.0.1"));
        Assert.Null(Read(V2Trap("public"), "10.0.0.9"));
        Assert.Null(Read(V2Trap("public"), "10.0.0.2"));   // this device must use version 3

        var genuine = await CaptureV3Trap(linkDown, port);
        Assert.Equal("1.3.6.1.6.3.1.1.5.3", Read(genuine, "10.0.0.2"));
        genuine[^3] ^= 1;
        Assert.Null(Read(genuine, "10.0.0.2"));
    }

    /// <summary>The sender first asks for the receiver's engine id, which the simulated version 3 switch answers here.</summary>
    private static async Task<byte[]> CaptureV3Trap(ObjectIdentifier oid, List<Variable> variables)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sending = Messenger.SendTrapV2V3Async((IPEndPoint)receiver.Client.LocalEndPoint!, V3.User!, new SnmpAccess(V3).Privacy, oid, 1, variables, "");
        var question = await receiver.ReceiveAsync(Ct);
        await relay.SendAsync(question.Buffer, new IPEndPoint(IPAddress.Parse("127.0.1.4"), Port), Ct);
        await receiver.SendAsync((await relay.ReceiveAsync(Ct)).Buffer, question.RemoteEndPoint, Ct);
        var trap = await receiver.ReceiveAsync(Ct);
        await sending;
        return trap.Buffer;
    }

    [Fact]
    public void WeakerProtectionThanConfiguredIsNotTrusted()
    {
        var plain = new SnmpAccess(new() { Id = "plain", Version = SnmpVersion.V3, User = "nms" });
        var bytes = Messenger.GetNextDiscovery(SnmpType.GetRequestPdu).ToBytes();
        var message = MessageFactory.ParseMessages(bytes, 0, bytes.Length, plain.Users)[0];
        Assert.True(plain.Trusts(message));
        Assert.False(new SnmpAccess(V3).Trusts(message));
    }

    [Fact]
    public async Task ATrapMakesTheNextPollHappenAtOnce()
    {
        var config = new NmsConfig
        {
            System = new(), Credentials = [V2], DeviceTypes = [new() { Id = "t", Metrics = [new() { Id = "up", Oid = "1.3.6.1.2.1.1.3.0" }] }],
            Devices = [new() { Id = "d", Type = "t", Address = "127.0.1.1", Port = Port, Credential = "v2", IntervalSeconds = 2 }],
        };
        var active = new ActiveConfig(config, new(), "", "");
        var polls = new System.Threading.Channels.BoundedChannelOptions(100);
        var results = System.Threading.Channels.Channel.CreateBounded<PollResult>(polls);
        using var gate = new SemaphoreSlim(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        async Task NextPoll() { while ((await results.Reader.ReadAsync(Ct)).Status.Connected != true) { } }

        // The first poll comes within one interval. A long interval afterwards leaves only the wake-up.
        var worker = new DeviceWorker(config.Devices[0], active, new(), gate, r => results.Writer.TryWrite(r), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var running = worker.RunAsync(stop.Token);
        await NextPoll();
        config.Devices[0].IntervalSeconds = 600;
        await NextPoll();
        worker.PollNow();
        await NextPoll().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task DiscoveryWalksTheWholeAirportFromOneSwitch()
    {
        var access = new Dictionary<string, SnmpAccess> { ["v2"] = new(V2), ["v3"] = new(V3) };
        var options = new DiscoveryConfig { AllowedNetworks = ["127.0.0.0/8"] };
        var crawler = new NetworkCrawler(new SnmpReader(id => access[id], TimeSpan.FromSeconds(1)), options, Port, ["v2", "v3"]);

        var result = await crawler.RunAsync(IPAddress.Parse("127.0.1.1"), Ct);

        Assert.Equal(11, result.Nodes.Count);
        Assert.Equal(11, result.Links.Count);
        Assert.Equal("v3", result.Nodes.Single(n => n.Name == "sw-04").Credential);
        Assert.Contains(result.Nodes, n => n.Name == "ups-03" && n.Identity is not null);
        var camera = result.Nodes.Single(n => n.Address!.ToString() == "127.0.5.1");
        Assert.Null(camera.Identity);
        Assert.Equal("127.0.1.4", camera.Parent);
    }
}
