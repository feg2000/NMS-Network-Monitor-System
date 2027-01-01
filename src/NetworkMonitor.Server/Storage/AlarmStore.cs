using Npgsql;
using NpgsqlTypes;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Storage;

public sealed record AlarmChange(Alarm Alarm, AlarmEvent Event, bool IsOpen, int Shard, long Epoch);

public sealed class AlarmStore(NpgsqlDataSource db)
{
    private const string Columns =
        "id, key, device, rule, instance, severity, message, channels, raised_at, cleared_at, acknowledged_at, acknowledged_by, times, first_at";

    /// <summary>
    /// Saves an alarm and queues its notifications in one transaction. Returns false if this
    /// server no longer owns the device, in which case nothing is written.
    /// </summary>
    public async Task<bool> SaveAsync(AlarmChange change, IReadOnlyCollection<string> channels, TimeSpan notifyDelay, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // The shared lock keeps ownership from changing until this transaction ends.
        await using (var fence = new NpgsqlCommand("select 1 from shards where id = $1 and epoch = $2 for share", connection)
            { Parameters = { new() { Value = change.Shard }, new() { Value = change.Epoch } } })
            if (await fence.ExecuteScalarAsync(ct) is null) return false;

        var a = change.Alarm;
        await using (var save = new NpgsqlCommand($"""
            insert into alarms ({Columns}, is_open) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
            on conflict (id) do update set
                channels = excluded.channels,
                cleared_at = coalesce(alarms.cleared_at, excluded.cleared_at),
                acknowledged_at = coalesce(alarms.acknowledged_at, excluded.acknowledged_at),
                acknowledged_by = coalesce(alarms.acknowledged_by, excluded.acknowledged_by),
                is_open = alarms.is_open and excluded.is_open
            """, connection))
        {
            var p = save.Parameters;
            p.Add(new() { Value = a.Id });
            foreach (var text in new[] { a.Key, a.Device, a.Rule, a.Instance, a.Severity, a.Message }) p.Add(new() { Value = text });
            p.Add(new() { Value = a.Channels.ToArray() });
            p.Add(new() { Value = a.RaisedAt.ToUniversalTime() });
            p.Add(Optional(a.ClearedAt));
            p.Add(Optional(a.AcknowledgedAt));
            p.Add(new() { Value = (object?)a.AcknowledgedBy ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            p.Add(new() { Value = a.Times });
            p.Add(Optional(a.FirstAt));
            p.Add(new() { Value = change.IsOpen });
            await save.ExecuteNonQueryAsync(ct);
        }
        if (change.Event == AlarmEvent.Raised && a.Times > 1)
        {
            await using var replaced = new NpgsqlCommand("update alarms set is_open = false where device = $1 and key = $2 and id <> $3 and is_open and cleared_at is not null", connection)
                { Parameters = { new() { Value = a.Device }, new() { Value = a.Key }, new() { Value = a.Id } } };
            await replaced.ExecuteNonQueryAsync(ct);
        }

        if (channels.Count > 0)
        {
            await using var queue = new NpgsqlCommand("""
                insert into outbox (alarm_id, event, channel, next_attempt)
                select $1, $2, channel, now() + $4 from unnest($3) channel
                on conflict do nothing
                """, connection)
            {
                Parameters =
                {
                    new() { Value = a.Id }, new() { Value = change.Event.ToString() },
                    new() { Value = channels.ToArray() }, new() { Value = notifyDelay },
                },
            };
            await queue.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Commands that add an alarm for a device that is being created in the same transaction. There is
    /// no owner to check yet; the server that starts polling the device finds the alarm and takes it on.
    /// </summary>
    public static IEnumerable<NpgsqlBatchCommand> CreateWithDevice(Alarm a, IReadOnlyCollection<string> channels, TimeSpan notifyDelay)
    {
        yield return new("""
            insert into alarms (id, key, device, rule, instance, severity, message, channels, raised_at, is_open)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, true)
            """)
        {
            Parameters =
            {
                new() { Value = a.Id }, new() { Value = a.Key }, new() { Value = a.Device }, new() { Value = a.Rule }, new() { Value = a.Instance },
                new() { Value = a.Severity }, new() { Value = a.Message }, new() { Value = a.Channels.ToArray() }, new() { Value = a.RaisedAt.ToUniversalTime() },
            },
        };
        if (channels.Count > 0)
            yield return new("insert into outbox (alarm_id, event, channel, next_attempt) select $1, 'Raised', channel, now() + $3 from unnest($2) channel")
                { Parameters = { new() { Value = a.Id }, new() { Value = channels.ToArray() }, new() { Value = notifyDelay } } };
    }

    /// <summary>
    /// Records an operator's acknowledgement. This works from any server; the owner is told
    /// through a database notification. Returns null if it was already acknowledged.
    /// </summary>
    public async Task<Alarm?> AcknowledgeAsync(Guid id, string user, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            with changed as (
                update alarms set acknowledged_at = now(), acknowledged_by = $2, is_open = is_open and cleared_at is null
                where id = $1 and acknowledged_at is null returning *),
            told as (select pg_notify('{AcknowledgedTopic}', id::text) from changed)
            select {Columns} from changed left join told on true
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = user });
        return (await Read(command, ct)).FirstOrDefault();
    }

    public const string AcknowledgedTopic = "nms_acknowledged";

    public async Task<Alarm?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"select {Columns} from alarms where id = $1");
        command.Parameters.Add(new() { Value = id });
        return (await Read(command, ct)).FirstOrDefault();
    }

    public async Task<List<Alarm>> OpenAsync(IReadOnlyCollection<string> devices, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"select {Columns} from alarms where is_open and device = any($1)");
        command.Parameters.Add(new() { Value = devices.ToArray() });
        return await Read(command, ct);
    }

    /// <summary>Servers with an open alarm, also those that were removed in the meantime.</summary>
    public async Task<List<string>> ServersWithAlarmsAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand($"select distinct device from alarms where is_open and device like '{ServerAlarms.Prefix}%'");
        await using var r = await command.ExecuteReaderAsync(ct);
        var found = new List<string>();
        while (await r.ReadAsync(ct)) found.Add(r.GetString(0));
        return found;
    }

    public async Task<List<Alarm>> HistoryAsync(DateTimeOffset before, int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"select {Columns} from alarms where raised_at < $1 order by raised_at desc limit $2");
        command.Parameters.Add(new() { Value = before.ToUniversalTime() });
        command.Parameters.Add(new() { Value = limit });
        return await Read(command, ct);
    }

    private static NpgsqlParameter Optional(DateTimeOffset? time) =>
        new() { Value = (object?)time?.ToUniversalTime() ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    private static async Task<List<Alarm>> Read(NpgsqlCommand command, CancellationToken ct)
    {
        var result = new List<Alarm>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result.Add(new()
            {
                Id = r.GetGuid(0), Key = r.GetString(1), Device = r.GetString(2), Rule = r.GetString(3),
                Instance = r.GetString(4), Severity = r.GetString(5), Message = r.GetString(6),
                Channels = [.. r.GetFieldValue<string[]>(7)],
                RaisedAt = r.GetFieldValue<DateTimeOffset>(8),
                ClearedAt = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9),
                AcknowledgedAt = r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
                AcknowledgedBy = r.IsDBNull(11) ? null : r.GetString(11),
                Times = r.GetInt32(12), FirstAt = r.IsDBNull(13) ? null : r.GetFieldValue<DateTimeOffset>(13),
            });
        return result;
    }
}
