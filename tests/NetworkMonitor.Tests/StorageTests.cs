using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Monitoring;
using NetworkMonitor.Server.Storage;
using Xunit;

namespace NetworkMonitor.Tests;

public class StorageTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ClusterMembership Node(NpgsqlDataSource db, string id, double lease = 30) =>
        new(db, () => new(id, $"http://{id}", "1", "hash"), new() { Shards = 9, LeaseSeconds = lease });

    private static async Task<T?> Scalar<T>(NpgsqlDataSource db, string sql)
    {
        await using var command = db.CreateCommand(sql);
        return (T?)await command.ExecuteScalarAsync(Ct);
    }

    private static Alarm NewAlarm(string device = "d") => new()
    {
        Key = $"r|{device}|", Rule = "r", Device = device, Severity = "major", Message = "m",
        RaisedAt = DateTimeOffset.UtcNow, Channels = ["popup", "email"],
    };

    [Fact]
    public async Task MigrationsCanRunFromSeveralServersAtOnce()
    {
        await using var db = await postgres.CreateDatabase();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Migrations.ApplyAsync(db, Ct)));
        Assert.Equal(7, await Scalar<long>(db, "select count(*) from schema_versions"));
    }

    [Fact]
    public async Task ADatabaseFromBeforeTheProductWasRenamedStillWorks()
    {
        await using var db = await postgres.CreateDatabase();
        await using (var old = db.CreateCommand("update schema_versions set name = 'OldName.Server.Storage.Migrations.' || name")) await old.ExecuteNonQueryAsync(Ct);
        await Migrations.ApplyAsync(db, Ct);
        Assert.Equal(7, await Scalar<long>(db, "select count(*) from schema_versions"));
    }

    [Fact]
    public async Task ShardsAreSharedEvenlyAndNeverOwnedTwice()
    {
        await using var db = await postgres.CreateDatabase();
        var nodes = new[] { Node(db, "a"), Node(db, "b"), Node(db, "c") };
        foreach (var n in nodes) await n.JoinAsync(Ct);

        await nodes[0].TickAsync(Ct);
        Assert.Equal(9, nodes[0].Owned.Count);

        for (var i = 0; i < 4; i++) await Task.WhenAll(nodes.Select(n => n.TickAsync(Ct)));
        Assert.All(nodes, n => Assert.Equal(3, n.Owned.Count));
        Assert.Equal(9, nodes.SelectMany(n => n.Owned.Keys).Distinct().Count());

        await nodes[2].LeaveAsync(Ct);
        await nodes[0].TickAsync(Ct);
        await nodes[1].TickAsync(Ct);
        Assert.Equal(9, nodes[0].Owned.Count + nodes[1].Owned.Count);
    }

    [Fact]
    public async Task FailedServerIsReplacedAndItsLateWritesAreRefused()
    {
        await using var db = await postgres.CreateDatabase();
        var failed = Node(db, "a", lease: 1);
        var standby = Node(db, "b", lease: 1);
        await failed.JoinAsync(Ct);
        await failed.TickAsync(Ct);
        var oldEpoch = failed.Owned[0];

        await Task.Delay(1500, Ct);
        await standby.TickAsync(Ct);
        Assert.Equal(9, standby.Owned.Count);

        var store = new AlarmStore(db);
        Assert.False(await store.SaveAsync(new(NewAlarm(), AlarmEvent.Raised, true, 0, oldEpoch), ["email"], TimeSpan.Zero, Ct));
        Assert.Equal(0, await Scalar<long>(db, "select (select count(*) from alarms) + (select count(*) from outbox)"));
        Assert.True(await store.SaveAsync(new(NewAlarm(), AlarmEvent.Raised, true, 0, standby.Owned[0]), ["email"], TimeSpan.Zero, Ct));
        Assert.Equal(1, await Scalar<long>(db, "select count(*) from outbox"));
    }

    [Fact]
    public async Task AStoppedServerIsToldFromAFailedOneAndBothCanBeRemoved()
    {
        await using var db = await postgres.CreateDatabase();
        ClusterMembership a = Node(db, "a", lease: 1), stopped = Node(db, "stopped", lease: 1), failed = Node(db, "failed", lease: 1);
        await a.JoinAsync(Ct);
        foreach (var node in new[] { stopped, failed, a }) await node.TickAsync(Ct);
        async Task<string> Seen()
        {
            await a.TickAsync(Ct);
            return string.Join(", ", a.Known.Select(n => $"{n.Info.Id} {(n.IsLive ? "live" : n.IsStopped ? "stopped" : "failed")}"));
        }
        Task<Refusal?> Remove(string id) => ClusterMembership.RemoveAsync(db, id, 1, new("anna", ""), Ct);

        Assert.Equal("a live, failed live, stopped live", await Seen());
        await stopped.LeaveAsync(Ct);
        await Task.Delay(1500, Ct);
        Assert.Equal("a live, failed failed, stopped stopped", await Seen());
        Assert.All(a.Known, n => Assert.InRange(DateTimeOffset.UtcNow - n.LastSeen!.Value, TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(10)));

        Assert.Equal((409, 404), ((await Remove("a"))!.Status, (await Remove("unknown"))!.Status));
        Assert.Null(await Remove("failed"));
        Assert.Null(await Remove("stopped"));
        Assert.Equal("a live", await Seen());
        await stopped.TickAsync(Ct);   // started again after all
        Assert.Equal("a live, stopped live", await Seen());
    }

    [Fact]
    public async Task ServerCountsItselfWhenItsHeartbeatTookLongerThanTheLease()
    {
        await using var db = await postgres.CreateDatabase();
        var node = Node(db, "a");
        await node.JoinAsync(Ct);
        await using (var slow = db.CreateCommand("""
            create function late() returns trigger language plpgsql as 'begin new.last_seen = now() - interval ''1 hour''; return new; end';
            create trigger late before insert or update on nodes for each row execute function late();
            """))
            await slow.ExecuteNonQueryAsync(Ct);

        await node.TickAsync(Ct);
        Assert.Equal(9, node.Owned.Count);
        Assert.Equal("a", Assert.Single(node.LiveNodes).Id);
    }

    [Fact]
    public async Task AcknowledgementSurvivesALaterSaveAndRetriesDoNotRepeatNotifications()
    {
        await using var db = await postgres.CreateDatabase();
        var node = Node(db, "a");
        await node.JoinAsync(Ct);
        await node.TickAsync(Ct);
        var store = new AlarmStore(db);
        var alarm = NewAlarm();
        AlarmChange Change(Alarm a, AlarmEvent e, bool open) => new(a, e, open, 0, node.Owned[0]);

        await store.SaveAsync(Change(alarm, AlarmEvent.Raised, true), ["email"], TimeSpan.Zero, Ct);
        await store.SaveAsync(Change(alarm, AlarmEvent.Raised, true), ["email"], TimeSpan.Zero, Ct);
        Assert.Equal(1, await Scalar<long>(db, "select count(*) from outbox"));

        Assert.Equal("op", (await store.AcknowledgeAsync(alarm.Id, "op", Ct))?.AcknowledgedBy);
        Assert.Null(await store.AcknowledgeAsync(alarm.Id, "someone else", Ct));

        // The owner has not heard about the acknowledgement yet when it saves the clearing.
        await store.SaveAsync(Change(alarm with { ClearedAt = DateTimeOffset.UtcNow }, AlarmEvent.Cleared, false), [], TimeSpan.Zero, Ct);
        var saved = Assert.Single(await store.HistoryAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, Ct));
        Assert.Equal("op", saved.AcknowledgedBy);
        Assert.NotNull(saved.ClearedAt);
        Assert.Empty(await store.OpenAsync(["d"], Ct));
    }

    [Fact]
    public async Task AnAlarmThatComesBackReplacesTheEarlierOneAlsoAfterARestart()
    {
        await using var db = await postgres.CreateDatabase();
        var node = Node(db, "a");
        await node.JoinAsync(Ct);
        await node.TickAsync(Ct);
        var store = new AlarmStore(db);
        var rule = new AlarmRuleDef { Id = "r", Name = "Gone", Metric = "reachable", When = Comparison.Equal, Value = 0, Severity = "x" };
        var device = new DeviceDef { Id = "d", Type = "t" };
        var config = new NmsConfig { System = new(), Devices = [device], AlarmRules = [rule] };
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        AlarmEngine Engine()
        {
            var engine = new AlarmEngine();
            engine.Configure(config, start);
            engine.Changed += (alarm, happened) => Assert.True(store.SaveAsync(new(alarm, happened, alarm.ClearedAt is null || alarm.AcknowledgedAt is null, 0, node.Owned[0]), [], TimeSpan.Zero, Ct).GetAwaiter().GetResult());
            return engine;
        }
        void Reachable(AlarmEngine engine, double value, int minute) => engine.Observe(device, "t", [new("reachable", null, [new("reachable", "", value, start)])], start.AddMinutes(minute));

        var engine = Engine();
        for (var i = 0; i < 3; i++)
        {
            Reachable(engine, 0, i * 10);
            Reachable(engine, 1, i * 10 + 1);
        }
        Assert.Equal(3, Assert.Single(engine.Current()).Times);

        // After a restart only the latest is left, and it goes on counting.
        engine = Engine();
        var open = await store.OpenAsync(["d"], Ct);
        Assert.Single(open);
        engine.Restore(open);
        Assert.Single(engine.Current());
        Reachable(engine, 0, 40);
        var alarm = Assert.Single(engine.Current());
        Assert.Equal((4, start, 4), (alarm.Times, alarm.FirstAt!.Value, (await store.HistoryAsync(DateTimeOffset.UtcNow, 10, Ct)).Count), new TimeTolerance());
        Reachable(engine, 1, 41);

        // Once acknowledged, nothing comes back and counting starts again.
        await store.AcknowledgeAsync(alarm.Id, "op", Ct);
        engine.Acknowledge("d", alarm.Id, "op", DateTimeOffset.UtcNow);
        Assert.Empty(await store.OpenAsync(["d"], Ct));
        Reachable(engine, 0, 50);
        Assert.Equal((1, null), (Assert.Single(engine.Current()).Times, Assert.Single(engine.Current()).FirstAt));
    }

    private sealed class TimeTolerance : IEqualityComparer<(int, DateTimeOffset, int)>
    {
        public bool Equals((int, DateTimeOffset, int) a, (int, DateTimeOffset, int) b) => a.Item1 == b.Item1 && a.Item3 == b.Item3 && (a.Item2 - b.Item2).Duration() < TimeSpan.FromMilliseconds(1);
        public int GetHashCode((int, DateTimeOffset, int) x) => 0;
    }

    [Fact]
    public async Task TheUpdateClosesAlarmsThatWereReplacedLongAgo()
    {
        await using var db = await postgres.CreateDatabase();
        await using (var before = db.CreateCommand("""
            alter table alarms drop column times, drop column first_at;
            delete from schema_versions where name like '005%';
            insert into alarms (id, key, device, rule, instance, severity, message, channels, raised_at, cleared_at, is_open) values
                (gen_random_uuid(), 'k', 'd', 'r', '', 'x', 'replaced', '{}', now() - interval '3 h', now() - interval '2 h', true),
                (gen_random_uuid(), 'k', 'd', 'r', '', 'x', 'latest', '{}', now() - interval '1 h', now(), true),
                (gen_random_uuid(), 'other', 'd', 'r', '', 'x', 'only one', '{}', now() - interval '4 h', now(), true)
            """)) await before.ExecuteNonQueryAsync(Ct);
        await Migrations.ApplyAsync(db, Ct);
        Assert.Equal(["latest", "only one"], (await new AlarmStore(db).OpenAsync(["d"], Ct)).Select(a => a.Message).Order());
    }

    [Fact]
    public async Task APrivateDashboardStaysPrivateAndASharedOneBelongsToTheEngineers()
    {
        await using var db = await postgres.CreateDatabase();
        await using (var users = db.CreateCommand("insert into users (name, password_hash, role) values ('vera', '', 'Viewer'), ('erik', '', 'Engineer'), ('anna', '', 'Admin')")) await users.ExecuteNonQueryAsync(Ct);
        var store = new DashboardStore(db);
        SavedDashboard New(string name, bool shared = false) => new(Guid.NewGuid(), name, "someone else", shared, 0, new() { Widgets = [new() { Type = WidgetType.AlarmList }] });
        async Task<int> Save(SavedDashboard d, string user, Role role) => (await store.SaveAsync(d, role, new(user, ""), Ct))?.Status ?? 0;
        async Task<string> Seen(string user) => string.Join(", ", (await store.ListAsync(user, Ct)).Select(d => $"{d.Name} of {d.Owner} v{d.Version}"));

        var own = New("Veras page");
        Assert.Equal(403, await Save(own with { Shared = true }, "vera", Role.Viewer));
        Assert.Equal(0, await Save(own, "vera", Role.Viewer));
        Assert.Equal(("Veras page of vera v1", "", ""), (await Seen("vera"), await Seen("erik"), await Seen("anna")));
        Assert.Equal(404, await Save(own with { Version = 1, Name = "Taken over" }, "anna", Role.Admin));
        Assert.Equal(404, (await store.DeleteAsync(own.Id, Role.Admin, new("anna", ""), Ct))?.Status);

        var team = New("Team", shared: true);
        Assert.Equal(0, await Save(team, "erik", Role.Engineer));
        Assert.Equal(403, await Save(team with { Version = 1, Name = "Mine" }, "vera", Role.Viewer));
        Assert.Equal(403, (await store.DeleteAsync(team.Id, Role.Viewer, new("vera", ""), Ct))?.Status);
        Assert.Equal(0, await Save(team with { Version = 1, Name = "Team A" }, "anna", Role.Admin));
        Assert.Equal(409, await Save(team with { Version = 1, Name = "Team B" }, "erik", Role.Engineer));   // he has not seen Anna's change
        Assert.Equal(403, await Save(team with { Version = 2, Shared = false }, "anna", Role.Admin));       // it would vanish for everyone but Erik
        Assert.Equal("Team A of erik v2, Veras page of vera v1", await Seen("vera"));

        var accounts = new NetworkMonitor.Server.Security.Accounts(db, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<NetworkMonitor.Server.Security.Accounts>.Instance);
        foreach (var name in new[] { "vera", "erik" }) Assert.Null(await accounts.DeleteAsync(name, new("anna", ""), Ct));
        Assert.Equal("Team A of  v2", await Seen("anna"));
        Assert.Equal(1, await Scalar<long>(db, "select count(*) from dashboards"));
        Assert.Null(await store.DeleteAsync(team.Id, Role.Admin, new("anna", ""), Ct));
        Assert.Equal(404, await Save(team with { Version = 2 }, "anna", Role.Admin));
    }

    [Theory]
    [InlineData("""{ "columns": 4, "widgets": [{ "type": "AlarmList", "columnSpan": 5 }] }""")]   // it would never find a place on the page
    [InlineData("""{ "columns": 0, "widgets": [] }""")]
    [InlineData("""{ "columns": 4, "widgets": null }""")]
    [InlineData("""{ "columns": 4, "widgets": [{ "type": "AlarmList", "match": null }] }""")]
    [InlineData("""{ "columns": 4, "widgets": [{ "type": 99 }] }""")]
    [InlineData("""{ "columns": 4, "widgets": [{ "type": "Chart" }] }""")]
    public void ADashboardThatTheAppCouldNotShowIsRefused(string view) =>
        Assert.NotNull(new SavedDashboard(Guid.NewGuid(), "Page", "", false, 0, System.Text.Json.JsonSerializer.Deserialize<ViewDef>(view, NmsJson.Options)!).Problem());

    [Fact]
    public async Task LogMessagesCanBeLimitedToDevicesAndUrgentOnes()
    {
        await using var db = await postgres.CreateDatabase();
        await using (var events = db.CreateCommand("""
            insert into events (id, time, device, kind, source, instance, text, value, count) values
                (gen_random_uuid(), now() - interval '4 s', 'a', 'Log', '', '', 'a error', 3, 1), (gen_random_uuid(), now() - interval '3 s', 'a', 'Log', '', '', 'a info', 6, 1),
                (gen_random_uuid(), now() - interval '2 s', 'b', 'Log', '', '', 'b error', 3, 1), (gen_random_uuid(), now() - interval '1 s', 'c', 'Log', '', '', 'c error', 2, 1)
            """)) await events.ExecuteNonQueryAsync(Ct);
        async Task<string> Find(List<string>? devices, int? level) => string.Join(", ", (await new EventStore(db).QueryAsync(new()
            { Kinds = [EventKind.Log], From = DateTimeOffset.UtcNow.AddHours(-1), To = DateTimeOffset.UtcNow.AddHours(1), Devices = devices, LogLevel = level }, [], Ct)).Items.Select(e => e.Text));
        Assert.Equal("c error, b error, a info, a error", await Find(null, null));
        Assert.Equal("b error, a error", await Find(["a", "b"], 3));
        Assert.Equal("", await Find([], 3));
    }

    [Fact]
    public async Task SummariesWeightValuesByDurationAndIncludeLateReadings()
    {
        await using var db = await postgres.CreateDatabase();
        var store = new HistoryStore(db);
        var series = new SeriesKey("d", "m", "x");
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        var bucket = new DateTimeOffset(now.UtcTicks - now.UtcTicks % HistoryStore.Bucket.Ticks, TimeSpan.Zero);

        // 10 for four minutes, then 20 for one minute.
        await store.WriteAsync([new(series, bucket, 10), new(series, bucket.AddMinutes(4), 20)], Ct);
        Assert.Equal(1, await store.SummariseAsync(TimeSpan.Zero, Ct));
        Assert.Equal(12, await Scalar<double>(db, "select avg from summaries"), 6);

        await store.WriteAsync([new(series, bucket.AddMinutes(2), 40)], Ct);
        await store.SummariseAsync(TimeSpan.Zero, Ct);
        Assert.Equal(24, await Scalar<double>(db, "select avg from summaries"), 6);
        Assert.Equal(40, await Scalar<double>(db, "select max from summaries"));

        var raw = Assert.Single(await store.QueryAsync(["d"], "m", bucket, bucket.AddHours(1), 500, Ct));
        Assert.Equal([10, 40, 20], raw.Points.Select(p => p.Avg));
        var summary = Assert.Single(await store.QueryAsync(["d"], "m", bucket.AddDays(-2), bucket.AddHours(1), 500, Ct));
        Assert.Equal((10, 40), (summary.Points[0].Min, summary.Points[0].Max));
    }

    [Fact]
    public async Task EachScheduledTimeIsHandledByOneServerOnly()
    {
        await using var db = await postgres.CreateDatabase();
        var slot = DateTimeOffset.UtcNow;
        Task<bool[]> Claim(DateTimeOffset time) => Task.WhenAll(Enumerable.Range(0, 5).Select(_ => DiscoveryRunner.ClaimSlotAsync(db, "job", time, Ct)));

        Assert.DoesNotContain(true, await Claim(slot));   // a new schedule waits for its next time
        Assert.Single(await Claim(slot.AddHours(1)), true);
        Assert.DoesNotContain(true, await Claim(slot.AddHours(1)));
    }

    [Fact]
    public async Task OnlyExpiredPartitionsAreDropped()
    {
        await using var db = await postgres.CreateDatabase();
        var store = new HistoryStore(db);
        var series = new SeriesKey("d", "m", "");
        await store.WriteAsync([new(series, DateTimeOffset.UtcNow.AddDays(-20), 1), new(series, DateTimeOffset.UtcNow, 2)], Ct);

        Assert.StartsWith("samples_", Assert.Single(await store.DropExpiredAsync(14, 730, Ct)));
        Assert.Equal(2, await Scalar<double>(db, "select sum(value) from samples"));
    }

    [Fact]
    public void FilterStoresChangesAndRegularProofOfLife()
    {
        var filter = new HistoryFilter();
        var metric = new MetricDef { Id = "m", Deadband = 0.5, StoreAtLeastEverySeconds = 60 };
        var t = DateTimeOffset.UnixEpoch;
        bool Store(double value, int second) => filter.ShouldStore(new("d", "m", ""), metric, value, t.AddSeconds(second));

        Assert.True(Store(10, 0));
        Assert.False(Store(10.4, 10));
        Assert.True(Store(10.6, 20));
        Assert.False(Store(10.6, 79));
        Assert.True(Store(10.6, 80));
        Assert.False(Store(double.NaN, 200));
    }
}
