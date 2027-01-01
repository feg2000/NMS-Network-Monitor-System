using NetworkMonitor.Core.Configuration;
using Xunit;

namespace NetworkMonitor.Tests;

public class ConfigLoaderTests
{
    private const string Base = """
        severities: [{ id: major, name: Major, rank: 3, color: "#F57C00" }]
        credentials: [{ id: c, community: public }]
        deviceTypes:
          - id: sw
            metrics: [{ id: load, oid: 1.3.6.1.2.1.1.3.0 }]
        """;

    private static ConfigResult Load(string extra) => ConfigLoader.Load([("base.yaml", Base), ("extra.yaml", extra)]);

    internal static string Root()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Directory.Build.props"))) folder = Path.GetDirectoryName(folder)!;
        return folder;
    }

    [Theory]
    [InlineData("config", 0)]
    [InlineData("config;samples/office", 1)]
    [InlineData("samples/airport", 14)]
    public void SampleConfigurationsAreValid(string folders, int devices)
    {
        var result = ConfigLoader.LoadFolder(string.Join(';', folders.Split(';').Select(f => Path.Combine(Root(), f))));

        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Equal(devices, result.Config.Devices.Count);
    }

    [Fact]
    public void RepeatExpandsPlaceholdersAndPorts()
    {
        var result = Load("""
            devices:
              - id: sw-{n:00}
                type: sw
                address: 10.0.0.{n}
                port: 1000
                credential: c
                attributes: { asset: "A{n:000}" }
                repeat: { from: 9, to: 10, portStep: 5 }
            """);

        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Equal(["sw-09", "sw-10"], result.Config.Devices.Select(d => d.Id));
        Assert.Equal("10.0.0.10", result.Config.Devices[1].Address);
        Assert.Equal(1005, result.Config.Devices[1].Port);
        Assert.Equal("A010", result.Config.Devices[1].Attributes["asset"]);
    }

    [Fact]
    public void AFailedServerIsAnAlarmUnlessTheFilesSayOtherwise()
    {
        var rule = Assert.Single(Load("notificationChannels: [{ id: popup, name: p, type: desktop }]").Config.EventRules);
        Assert.Equal((NmsEvent.ServerFailed, "major", "popup"), (rule.Event, rule.Severity, Assert.Single(rule.Notify)));
        Assert.False(Assert.Single(Load("eventRules: [{ id: mine, event: serverFailed, enabled: false, severity: major }]").Config.EventRules).Enabled);
    }

    [Theory]
    [InlineData("devices: [{ id: a, type: sw, address: x, credential: c, adress: y }]", "adress")]
    [InlineData("devices: [{ id: a, type: nope, address: x, credential: c }]", "Unknown device type 'nope'")]
    [InlineData("devices: [{ id: a, type: sw, address: x }]", "needs a credential")]
    [InlineData("""
        devices:
          - { id: a, type: sw, address: x, credential: c, parent: b }
          - { id: b, type: sw, address: x, credential: c, parent: a }
        """, "own ancestor")]
    [InlineData("alarmRules: [{ id: r, metric: load, when: above, value: 5, clearValue: 9, severity: major }]", "wrong side")]
    [InlineData("views: [{ id: v, widgets: [{ title: w, type: deviceOverview, tileMetrics: [nope] }] }]", "Unknown tile metric 'nope'")]
    public void MistakesAreReported(string yaml, string expected)
    {
        var result = Load(yaml);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Message.Contains(expected));
    }
}
