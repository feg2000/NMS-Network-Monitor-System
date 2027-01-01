using System.Text.Json;
using System.Threading.Channels;
using Npgsql;
using NpgsqlTypes;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Storage;

/// <summary>
/// Collects events and stores them in the background. Repeated traps and log messages are combined, so a faulty
/// device that sends thousands cannot fill the database.
/// </summary>
public sealed class EventLog(NpgsqlDataSource db, ILogger<EventLog> log)
{
    private const int BatchSize = 500, MaxDifferentTraps = 100, MaxSenders = 1000, MaxVariables = 30, MaxText = 500, MaxLogCopies = 100_000;
    private static readonly TimeSpan TrapWindow = TimeSpan.FromMinutes(1), SenderWindow = TimeSpan.FromHours(1), CopyWindow = TimeSpan.FromSeconds(10);

    private sealed record Entry(Guid Id, EventItem Item);
    private sealed class Repeat
    {
        public required Entry First;
        public required DateTimeOffset Ends;
        public int Count = 1;
        public DateTimeOffset Last;
    }

    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(100_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly List<Entry> _batch = [];
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Owner, string Key), Repeat> _repeats = [];
    private readonly Dictionary<string, int> _different = [];
    private readonly Dictionary<string, DateTimeOffset> _copies = [];

    private sealed class Copies
    {
        public readonly Dictionary<string, int> Received = [];
        public int Handled;
        public DateTimeOffset Last;
    }
    private readonly Dictionary<string, Copies> _logCopies = [];

    public void Add(EventItem item) => _queue.Writer.TryWrite(new(Guid.CreateVersion7(), item));

    /// <summary>
    /// Returns false for a copy of a trap that was just handled. A device normally sends each trap to
    /// every server, and the others pass theirs on to the one that polls the device.
    /// </summary>
    public bool IsNew(string device, string stamp, string oid, IReadOnlyDictionary<string, string> variables, DateTimeOffset now)
    {
        lock (_lock) return _copies.TryAdd($"{device}|{stamp}|{TrapText.Fingerprint(oid, variables)}", now);
    }

    /// <summary>
    /// The same for log messages, which have no number of their own. A device may really send the same line twice, so
    /// a message is new when one server has received it more often than it was handled.
    /// </summary>
    public bool IsNewLog(string device, string raw, string via, DateTimeOffset now)
    {
        lock (_lock)
        {
            var key = $"{device}|{raw}";
            if (!_logCopies.TryGetValue(key, out var copies))
            {
                if (_logCopies.Count >= MaxLogCopies) return true;
                _logCopies[key] = copies = new();
            }
            copies.Last = now;
            var received = copies.Received[via] = copies.Received.GetValueOrDefault(via) + 1;
            if (received <= copies.Handled) return false;
            copies.Handled = received;
            return true;
        }
    }

    public void AddLog(string device, int level, int facility, string program, string text, int limit, DateTimeOffset now) =>
        Combine($"log|{device}", device, EventKind.Log, text, TrapWindow, now, limit, "Many more log messages", () => new()
        {
            Time = now, Device = device, Kind = EventKind.Log, Source = program, Value = level, Text = text,
            Detail = new() { ["Level"] = LogText.Levels[level], ["Facility"] = $"{facility}" },
        });

    public void AddTrap(NmsConfig config, string device, string oid, IReadOnlyDictionary<string, string> variables, DateTimeOffset now) =>
        Combine(device, device, EventKind.Trap, TrapText.Fingerprint(oid, variables), TrapWindow, now, MaxDifferentTraps, "Many different traps", () => new()
        {
            Time = now, Device = device, Kind = EventKind.Trap, Source = oid, Instance = TrapText.Interface(variables),
            Text = TrapText.Describe(config, oid, variables),
            Detail = variables.Take(MaxVariables).ToDictionary(v => v.Key, v => v.Value.Length > MaxText ? v.Value[..MaxText] : v.Value),
        });

    /// <summary>One line an hour for each sender is enough to notice a wrong setting.</summary>
    public void AddRejected(EventKind kind, string what, string address, string reason, DateTimeOffset now) =>
        Combine($"{kind}", "", kind, $"{address}|{reason}", SenderWindow, now, MaxSenders, $"Ignored {what} from many other addresses",
            () => new() { Time = now, Kind = kind, Text = $"Ignored {what} from {address}: {reason}" });

    private void Combine(string owner, string device, EventKind kind, string key, TimeSpan window, DateTimeOffset now, int limit, string overflow, Func<EventItem> create)
    {
        lock (_lock)
        {
            if (!_repeats.TryGetValue((owner, key), out var repeat) && _different.GetValueOrDefault(owner) >= limit)
            {
                key = "";
                _repeats.TryGetValue((owner, key), out repeat);
                create = () => new() { Time = now, Device = device, Kind = kind, Text = overflow };
            }
            if (repeat is not null)
            {
                repeat.Count++;
                repeat.Last = now;
                return;
            }
            var entry = new Entry(Guid.CreateVersion7(), create());
            _repeats[(owner, key)] = new() { First = entry, Ends = now + window };
            _different[owner] = _different.GetValueOrDefault(owner) + 1;
            _queue.Writer.TryWrite(entry);
        }
    }

    /// <summary>Writes the number of repetitions to the first occurrence once its time is over.</summary>
    private void CloseRepeats(DateTimeOffset now)
    {
        lock (_lock)
        {
            foreach (var (key, r) in _repeats.Where(r => r.Value.Ends <= now).ToList())
            {
                _repeats.Remove(key);
                if (--_different[key.Owner] <= 0) _different.Remove(key.Owner);
                if (r.Count > 1) _queue.Writer.TryWrite(r.First with { Item = r.First.Item with { Count = r.Count, LastTime = r.Last } });
            }
            foreach (var old in _copies.Where(c => now - c.Value > CopyWindow).Select(c => c.Key).ToList()) _copies.Remove(old);
            foreach (var old in _logCopies.Where(c => now - c.Value.Last > CopyWindow).Select(c => c.Key).ToList()) _logCopies.Remove(old);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var failing = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                CloseRepeats(DateTimeOffset.UtcNow);
                await FlushAsync(ct);
                failing = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (!failing) log.LogWarning("Cannot store events; keeping them in memory until the database is back. {Reason}", ex.Message);
                failing = true;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Also writes the counts of repetitions that are still going on.</summary>
    public Task FinishAsync(CancellationToken ct)
    {
        CloseRepeats(DateTimeOffset.MaxValue - TimeSpan.FromDays(1));
        return FlushAsync(ct);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        while (true)
        {
            while (_batch.Count < BatchSize && _queue.Reader.TryRead(out var entry)) _batch.Add(entry);
            if (_batch.Count == 0) return;
            await using var batch = db.CreateBatch();
            foreach (var (id, e) in _batch)
                batch.BatchCommands.Add(new("""
                    insert into events (id, time, device, kind, source, instance, text, value, count, last_time, detail)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
                    on conflict (id) do update set count = excluded.count, last_time = excluded.last_time
                    """)
                {
                    Parameters =
                    {
                        new() { Value = id }, new() { Value = e.Time.ToUniversalTime() }, new() { Value = e.Device }, new() { Value = e.Kind.ToString() },
                        new() { Value = e.Source }, new() { Value = e.Instance }, new() { Value = Clean(e.Text) },
                        new() { Value = (object?)e.Value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Double }, new() { Value = e.Count },
                        new() { Value = (object?)e.LastTime?.ToUniversalTime() ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz },
                        new() { Value = e.Detail is null ? DBNull.Value : JsonSerializer.Serialize(e.Detail.ToDictionary(d => d.Key, d => Clean(d.Value))), NpgsqlDbType = NpgsqlDbType.Jsonb },
                    },
                });
            await batch.ExecuteNonQueryAsync(ct);
            _batch.Clear();
        }
    }

    // PostgreSQL does not accept the zero character, which devices sometimes send at the end of a text.
    private static string Clean(string text) => text.Replace("\0", "");
}

public sealed class EventStore(NpgsqlDataSource db)
{
    // Sign-ins are left out: they are for administrators, not for everyone who may see devices.
    private const string Name = "coalesce(nullif(detail->>'name', ''), target)";
    private const string Changes = $"""
        case action when 'device-settings' then 'Settings changed' when 'add-device' then 'Device added' when 'remove-device' then 'Device removed'
            when 'approve-device' then 'Device approved'
            when 'alert-rule' then 'Alert saved: ' || {Name} when 'trap-rule' then 'Alert saved: ' || {Name} when 'pattern-rule' then 'Alert saved: ' || {Name}
            when 'remove-alert-rule' then 'Alert deleted: ' || {Name} when 'remove-trap-rule' then 'Alert deleted: ' || {Name}
            when 'remove-pattern-rule' then 'Alert deleted: ' || {Name}
            when 'allow-network' then 'Discover may now contact ' || target when 'remove-network' then 'Discover may no longer contact ' || target
            when 'save-dashboard' then 'Dashboard for everyone saved: ' || target when 'remove-dashboard' then 'Dashboard for everyone deleted: ' || target
            when 'remove-server' then 'Server removed: ' || target
            when 'start-discovery' then 'Discovery started' when 'discovery' then 'Discovery updated the network' end
        """;
    private const string DeviceActions = "'device-settings', 'add-device', 'remove-device', 'approve-device', 'start-discovery', 'discovery'";

    /// <summary>Combines events, alarms and settings changes, newest first.</summary>
    public async Task<EventPage> QueryAsync(EventQuery q, IReadOnlyCollection<string> devicesFound, CancellationToken ct)
    {
        const string none = "null::text";
        (EventKind Kind, string Time, string Table, string Columns, string Text, string Device)[] sources =
        [
            (EventKind.State, "time", "events", "source, instance, value, count, last_time, null::text severity, null::text usr, detail::text", "text", "device"),
            (EventKind.AlarmRaised, "raised_at", "alarms", $"rule, instance, null::float8, 1, null::timestamptz, severity, {none}, {none}", "message", "device"),
            (EventKind.AlarmCleared, "cleared_at", "alarms", $"rule, instance, null::float8, 1, null::timestamptz, severity, {none}, {none}", "message", "device"),
            (EventKind.AlarmAcknowledged, "acknowledged_at", "alarms", $"rule, instance, null::float8, 1, null::timestamptz, severity, acknowledged_by, {none}", "message", "device"),
            (EventKind.Change, "time", "audit", $"action, '', null::float8, 1, null::timestamptz, {none}, user_name, {none}", Changes,
                $"case when action in ({DeviceActions}) then target else '' end"),
        ];

        EventKind[] stored = [EventKind.State, EventKind.Connection, EventKind.Trap, EventKind.Log];
        var parts = new List<string>();
        foreach (var s in sources)
        {
            var isStored = s.Table == "events";
            if (q.Kinds.Count > 0 && !(isStored ? stored.Any(q.Kinds.Contains) : q.Kinds.Contains(s.Kind))) continue;
            var where = $"{s.Time} >= $1 and {s.Time} < $2";
            if (q.Device is not null) where += s.Table == "audit" ? $" and target = $3 and action in ({DeviceActions})" : " and device = $3";
            if (s.Table == "audit") where += $" and ({Changes}) is not null";
            if (isStored && q.Kinds.Count > 0) where += " and kind = any($4)";
            if (q.Devices is not null) where += $" and ({s.Device}) = any($10)";
            if (isStored && q.LogLevel is not null) where += " and (kind <> 'Log' or value <= $11)";
            if (!string.IsNullOrWhiteSpace(q.Search)) where += $" and (strpos(lower({s.Text}), lower($5)) > 0 or ({s.Device}) = any($6))";

            // Each part is limited by itself, so that long periods can still use the time index.
            parts.Add($"(select {s.Time}, {s.Device}, {(isStored ? "kind" : $"'{s.Kind}'")}, {s.Text}, {s.Columns} from {s.Table} where {where} order by {s.Time} desc limit $7)");
        }
        if (parts.Count == 0) return new([], false);

        await using var command = db.CreateCommand($"select * from ({string.Join(" union all ", parts)}) e order by 1 desc offset $8 limit $9");
        command.CommandTimeout = 30;
        var p = command.Parameters;
        p.Add(new() { Value = q.From.ToUniversalTime() });
        p.Add(new() { Value = q.To.ToUniversalTime() });
        p.Add(new() { Value = q.Device ?? "" });
        p.Add(new() { Value = q.Kinds.Select(k => k.ToString()).ToArray() });
        p.Add(new() { Value = q.Search?.Trim() ?? "" });
        p.Add(new() { Value = devicesFound.ToArray() });
        p.Add(new() { Value = q.Offset + q.Limit + 1 });
        p.Add(new() { Value = q.Offset });
        p.Add(new() { Value = q.Limit + 1 });
        p.Add(new() { Value = q.Devices?.ToArray() ?? [] });
        p.Add(new() { Value = (double)(q.LogLevel ?? 7) });

        var items = new List<EventItem>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            items.Add(new()
            {
                Time = r.GetFieldValue<DateTimeOffset>(0), Device = r.GetString(1), Kind = Enum.Parse<EventKind>(r.GetString(2)), Text = r.GetString(3),
                Source = r.GetString(4), Instance = r.GetString(5), Value = r.IsDBNull(6) ? null : r.GetDouble(6), Count = r.GetInt32(7),
                LastTime = r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), Severity = r.IsDBNull(9) ? null : r.GetString(9),
                User = r.IsDBNull(10) ? null : r.GetString(10),
                Detail = r.IsDBNull(11) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(11)),
            });
        var more = items.Count > q.Limit;
        return new(more ? items[..q.Limit] : items, more);
    }

    public async Task<int> DropExpiredAsync(double days, double logDays, CancellationToken ct)
    {
        await using var command = db.CreateCommand("delete from events where time < now() - $1 or kind = 'Log' and time < now() - $2");
        command.CommandTimeout = 300;
        command.Parameters.Add(new() { Value = TimeSpan.FromDays(days) });
        command.Parameters.Add(new() { Value = TimeSpan.FromDays(logDays) });
        return await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>Tests an alert against stored readings before it is saved.</summary>
public sealed class AlertTester(NpgsqlDataSource db)
{
    private const int MaxDevices = 200, MaxReadings = 2_000_000, MaxShown = 200;

    public async Task<AlertTestResult> RunAsync(AlarmRuleDef rule, double days, ActiveConfig current, Func<string, string?> typeOf, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var from = now.AddDays(-Math.Clamp(days, 0.01, current.System.Storage.RawRetentionDays));
        var matching = current.Config.Devices.Where(d => d.Enabled && DeviceRules.Matches(rule.Match, d.Id, typeOf(d.Id), d.Site, d.Tags))
            .OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var devices = matching.Take(MaxDevices).ToDictionary(d => d.Id);
        var metrics = rule.AllConditions().Select(c => c.Metric).Distinct().ToList();
        rule.Enabled = true;

        var firings = new List<Firing>();
        var total = 0;
        var readings = new List<MetricValue>();
        string? device = null;
        var count = 0;
        await foreach (var (id, value) in ReadAsync(devices.Keys, metrics, from, MaxReadings, ct))
        {
            if (id != device) Finish();
            (device, count) = (id, count + 1);
            readings.Add(value);
        }
        Finish();
        return new(total, from, devices.Count, matching.Count > devices.Count || count >= MaxReadings,
            [.. firings.OrderByDescending(f => f.From).Take(MaxShown)]);

        void Finish()
        {
            if (device is null || readings.Count == 0) return;
            var type = typeOf(device);
            MetricDef? Metric(string id) => type is null ? null : current.Types.GetValueOrDefault(type)?.Metrics.FirstOrDefault(m => m.Id == id);
            var alarms = AlertReplay.Run(rule, devices[device], type, Metric, readings, now);
            total += alarms.Count;
            firings.AddRange(alarms.Take(MaxShown).Select(a => new Firing(a.Device, a.Message, a.RaisedAt, a.ClearedAt)));
            readings.Clear();
        }
    }

    public async Task<AlertTestResult> RunAsync(PatternRuleDef rule, double days, ActiveConfig current, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var from = now.AddDays(-Math.Clamp(days, 0.01, current.System.Storage.RawRetentionDays));
        var (readings, traps) = await ReadStepsAsync(rule, from, ct);
        var found = PatternEvaluator.Replay(rule, readings, traps, now);
        var message = PatternEvaluator.Message(rule, current.Config);
        return new(found.Count, from, rule.Steps.Select(s => s.Device).Distinct().Count(), readings.Count >= MaxReadings,
            [.. found.Take(MaxShown).Select(f => new Firing(rule.Steps[0].Device, message, f.From, f.To))]);
    }

    /// <summary>Everything stored that a combined alert looks at.</summary>
    public async Task<(List<(string Device, MetricValue Value)> Readings, List<TrapSeen> Traps)> ReadStepsAsync(PatternRuleDef rule, DateTimeOffset from, CancellationToken ct)
    {
        var devices = rule.Steps.Select(s => s.Device).Distinct().ToList();
        var readings = new List<(string, MetricValue)>();
        await foreach (var r in ReadAsync(devices, [.. rule.Steps.Select(s => s.Metric).OfType<string>().Distinct()], from, MaxReadings, ct)) readings.Add(r);

        var traps = new List<TrapSeen>();
        await using var command = db.CreateCommand("""
            select id, device, source, time, last_time from events
            where kind = 'Trap' and device = any($1) and source = any($2) and time >= $3
            union all
            select e.id, e.device, 'log:' || s.text, e.time, e.last_time from events e join unnest($4::text[], $5::text[]) s (device, text)
                on e.device = s.device and strpos(lower(e.text), lower(s.text)) > 0
            where e.kind = 'Log' and e.time >= $3
            order by 4 limit 100000
            """);
        command.Parameters.Add(new() { Value = devices.ToArray() });
        command.Parameters.Add(new() { Value = rule.Steps.Select(s => s.Oid).OfType<string>().Distinct().ToArray() });
        command.Parameters.Add(new() { Value = from.ToUniversalTime() });
        var logs = rule.Steps.Where(s => s.LogText is not null).Select(s => (s.Device, Text: s.LogText!)).Distinct().ToList();
        command.Parameters.Add(new() { Value = logs.Select(l => l.Device).ToArray() });
        command.Parameters.Add(new() { Value = logs.Select(l => l.Text).ToArray() });
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var seen = new TrapSeen(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3));
            traps.Add(seen);

            // Of combined repetitions, the first and last times are known.
            if (!reader.IsDBNull(4)) traps.Add(seen with { Time = reader.GetFieldValue<DateTimeOffset>(4) });
        }
        return (readings, traps);
    }

    /// <summary>Stored readings by device and time. Lost connections come from the event history.</summary>
    public async IAsyncEnumerable<(string Device, MetricValue Value)> ReadAsync(IReadOnlyCollection<string> devices, IReadOnlyCollection<string> metrics,
        DateTimeOffset from, int limit, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            select s.device, s.metric, s.instance, h.time, h.value from series s join samples h on h.series_id = s.id
            where s.device = any($1) and s.metric = any($2) and h.time >= $3
            union all
            select device, '{ConfigValidator.ReachableMetric}', '', time, value from events
            where kind = 'Connection' and '{ConfigValidator.ReachableMetric}' = any($2) and device = any($1) and time >= $3
            order by 1, 4 limit $4
            """);
        command.CommandTimeout = 60;
        command.Parameters.Add(new() { Value = devices.ToArray() });
        command.Parameters.Add(new() { Value = metrics.ToArray() });
        command.Parameters.Add(new() { Value = from.ToUniversalTime() });
        command.Parameters.Add(new() { Value = limit });
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            yield return (r.GetString(0), new(r.GetString(1), r.GetString(2), r.GetDouble(4), r.GetFieldValue<DateTimeOffset>(3)));
    }
}
