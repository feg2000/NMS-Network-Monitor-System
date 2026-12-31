using System.Net;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Server.Snmp;
using NetworkMonitor.Simulator;
using Xunit;

namespace NetworkMonitor.Tests;

public class OfficeTests
{
    /// <summary>What a new customer does first: give one switch and discover the rest, with the standard types.</summary>
    [Fact]
    public async Task OneSwitchIsEnoughToFindAndRecogniseAnOffice()
    {
        var root = ConfigLoaderTests.Root();
        var config = ConfigLoader.LoadFolder($"{Path.Combine(root, "config")};{Path.Combine(root, "samples", "office")}").Config;
        var scenario = Scenario.Load(Path.Combine(root, "samples", "simulated", "office.yaml"));
        scenario.SnmpPort = 26161;
        scenario.TrapTargets.Clear();
        await using var network = new SimulatedNetwork(scenario);
        var access = config.Credentials.ToDictionary(c => c.Id, c => new SnmpAccess(c));
        var crawler = new NetworkCrawler(new SnmpReader(id => access[id], TimeSpan.FromSeconds(1)), config.System!.Discovery, 26161, config.System.Discovery.Credentials);

        var result = await crawler.RunAsync(IPAddress.Parse("127.0.10.1"), TestContext.Current.CancellationToken);

        string? Type(string name) => DeviceRules.Identify(config.DeviceTypes, result.Nodes.Single(n => n.Name == name).Identity!)?.Id;
        Assert.Equal(("switch", "switch", "switch"), (Type("main-switch"), Type("floor-1-switch"), Type("floor-2-switch")));
        Assert.Equal(("router", "access-point", "access-point"), (Type("internet-router"), Type("access-point-1"), Type("access-point-2")));
        Assert.Equal(("server", "ups", "printer"), (Type("file-server"), Type("ups-server-room"), Type("printer-floor-1")));
        Assert.True(result.Nodes.Single(n => n.Address!.ToString() == "127.0.14.1").Silent);
        Assert.Equal((10, 10), (result.Nodes.Count, result.Links.Count));
    }

    [Theory]
    [InlineData("Cisco IOS Software, Catalyst L3 Switch Software (CAT9K_IOSXE), Version 17.9.4", "1.3.6.1.4.1.9.1.2494", "switch")]
    [InlineData("HP J9773A 2530-24G-PoEP Switch, revision YA.16.10", "1.3.6.1.4.1.11.2.3.7.11.140", "switch")]
    [InlineData("RouterOS RB4011iGS+", "1.3.6.1.4.1.14988.1", "router")]
    [InlineData("FGT_60F", "1.3.6.1.4.1.12356.101.1.640", "router")]
    [InlineData("Linux nas 5.15.0-91-generic #101-Ubuntu SMP x86_64", "1.3.6.1.4.1.8072.3.2.10", "server")]
    [InlineData("Hardware: Intel64 Family 6 - Software: Windows Version 10.0", "1.3.6.1.4.1.311.1.1.3.1.2", "server")]
    [InlineData("APC Web/SNMP Management Card (MB:v4.1.0)", "1.3.6.1.4.1.318.1.3.27", "ups")]
    [InlineData("HP ETHERNET MULTI-ENVIRONMENT,ROM none,JETDIRECT,JD149", "1.3.6.1.4.1.11.2.3.9.1", "printer")]
    public void CommonEquipmentIsRecognised(string description, string objectId, string type)
    {
        var config = ConfigLoader.LoadFolder(Path.Combine(ConfigLoaderTests.Root(), "config")).Config;
        Assert.Equal(type, DeviceRules.Identify(config.DeviceTypes, new(objectId, description, null))?.Id);
    }
}
