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
        Assert.Equal(4, await Scalar<long>(db, "select count(*) from schema_versions"));
    }

    [Fact]
    public async Task ADatabaseFromBeforeTheProductWasRenamedStillWorks()
    {
        await using var db = await postgres.CreateDatabase();
        await using (var old = db.CreateCommand("update schema_versions set name = 'OldName.Server.Storage.Migrations.' || name")) await old.ExecuteNonQueryAsync(Ct);
        await Migrations.ApplyAsync(db, Ct);
        Assert.Equal(4, await Scalar<long>(db, "select count(*) from schema_versions"));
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
