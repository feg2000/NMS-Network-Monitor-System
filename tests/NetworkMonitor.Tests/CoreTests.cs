using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using Xunit;

namespace NetworkMonitor.Tests;

public class CoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static (AlarmEngine Engine, DeviceDef Child) Engine(AlarmRuleDef rule)
    {
        var child = new DeviceDef { Id = "radio", Name = "Radio", Parent = "switch" };
        var config = new NmsConfig
        {
            System = new(),
            Devices = [new() { Id = "switch" }, child],
            AlarmRules = [rule],
            TrapRules =
            [
                new() { Id = "down", Oid = "1.3.1", InstanceOid = "1.3.9", Severity = "major" },
                new() { Id = "up", Oid = "1.3.2", InstanceOid = "1.3.9", Clears = "down" },
            ],
        };
        var engine = new AlarmEngine();
        engine.Configure(config, T0);
        return (engine, child);
    }

    private static List<Alarm> Alarms(AlarmEngine e) => e.Current();

    [Fact]
    public void AlarmWaitsForDelayAndClearsOnlyPastTheClearValue()
    {
        var (engine, device) = Engine(new()
        {
            Id = "weak", Metric = "signal", When = Comparison.Below, Value = -78, ClearValue = -74,
            ForSeconds = 5, Severity = "minor", Message = "{device} {instance} {value} {unit}",
        });
        var metric = new MetricDef { Id = "signal", Unit = "dBm" };
        void See(double value, int second) =>
            engine.Observe(device, "radio", [new("signal", metric, [new("signal", "a", value, T0)])], T0.AddSeconds(second));

        See(-80, 0);
        See(-80, 4);
        Assert.Empty(Alarms(engine));
        See(-80, 5);
        Assert.Equal("Radio a -80.0 dBm", Assert.Single(Alarms(engine)).Message);
        See(-76, 6);
        Assert.Null(Assert.Single(Alarms(engine)).ClearedAt);
        See(-73, 7);
        Assert.NotNull(Assert.Single(Alarms(engine)).ClearedAt);
        Assert.True(engine.Acknowledge("radio", Alarms(engine)[0].Id, "op", T0.AddSeconds(8)));
        Assert.Empty(Alarms(engine));
    }

    [Fact]
    public void AlarmClearsWhenItsRowDisappears()
    {
        var (engine, device) = Engine(new() { Id = "r", Metric = "m", When = Comparison.Equal, Value = 1, Severity = "minor" });
        engine.Observe(device, null, [new("m", null, [new("m", "x", 1, T0)])], T0);
        Assert.Null(Assert.Single(Alarms(engine)).ClearedAt);
        engine.Observe(device, null, [new("m", null, [])], T0.AddSeconds(1));
        Assert.NotNull(Assert.Single(Alarms(engine)).ClearedAt);
    }

    [Fact]
    public void ClearingTrapOnlyClearsTheSameInstance()
    {
        var (engine, device) = Engine(new() { Id = "r", Metric = "m", Severity = "minor" });
        engine.Trap(device, null, "1.3.1", new Dictionary<string, string> { ["1.3.9.3"] = "3" }, T0);
        engine.Trap(device, null, "1.3.2", new Dictionary<string, string> { ["1.3.9.4"] = "4" }, T0);
        Assert.Null(Assert.Single(Alarms(engine)).ClearedAt);
        engine.Trap(device, null, "1.3.2", new Dictionary<string, string> { ["1.3.9.3"] = "3" }, T0);
        Assert.NotNull(Assert.Single(Alarms(engine)).ClearedAt);
    }

    [Fact]
    public void AcknowledgingAnOldOccurrenceLeavesTheNewOneOpen()
    {
        var (engine, device) = Engine(new() { Id = "r", Metric = "m", When = Comparison.Equal, Value = 1, Severity = "minor" });
        void See(double value, int second) => engine.Observe(device, null, [new("m", null, [new("m", "", value, T0)])], T0.AddSeconds(second));

        See(1, 0);
        var first = Assert.Single(Alarms(engine)).Id;
        See(0, 1);
        See(1, 2);
        Assert.False(engine.Acknowledge("radio", first, "op", T0.AddSeconds(3)));
        Assert.Null(Assert.Single(Alarms(engine)).AcknowledgedAt);
    }

    [Fact]
    public void AnEventAlarmEndsWhenItIsAcknowledged()
    {
        var engine = new AlarmEngine();
        engine.Configure(new() { System = new(), Devices = [new() { Id = "d" }], EventRules = [new() { Id = "new", Severity = "x" }] }, T0);
        var alarm = new Alarm { Key = "new|d|", Rule = "new", Device = "d", Severity = "x", Message = "", RaisedAt = T0 };
        engine.Restore([alarm]);
        Alarm? last = null;
        engine.Changed += (a, _) => last = a;

        Assert.True(engine.Acknowledge("d", alarm.Id, "op", T0.AddMinutes(1)));
        Assert.NotNull(last?.ClearedAt);
        Assert.Empty(engine.Current());
    }

    [Fact]
    public void AnAlarmAboutAServerEndsWhenItIsBackAndNotWhenItIsAcknowledged()
    {
        var engine = new AlarmEngine();
        NmsConfig config = new() { System = new(), EventRules = [new() { Id = "s", Event = NmsEvent.ServerFailed, Severity = "x", Notify = ["mail"] }] };
        engine.Configure(config, T0);
        engine.SetServer("nms-b", hasFailed: true, T0);
        engine.SetServer("nms-b", hasFailed: true, T0.AddSeconds(2));
        engine.Configure(config, T0);   // it is not a device, but that must not end its alarm
        var alarm = Assert.Single(engine.Current());
        Assert.Equal(("server:nms-b", "Server nms-b is not responding", "mail"), (alarm.Device, alarm.Message, Assert.Single(alarm.Channels)));

        Assert.True(engine.Acknowledge(alarm.Device, alarm.Id, "op", T0.AddMinutes(1)));
        Assert.Null(Assert.Single(engine.Current()).ClearedAt);
        engine.SetServer("nms-b", hasFailed: false, T0.AddMinutes(2));
        Assert.Empty(engine.Current());
    }

    [Fact]
    public void TakingOverADeviceDoesNotRaiseItsOpenAlarmAgain()
    {
        AlarmRuleDef rule = new() { Id = "r", Metric = "m", When = Comparison.Equal, Value = 1, Severity = "minor" };
        MetricReading[] bad = [new("m", null, [new("m", "", 1, T0)])];
        var (first, device) = Engine(rule);
        first.Observe(device, null, bad, T0);
        var alarm = Assert.Single(Alarms(first));

        var (second, _) = Engine(rule);
        var events = 0;
        second.Changed += (_, _) => events++;
        second.Restore([alarm]);
        second.Observe(device, null, bad, T0.AddSeconds(5));
        Assert.Equal(0, events);
        Assert.Equal(alarm.Id, Assert.Single(Alarms(second)).Id);

        first.Release(["radio"]);
        Assert.Empty(Alarms(first));
    }

    [Fact]
    public void MostSpecificIdentityRuleWins()
    {
        DeviceTypeDef[] types =
        [
            new() { Id = "vendor", Identify = [new() { SysObjectId = "1.3.6.1.4.1.9" }] },
            new() { Id = "radio", Identify = [new() { SysObjectId = "1.3.6.1.4.1.9.1.5" }] },
            new() { Id = "ups", Identify = [new() { SysDescr = "\\bups\\b" }] },
        ];
        string? Type(string oid, string descr) => DeviceRules.Identify(types, new(oid, descr, null))?.Id;

        Assert.Equal("radio", Type("1.3.6.1.4.1.9.1.5.2", "x"));
        Assert.Equal("vendor", Type("1.3.6.1.4.1.9.1.55", "x"));
        Assert.Equal("ups", Type("1.3.6.1.4.1.99", "Smart UPS 3000"));
        Assert.Null(Type("1.3.6.1.4.1.99", "groups"));
    }

    [Fact]
    public void OpenMetricsRoundTripsLabelsAndIgnoresTimestamps()
    {
        var text = OpenMetricsText.Write([new("m", new() { ["a"] = "x\"y\\z\n}, b=1" }, -1.5)]);
        var sample = Assert.Single(OpenMetricsText.Parse(text));
        Assert.Equal("x\"y\\z\n}, b=1", sample.Labels["a"]);
        Assert.Equal(-1.5, sample.Value);

        Assert.Equal(7, Assert.Single(OpenMetricsText.Parse("m{} 7 1700000000 # {t=\"1\"} 2\n# EOF\n")).Value);
        Assert.Throws<FormatException>(() => OpenMetricsText.Parse("m{a=\"1\" 7"));
    }

    [Fact]
    public void AllConditionsMustHoldTogetherForTheWholeDelay()
    {
        var (engine, device) = Engine(new()
        {
            Id = "r", Severity = "major", ForSeconds = 10, Message = "{values}",
            Conditions = [new() { Metric = "speed", When = Comparison.Equal, Value = 0 }, new() { Metric = "doors", When = Comparison.Equal, Value = 1 }],
        });
        var speed = new MetricDef { Id = "speed", Name = "Speed", Unit = "km/h" };
        var doors = new MetricDef { Id = "doors", Name = "Doors", Kind = MetricKind.State, States = new() { [1] = new() { Name = "Open" } } };
        void See(double s, double d, int second) => engine.Observe(device, null,
            [new("speed", speed, [new("speed", "", s, T0)]), new("doors", doors, [new("doors", "", d, T0)])], T0.AddSeconds(second));

        See(0, 1, 0);
        See(0, 0, 5);
        See(0, 1, 6);
        See(0, 1, 12);
        Assert.Empty(Alarms(engine));
        See(0, 1, 16);
        Assert.Equal("Speed 0.0 km/h, Doors Open", Assert.Single(Alarms(engine)).Message);
        See(5, 1, 17);
        Assert.NotNull(Assert.Single(Alarms(engine)).ClearedAt);
    }

    [Fact]
    public void AllPairsUpRowsWhileAnyRaisesOneAlarmPerDevice()
    {
        List<AlarmConditionDef> conditions = [new() { Metric = "a", Value = 0 }, new() { Metric = "b", Value = 0 }];
        MetricReading[] readings =
        [
            new("a", null, [new("a", "p1", 1, T0), new("a", "p2", 1, T0)]),
            new("b", null, [new("b", "p1", 0, T0), new("b", "p2", 1, T0)]),
        ];

        var (all, device) = Engine(new() { Id = "r", Severity = "x", Conditions = conditions });
        all.Observe(device, null, readings, T0);
        Assert.Equal("p2", Assert.Single(Alarms(all)).Instance);

        var (any, _) = Engine(new() { Id = "r", Severity = "x", Conditions = conditions, Combine = Combine.Any });
        any.Observe(device, null, readings, T0);
        Assert.Equal("", Assert.Single(Alarms(any)).Instance);
    }

    [Fact]
    public void AppEditsAreAppliedOverTheFilesAndKeepOnlyDifferences()
    {
        const string yaml = """
            severities: [{ id: major }]
            credentials: [{ id: c, community: public }]
            sites: [{ id: s }]
            deviceTypes: [{ id: t, metrics: [{ id: m, oid: 1.3.1 }] }]
            devices: [{ id: d, name: Old, type: t, site: s, address: 10.0.0.1, credential: c }]
            """;
        var original = ConfigLoader.Load([("a", yaml)]).Config.Devices[0];
        var change = ManagedConfig.Difference(original,
            new() { Name = "New", Address = "10.0.0.1", Site = "", Enabled = true, Tags = [] });
        Assert.Null(change.Address);

        var result = ConfigLoader.Load([("a", yaml)], new()
        {
            DeviceSettings = { ["d"] = change },
            Devices = { ["cam"] = new() { Id = "cam", Type = ConfigValidator.UnmanagedType } },
            Links = { ["1"] = new() { From = "d", To = "cam" }, ["2"] = new() { From = "d", To = "deleted" } },
        });

        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Equal(("New", null), (result.Config.Devices[0].Name, result.Config.Devices[0].Site));
        Assert.Equal("Old", result.Config.BaseDevices["d"].Name);
        Assert.Equal("cam", Assert.Single(result.Config.Links).To);
    }

    [Fact]
    public void NotificationRulesAddToTheAlarmRulesOwnChannels()
    {
        var config = new NmsConfig
        {
            NotificationRules =
            [
                new() { Id = "1", Severities = ["critical"], Channels = ["email"] },
                new() { Id = "2", On = [AlarmEvent.Cleared], Channels = ["hook"] },
            ],
        };
        List<string> Route(string severity, AlarmEvent e) => NotificationRouter.Channels(config,
            new() { Key = "k", Rule = "r", Device = "d", Severity = severity, Message = "" }, new() { Id = "d" }, null, ["popup"], e);

        Assert.Equal(["popup", "email"], Route("critical", AlarmEvent.Raised));
        Assert.Equal(["popup"], Route("minor", AlarmEvent.Raised));
        Assert.Equal(["popup", "hook"], Route("minor", AlarmEvent.Cleared));
    }
}
