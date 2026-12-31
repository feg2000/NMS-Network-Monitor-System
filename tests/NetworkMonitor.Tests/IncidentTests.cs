using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Monitoring;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Which alarms are raised for switch ports, and which are shown together as one incident.</summary>
public class IncidentTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly MetricDef Status = new()
    {
        Id = "status", Kind = MetricKind.State, Table = true,
        States = new() { [1] = new() { Name = "Up", Health = Health.Ok }, [2] = new() { Name = "Down", Health = Health.Critical } },
    };

    // a - b - c - a is a ring. The camera hangs on b, and the sensor behind c has no second way.
    private static NmsConfig Config() => new()
    {
        System = new(),
        Severities = [new() { Id = "critical", Rank = 2 }, new() { Id = "major", Rank = 1 }],
        Devices =
        [
            new() { Id = "a", Name = "A" }, new() { Id = "b", Name = "B", Parent = "a" }, new() { Id = "c", Name = "C", Parent = "b" },
            new() { Id = "camera", Name = "Camera", Parent = "b" }, new() { Id = "sensor", Name = "Sensor", Parent = "c" },
        ],
        Links =
        [
            new() { From = "a", FromPort = "p1", To = "b", ToPort = "p1" }, new() { From = "b", FromPort = "p2", To = "c", ToPort = "p1" },
            new() { From = "c", FromPort = "p2", To = "a", ToPort = "p2" }, new() { From = "b", FromPort = "p5", To = "camera" },
            new() { From = "c", FromPort = "p5", To = "sensor" },
        ],
        AlarmRules =
        [
            new() { Id = "gone", Metric = "reachable", When = Comparison.Equal, Value = 0, Severity = "critical" },
            new() { Id = "port", Metric = "status", When = Comparison.Equal, Value = 2, Severity = "major", SwitchPorts = true, Message = "{device} {instance}" },
            new() { Id = "hot", Metric = "temperature", Severity = "major" },
        ],
    };

    private static void See(AlarmEngine engine, NmsConfig config, string device, int second, params (string Port, int State)[] ports) =>
        engine.Observe(config.Devices.Single(d => d.Id == device), null,
            [new("status", Status, [.. ports.Select(p => new MetricValue("status", p.Port, p.State, T0))])], T0.AddSeconds(second));

    [Fact]
    public void EmptyPortsAreQuietButUsedOnesAreNot()
    {
        var (engine, config) = (new AlarmEngine(), Config());
        engine.Configure(config, T0);

        See(engine, config, "b", 0, ("p5", 2), ("p7", 1), ("p8", 2));
        Assert.Equal("Camera disconnected from B, port p5", Assert.Single(engine.Current()).Message);

        See(engine, config, "b", 1, ("p5", 1), ("p7", 2), ("p8", 2));   // nothing is known on p7, but it worked before
        Assert.Equal("B p7", Assert.Single(engine.Current(), a => a.ClearedAt is null).Message);
    }

    [Fact]
    public void RemovingTheDeviceEndsThePortAlarmAndTakingOverKeepsIt()
    {
        var (engine, config) = (new AlarmEngine(), Config());
        engine.Configure(config, T0);
        See(engine, config, "b", 0, ("p5", 1), ("p7", 1));
        See(engine, config, "b", 1, ("p5", 2), ("p7", 2));
        Assert.Equal(2, engine.Current().Count);

        var other = new AlarmEngine();
        other.Configure(config, T0);
        other.Restore(engine.Current());
        See(other, config, "b", 2, ("p5", 2), ("p7", 2));
        Assert.All(other.Current(), a => Assert.Null(a.ClearedAt));

        config.Links.RemoveAll(l => l.To == "camera");
        engine.Configure(config, T0);
        See(engine, config, "b", 2, ("p5", 2), ("p7", 2));
        Assert.Equal("p7", Assert.Single(engine.Current(), a => a.ClearedAt is null).Instance);
    }

    private static Alarm Gone(string device, int second = 0) => New("gone", device, "", "critical", second);
    private static Alarm Port(string device, string port, int second = 0) => New("port", device, port, "major", second);
    private static Alarm New(string rule, string device, string instance, string severity, int second) => new()
    {
        Key = $"{rule}|{device}|{instance}", Rule = rule, Device = device, Instance = instance, Severity = severity, Message = "", RaisedAt = T0.AddSeconds(second),
    };

    private static List<Alarm> Apply(params Alarm[] alarms)
    {
        var config = Config();
        return AlarmRelations.Apply(config, config.Devices.ToDictionary(d => d.Id), alarms, _ => false);
    }

    private static Alarm OnlyShown(List<Alarm> alarms)
    {
        var shown = Assert.Single(alarms, a => !a.Suppressed);
        Assert.All(alarms.Where(a => a.Suppressed), a => Assert.Equal(shown.Id, a.PartOf));
        return shown;
    }

    [Fact]
    public void AnUnpluggedDeviceShowsAsOnePortAlarmWithTheHigherSeverity()
    {
        var shown = OnlyShown(Apply(Port("b", "p5"), Gone("camera", 15)));
        Assert.Equal(("port", "critical"), (shown.Rule, shown.Severity));

        // Still one alarm once both are repaired and only wait to be acknowledged.
        OnlyShown(Apply(Port("b", "p5") with { ClearedAt = T0.AddMinutes(5) }, Gone("camera", 15) with { ClearedAt = T0.AddMinutes(6) }));
    }

    [Fact]
    public void AFailedSwitchShowsAsOneAlarmForTheSwitch() =>
        Assert.Equal("b", OnlyShown(Apply(Port("a", "p1"), Port("c", "p1", 1), Gone("camera", 9), Gone("b", 12))).Device);

    [Fact]
    public void ACutCableBetweenSwitchesIsReportedOnce() => OnlyShown(Apply(Port("a", "p1"), Port("b", "p1", 3)));

    [Fact]
    public void RealProblemsInARingAreNotHidden()
    {
        // c is below b in the tree, but the ring also connects it through a. If it fails too, that is a second problem.
        Assert.Equal(["b", "c"], Apply(Gone("b"), Gone("c", 5), Gone("sensor", 9)).Where(a => !a.Suppressed).Select(a => a.Device));

        // c still answers through a, so what it reports is real.
        Assert.Equal(["b", "c"], Apply(Gone("b"), New("hot", "c", "", "major", 20)).Where(a => !a.Suppressed).Select(a => a.Device));
    }

    [Fact]
    public void AlarmsStayVisibleWhileAnotherServerTakesOver()
    {
        var config = Config();
        var live = new LiveState();
        var alarm = Gone("camera");
        void Refresh(int second, params string[] nodes) =>
            live.RefreshAlarms(new(config, config.Devices.ToDictionary(d => d.Id)), nodes.ToHashSet(), T0.AddSeconds(second));

        live.SetAlarms("one", [alarm]);
        Refresh(0, "one", "two");
        Refresh(1, "two");   // the first server has crashed
        Assert.Equal(alarm.Id, Assert.Single(live.Alarms).Id);

        live.SetAlarms("two", [alarm]);
        Refresh(2, "two");
        Assert.Single(live.Alarms);
        live.SetAlarms("two", []);   // it really ended
        Refresh(3, "two");
        Assert.Empty(live.Alarms);

        // A crashed server's alarms are not passed on as if they were this server's own.
        live.SetAlarms("one", [alarm]);
        Refresh(3, "one", "two");
        Refresh(3, "two");
        Assert.Empty(live.OwnChanges(new(), "two").Alarms);
        live.HandOver([Gone("sensor")], T0.AddSeconds(3));
        Assert.Equal("sensor", Assert.Single(live.OwnChanges(new(), "two").Alarms).Device);
        Refresh(30, "two");

        // If nobody ever reports it, it does not stay for good.
        live.SetAlarms("one", [alarm]);
        Refresh(31, "one", "two");
        Refresh(32, "two");
        Refresh(60, "two");
        Assert.Empty(live.Alarms);
    }

    [Fact]
    public void UnrelatedAlarmsHoursApartStaySeparate() =>
        Assert.All(Apply(Port("b", "p5") with { ClearedAt = T0.AddMinutes(5) }, Gone("camera", 7200)), a => Assert.False(a.Suppressed));

    [Theory]
    [InlineData("Gi1/0/2", "GigabitEthernet1/0/2", true)]
    [InlineData("Te1/1/1", "TenGigabitEthernet1/1/1", true)]
    [InlineData("ge-0/0/3", "ge0/0/3", true)]
    [InlineData("Gi1/0/2", "Gi1/0/20", false)]
    [InlineData("Gi1/0/1", "Te1/0/1", false)]
    [InlineData("Port 3", "Port 3", true)]
    public void PortNamesAreComparedByMeaning(string a, string b, bool same) => Assert.Equal(same, PortNames.Same(a, b));
}
