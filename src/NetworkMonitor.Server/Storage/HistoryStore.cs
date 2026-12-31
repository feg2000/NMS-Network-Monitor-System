using Npgsql;
using NpgsqlTypes;
using NetworkMonitor.Core;

namespace NetworkMonitor.Server.Storage;

public readonly record struct SeriesKey(string Device, string Metric, string Instance);
public readonly record struct Reading(SeriesKey Series, DateTimeOffset Time, double Value);
public sealed record SeriesHistory(string Device, string Metric, string Instance, List<HistoryBand> Points);
public sealed record HistoryBand(DateTimeOffset Time, double Min, double Avg, double Max);

public sealed class HistoryStore(NpgsqlDataSource db)
{
    public static readonly TimeSpan Bucket = TimeSpan.FromMinutes(5);

    // Longer ranges are drawn from summaries.
    private static readonly TimeSpan RawRange = TimeSpan.FromHours(6);

    private readonly Dictionary<SeriesKey, long> _ids = [];
    private readonly HashSet<string> _partitions = [];

    /// <summary>Bulk-loads readings. Not thread-safe: one writer per server calls it.</summary>
    public async Task WriteAsync(IReadOnlyList<Reading> readings, CancellationToken ct)
    {
        if (readings.Count == 0) return;
        await ResolveSeries(readings.Select(r => r.Series).Where(s => !_ids.ContainsKey(s)).Distinct().ToList(), ct);
        foreach (var day in readings.Select(r => r.Time.UtcDateTime.Date).Distinct())
        {
            await EnsurePartition("samples", day, day.AddDays(1), "yyyyMMdd", ct);
            var month = new DateTime(day.Year, day.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            await EnsurePartition("summaries", month, month.AddMonths(1), "yyyyMM", ct);
        }

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var import = await connection.BeginBinaryImportAsync(
            "copy samples (series_id, time, value) from stdin (format binary)", ct))
        {
            foreach (var r in readings)
            {
                await import.StartRowAsync(ct);
                await import.WriteAsync(_ids[r.Series], NpgsqlDbType.Bigint, ct);
                await import.WriteAsync(r.Time.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
                await import.WriteAsync(r.Value, NpgsqlDbType.Double, ct);
            }
            await import.CompleteAsync(ct);
        }

        // Queued in a fixed order so that two servers cannot deadlock on the same periods.
        var buckets = readings.Select(r => new DateTime(r.Time.UtcTicks - r.Time.UtcTicks % Bucket.Ticks, DateTimeKind.Utc))
            .Distinct().Order().ToArray();
        await using (var queue = new NpgsqlCommand("insert into summary_queue select unnest($1) on conflict do nothing", connection)
            { Parameters = { new() { Value = buckets } } })
            await queue.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ResolveSeries(List<SeriesKey> missing, CancellationToken ct)
    {
        if (missing.Count == 0) return;
        missing.Sort((a, b) => string.CompareOrdinal($"{a.Device}|{a.Metric}|{a.Instance}", $"{b.Device}|{b.Metric}|{b.Instance}"));
        object[] keys =
        [
            missing.Select(s => s.Device).ToArray(), missing.Select(s => s.Metric).ToArray(), missing.Select(s => s.Instance).ToArray(),
        ];
        await using (var insert = db.CreateCommand(
            "insert into series (device, metric, instance) select * from unnest($1, $2, $3) on conflict do nothing"))
        {
            foreach (var key in keys) insert.Parameters.Add(new() { Value = key });
            await insert.ExecuteNonQueryAsync(ct);
        }

        await using var select = db.CreateCommand("""
            select s.id, s.device, s.metric, s.instance from series s
            join unnest($1, $2, $3) k (device, metric, instance) using (device, metric, instance)
            """);
        foreach (var key in keys) select.Parameters.Add(new() { Value = key });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            _ids[new(reader.GetString(1), reader.GetString(2), reader.GetString(3))] = reader.GetInt64(0);
    }

    private async Task EnsurePartition(string table, DateTime from, DateTime to, string suffix, CancellationToken ct)
    {
        var name = $"{table}_{from.ToString(suffix)}";
        if (_partitions.Contains(name)) return;
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // "if not exists" alone can still fail when two servers create the same partition together.
        await using (var command = new NpgsqlCommand($"""
            select pg_advisory_xact_lock(hashtext('nms-partitions'));
            create table if not exists {name} partition of {table} for values from ('{from:yyyy-MM-dd} 00:00:00Z') to ('{to:yyyy-MM-dd} 00:00:00Z')
            """, connection))
            await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        _partitions.Add(name);
    }

    /// <summary>
    /// Summarises finished 5-minute periods. Values are weighted by how long they lasted, because
    /// only changes are stored. Late readings put their period back in the queue. Returns the number done.
    /// </summary>
    public async Task<int> SummariseAsync(TimeSpan settle, CancellationToken ct)
    {
        var done = 0;
        while (true)
        {
            await using var connection = await db.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var take = new NpgsqlCommand("""
                delete from summary_queue where bucket = (
                    select bucket from summary_queue where bucket < now() - $1 order by bucket limit 1 for update skip locked)
                returning bucket
                """, connection) { Parameters = { new() { Value = Bucket + settle } } };
            if (await take.ExecuteScalarAsync(ct) is not DateTime bucket) return done;

            await using var summarise = new NpgsqlCommand("""
                insert into summaries (series_id, time, min, avg, max)
                select series_id, $1, min(value),
                       coalesce(sum(value * seconds) / nullif(sum(seconds), 0), avg(value)), max(value)
                from (select series_id, value, extract(epoch from
                          coalesce(lead(time) over (partition by series_id order by time), $2) - time)::double precision seconds
                      from samples where time >= $1 and time < $2) held
                group by series_id
                on conflict (series_id, time) do update set min = excluded.min, avg = excluded.avg, max = excluded.max
                """, connection)
            {
                CommandTimeout = 300,
                Parameters = { new() { Value = bucket }, new() { Value = bucket + Bucket } },
            };
            await summarise.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            done++;
        }
    }

    /// <summary>Drops whole partitions, which is instant and leaves no gaps to clean up.</summary>
    public async Task<List<string>> DropExpiredAsync(double rawDays, double summaryDays, CancellationToken ct)
    {
        var expired = new List<string>();
        await using (var list = db.CreateCommand("""
            select c.relname from pg_inherits i join pg_class c on c.oid = i.inhrelid
            where i.inhparent in ('samples'::regclass, 'summaries'::regclass)
            """))
        await using (var reader = await list.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(0);
                var raw = name.StartsWith("samples_");
                if (!DateTime.TryParseExact(name[(name.IndexOf('_') + 1)..], raw ? "yyyyMMdd" : "yyyyMM", null,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var start)) continue;
                var end = raw ? start.AddDays(1) : start.AddMonths(1);
                if (end < DateTime.UtcNow.AddDays(-(raw ? rawDays : summaryDays))) expired.Add(name);
            }

        foreach (var name in expired)
        {
            await using var drop = db.CreateCommand($"drop table if exists {name}");
            await drop.ExecuteNonQueryAsync(ct);
            _partitions.Remove(name);
        }
        return expired;
    }

    public async Task<List<SeriesHistory>> QueryAsync(IReadOnlyCollection<string> devices, string metric,
        DateTimeOffset from, DateTimeOffset to, int maxPoints, CancellationToken ct)
    {
        var step = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((to - from).TotalSeconds / maxPoints)));
        var source = to - from <= RawRange
            ? "select series_id, time, value min, value avg, value max from samples"
            : "select series_id, time, min, avg, max from summaries";
        await using var command = db.CreateCommand($"""
            select s.device, s.instance, date_bin($5, h.time, $3) slot, min(h.min), avg(h.avg), max(h.max)
            from series s join ({source}) h on h.series_id = s.id
            where s.device = any($1) and s.metric = $2 and h.time >= $3 and h.time < $4
            group by s.device, s.instance, slot order by s.device, s.instance, slot
            """);
        command.Parameters.Add(new() { Value = devices.ToArray() });
        command.Parameters.Add(new() { Value = metric });
        command.Parameters.Add(new() { Value = from.UtcDateTime });
        command.Parameters.Add(new() { Value = to.UtcDateTime });
        command.Parameters.Add(new() { Value = step });

        var result = new List<SeriesHistory>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var (device, instance) = (r.GetString(0), r.GetString(1));
            if (result.LastOrDefault() is not { } last || last.Device != device || last.Instance != instance)
                result.Add(last = new(device, metric, instance, []));
            last.Points.Add(new(r.GetFieldValue<DateTimeOffset>(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5)));
        }
        return result;
    }
}
