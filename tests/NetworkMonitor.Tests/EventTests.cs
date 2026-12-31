using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;
using Xunit;

namespace NetworkMonitor.Tests;

public class EventTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly MetricDef Status = new() { Id = "status", Name = "Port", Kind = MetricKind.State, States = new() { [1] = new() { Name = "Up" }, [2] = new() { Name = "Down" } } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AlarmRuleDef Flapping(int times = 3) => new()
    {
        Id = "r", Severity = "x", Message = "{instance}: {values}",
        Conditions = [new() { Metric = "status", When = Comparison.Equal, Value = 2, Times = times, WithinMinutes = 60 }],
    };

    private static List<MetricValue> Pattern(params (int Minute, int State)[] values) => [.. values.Select(v => new MetricValue("status", "p1", v.State, T0.AddMinutes(v.Minute)))];

    [Fact]
    public void CountingRaisesOnTheThirdTimeAndEndsWhenItCalmsDown()
    {
        var alarms = AlertReplay.Run(Flapping(), new() { Id = "d" }, null, _ => Status,
            Pattern((0, 1), (10, 2), (11, 1), (20, 2), (21, 1), (30, 2), (31, 1)), T0.AddHours(5));

        var alarm = Assert.Single(alarms);
        Assert.Equal((T0.AddMinutes(30), "p1: Port Down 3 times in 60 min"), (alarm.RaisedAt, alarm.Message));
        Assert.Equal(70, (alarm.ClearedAt!.Value - T0).TotalMinutes, 0.1);   // an hour after the first of the three

        // The same three spread over a longer time are no problem, and neither is one long outage.
        Assert.Empty(AlertReplay.Run(Flapping(), new() { Id = "d" }, null, _ => Status, Pattern((0, 1), (10, 2), (11, 1), (50, 2), (51, 1), (90, 2)), T0.AddHours(5)));
        Assert.Empty(AlertReplay.Run(Flapping(), new() { Id = "d" }, null, _ => Status, Pattern((0, 1), (10, 2), (15, 2), (20, 2)), T0.AddHours(5)));
    }

    [Fact]
    public void ADelayIsHonouredAlthoughOnlyChangesAreStored()
    {
        var rule = new AlarmRuleDef { Id = "r", Severity = "x", ForSeconds = 120, Metric = "status", When = Comparison.Equal, Value = 2 };
        var alarms = AlertReplay.Run(rule, new() { Id = "d" }, null, _ => Status, Pattern((0, 1), (10, 2), (11, 1), (20, 2), (30, 1)), T0.AddHours(1));
        Assert.Equal(T0.AddMinutes(22), Assert.Single(alarms).RaisedAt);
    }

    [Fact]
    public void CountingGoesOnAfterAnotherServerTakesOver()
    {
        var config = new NmsConfig { System = new(), Devices = [new() { Id = "d" }], AlarmRules = [Flapping()] };
        var engine = new AlarmEngine();
        engine.Configure(config, T0);
        Assert.Equal(60, engine.CountingNeeds().Minutes);
        engine.SeedCounts("d", Pattern((0, 1), (10, 2), (11, 1), (20, 2), (21, 1)));
        engine.Observe(config.Devices[0], null, [new("status", Status, [new("status", "p1", 1, T0)])], T0.AddMinutes(29));
        Assert.Empty(engine.Current());
        engine.Observe(config.Devices[0], null, [new("status", Status, [new("status", "p1", 2, T0)])], T0.AddMinutes(30));
        Assert.Single(engine.Current());
    }

    [Fact]
    public void ATrapAlertCanCountAndEndsWithItsAcknowledgement()
    {
        var device = new DeviceDef { Id = "d", Name = "Switch" };
        var engine = new AlarmEngine();
        engine.Configure(new() { System = new(), Devices = [device], TrapRules = [new() { Id = "t", Oid = "1.3.1", Severity = "x", Times = 3, WithinMinutes = 10, Message = "{device}: {text}" }] }, T0);
        void Send(int minute) => engine.Trap(device, null, "1.3.1", new Dictionary<string, string> { ["1.3.9"] = "Fan 2 failed" }, T0.AddMinutes(minute));

        Send(0); Send(1); Send(12);
        Assert.Empty(engine.Current());
        Send(13); Send(14);
        var alarm = Assert.Single(engine.Current());
        Assert.Equal("Switch: Fan 2 failed", alarm.Message);
        engine.Acknowledge("d", alarm.Id, "op", T0.AddMinutes(20));
        Assert.Empty(engine.Current());
    }

    private static readonly Dictionary<string, string> Port3 = new() { ["1.3.6.1.2.1.2.2.1.1.3"] = "3" };

    [Fact]
    public async Task AFloodOfTrapsBecomesOneLineAndCopiesAreIgnored()
    {
        await using var db = await postgres.CreateDatabase();
        var log = new EventLog(db, NullLogger<EventLog>.Instance);
        var now = DateTimeOffset.UtcNow;

        // Both servers receive the same trap.
        Assert.True(log.IsNew("d", "100", "1.3.6.1.6.3.1.1.5.3", Port3, now));
        Assert.False(log.IsNew("d", "100", "1.3.6.1.6.3.1.1.5.3", Port3, now));
        Assert.True(log.IsNew("d", "101", "1.3.6.1.6.3.1.1.5.3", Port3, now));

        for (var i = 0; i < 240; i++) log.AddTrap(new(), "d", "1.3.6.1.6.3.1.1.5.3", Port3, now.AddMilliseconds(i));
        for (var i = 0; i < 500; i++) log.AddTrap(new(), "d", $"1.3.7.{i}", new Dictionary<string, string>(), now);
        for (var i = 0; i < 50; i++) log.AddRejected(EventKind.Trap, "traps", "10.9.9.9", "no device has this address", now);
        await log.FlushAsync(Ct);
        await log.FinishAsync(Ct);

        var all = (await new EventStore(db).QueryAsync(new() { From = now.AddHours(-1), To = now.AddHours(1), Limit = 1000 }, [], Ct)).Items;
        Assert.Equal(240, Assert.Single(all, e => e.Text == "Link down, interface 3").Count);
        Assert.Equal(401, Assert.Single(all, e => e.Text == "Many different traps").Count);
        Assert.Equal(50, Assert.Single(all, e => e.Text.Contains("10.9.9.9")).Count);
        Assert.Equal(102, all.Count);
    }

    private static async Task Execute(NpgsqlDataSource db, string sql)
    {
        await using var command = db.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task HistoryCombinesSourcesAndCanBeFilteredSearchedAndPaged()
    {
        await using var db = await postgres.CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        var log = new EventLog(db, NullLogger<EventLog>.Instance);
        log.Add(new() { Time = now.AddMinutes(-50), Device = "d", Kind = EventKind.State, Source = "status", Instance = "ge3", Value = 2, Text = "Port ge3: Up \u2192 Down\0" });
        log.Add(new() { Time = now.AddMinutes(-40), Device = "other", Kind = EventKind.Connection, Value = 0, Text = "Disconnected" });
        await log.FlushAsync(Ct);
        await Execute(db, """
            insert into alarms (id, key, device, rule, instance, severity, message, channels, raised_at, cleared_at, acknowledged_at, acknowledged_by, is_open)
            values (gen_random_uuid(), 'k', 'd', 'r', '', 'major', '100% full', '{}', now() - interval '30 min', now() - interval '20 min', now() - interval '10 min', 'olivia', false);
            insert into audit (time, user_name, address, action, target) values
                (now() - interval '5 min', 'eve', '', 'device-settings', 'd'), (now() - interval '4 min', 'eve', '', 'login', '');
            insert into audit (time, user_name, address, action, target, detail) values (now() - interval '3 min', 'eve', '', 'alert-rule', 'user-1', '{"name": "Too hot"}')
            """);

        var store = new EventStore(db);
        async Task<string> Kinds(EventQuery q, params string[] found) =>
            string.Join(' ', (await store.QueryAsync(q with { From = now.AddHours(-1), To = now.AddHours(1) }, found, Ct)).Items.Select(e => e.Kind));

        Assert.Equal("Change AlarmAcknowledged AlarmCleared AlarmRaised State", await Kinds(new() { Device = "d" }));
        Assert.Equal("Change Change AlarmAcknowledged AlarmCleared AlarmRaised Connection State", await Kinds(new()));   // no sign-ins
        Assert.Equal("Connection State", await Kinds(new() { Kinds = [EventKind.State, EventKind.Connection] }));
        Assert.Equal("AlarmRaised", await Kinds(new() { Kinds = [EventKind.AlarmRaised], Search = "100%" }));
        Assert.Equal("", await Kinds(new() { Search = "1_0" }));   // not a wildcard
        Assert.Equal("Alert saved: Too hot", Assert.Single((await store.QueryAsync(new() { From = now.AddHours(-1), To = now, Search = "too hot" }, [], Ct)).Items).Text);
        Assert.Equal("Connection", await Kinds(new() { Search = "name of the other" }, "other"));
        Assert.Equal("AlarmCleared AlarmRaised", await Kinds(new() { Device = "d", Offset = 2, Limit = 2 }));
        Assert.True((await store.QueryAsync(new() { From = now.AddHours(-1), To = now, Limit = 2 }, [], Ct)).More);
    }

    [Fact]
    public async Task AnAlertCanBeTestedOnStoredReadings()
    {
        await using var db = await postgres.CreateDatabase();
        var now = DateTimeOffset.UtcNow;
        await new HistoryStore(db).WriteAsync([.. new[] { 1, 2, 1, 2, 1, 2, 1 }.Select((state, i) =>
            new Reading(new("d", "status", "p1"), now.AddHours(-3).AddMinutes(i * 5), state))], Ct);
        var log = new EventLog(db, NullLogger<EventLog>.Instance);
        log.Add(new() { Time = now.AddHours(-2), Device = "d", Kind = EventKind.Connection, Source = "reachable", Value = 0, Text = "" });
        log.Add(new() { Time = now.AddHours(-1), Device = "d", Kind = EventKind.Connection, Source = "reachable", Value = 1, Text = "" });
        await log.FlushAsync(Ct);

        var current = new ActiveConfig(new() { System = new(), Devices = [new() { Id = "d", Type = "t" }, new() { Id = "quiet", Type = "t" }], DeviceTypes = [new() { Id = "t", Metrics = [Status] }] }, new(), "", "");
        Task<AlertTestResult> Test(AlarmRuleDef rule) => new AlertTester(db).RunAsync(rule, 14, current, _ => "t", Ct);

        Assert.Equal(3, (await Test(new() { Id = "x", Severity = "x", Metric = "status", When = Comparison.Equal, Value = 2 })).Count);
        var counted = await Test(Flapping());
        Assert.Equal((1, 2), (counted.Count, counted.Devices));
        Assert.Equal(0, (await Test(Flapping(4))).Count);
        var gone = Assert.Single((await Test(new() { Id = "x", Severity = "x", Metric = "reachable", When = Comparison.Equal, Value = 0 })).Firings);
        Assert.Equal(60, (gone.To!.Value - gone.From).TotalMinutes, 0.1);
    }

    [Theory]
    [InlineData("<189>29: *Mar  1 18:46:11.123: %LINK-3-UPDOWN: Interface Gi0/1, changed state to down", 5, "LINK-3-UPDOWN", "%LINK-3-UPDOWN: Interface Gi0/1, changed state to down")]
    [InlineData("<34>Oct 11 22:14:15 mymachine su[230]: 'su root' failed on /dev/pts/8", 2, "su", "su: 'su root' failed on /dev/pts/8")]
    [InlineData("<165>1 2026-10-11T22:14:15.003Z host.example.com evntslog - ID47 [a@32473 i=\"3\" s=\"x] y\"][b@1 q=\"1\"] An event", 5, "evntslog", "evntslog: An event")]
    [InlineData("<11>1 - - - - - - \uFEFFOnly text", 3, "", "Only text")]
    [InlineData("<30>2026-10-11T22:14:15+01:00 ap1 hostapd: station joined\n", 6, "hostapd", "hostapd: station joined")]
    [InlineData("<4>kernel: disk full", 4, "kernel", "kernel: disk full")]
    [InlineData("no priority at all", 5, "", "no priority at all")]
    [InlineData("<999>odd", 5, "", "<999>odd")]
    public void LogMessagesOfDifferentStylesAreUnderstood(string sent, int level, string program, string text)
    {
        var line = LogText.Parse(System.Text.Encoding.UTF8.GetBytes(sent))!;
        Assert.Equal((level, program, text), (line.Level, line.Program, line.Text));
    }

    [Fact]
    public void AnEmptyLogMessageIsIgnoredAndALongOneIsCut()
    {
        Assert.Null(LogText.Parse("<13>\0\r\n"u8));
        Assert.Equal(LogText.MaxLength, LogText.Parse(System.Text.Encoding.UTF8.GetBytes("<13>" + new string('x', 9000)))!.Text.Length);
    }

    [Fact]
    public async Task LogCopiesAreIgnoredButRepetitionsAreCountedAndFloodsLimited()
    {
        await using var db = await postgres.CreateDatabase();
        var log = new EventLog(db, NullLogger<EventLog>.Instance);
        var now = DateTimeOffset.UtcNow;

        // Two servers each receive the same line twice, so it was sent twice.
        Assert.Equal([true, true, false, false], new[] { "a", "a", "b", "b" }.Select(via => log.IsNewLog("d", "x", via, now)));
        Assert.True(log.IsNewLog("d", "x", "b", now));

        for (var i = 0; i < 3; i++) log.AddLog("d", 4, 1, "p", "p: the same", 20, now);
        for (var i = 0; i < 50; i++) log.AddLog("d", 4, 1, "p", $"p: number {i}", 20, now);
        log.AddTrap(new(), "d", "1.3.6.1.6.3.1.1.5.3", Port3, now);   // has its own limit
        await log.FlushAsync(Ct);
        await log.FinishAsync(Ct);
        var store = new EventStore(db);
        var all = (await store.QueryAsync(new() { From = now.AddHours(-1), To = now.AddHours(1) }, [], Ct)).Items;
        Assert.Equal(3, Assert.Single(all, e => e.Text == "p: the same").Count);
        Assert.Equal(31, Assert.Single(all, e => e is { Text: "Many more log messages", Kind: EventKind.Log, Device: "d" }).Count);
        Assert.Single(all, e => e.Kind == EventKind.Trap);

        // The test on past data finds log messages for a combined alert.
        var rule = new PatternRuleDef { Steps = [new() { Device = "d", LogText = "NUMBER 7" }, new() { Device = "d", Oid = "1.3.6.1.6.3.1.1.5.3" }] };
        var (_, seen) = await new AlertTester(db).ReadStepsAsync(rule, now.AddMinutes(-5), Ct);
        Assert.Single(PatternEvaluator.Replay(rule, [], seen, now.AddMinutes(1)));

        await Execute(db, "update events set time = time - interval '40 days'");
        Assert.Equal(21, await store.DropExpiredAsync(90, 30, Ct));   // the trap stays longer
    }

    [Fact]
    public void ALogMessageRaisesAnAlarmThatEndsWhenAcknowledged()
    {
        var engine = new AlarmEngine();
        var device = new DeviceDef { Id = "d", Name = "Router" };
        engine.Configure(new() { System = new(), Devices = [device], TrapRules = [new() { Id = "r", Name = "Login", LogText = "login failed", Severity = "x", Times = 2, WithinMinutes = 5, Message = "{device}: {text}" }] }, DateTimeOffset.UtcNow);
        engine.Log(device, null, "%SEC-4: Login Failed for root", DateTimeOffset.UtcNow);
        engine.Log(device, null, "something else", DateTimeOffset.UtcNow);
        engine.Trap(device, null, "", new Dictionary<string, string>(), DateTimeOffset.UtcNow);
        Assert.Empty(engine.Current());
        engine.Log(device, null, "%SEC-4: Login Failed for root", DateTimeOffset.UtcNow);
        var alarm = Assert.Single(engine.Current());
        Assert.Equal("Router: %SEC-4: Login Failed for root", alarm.Message);
        engine.Acknowledge("d", alarm.Id, "me", DateTimeOffset.UtcNow);
        Assert.Empty(engine.Current());
    }
}
