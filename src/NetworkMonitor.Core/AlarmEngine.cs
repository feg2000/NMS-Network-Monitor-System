using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>Raises, clears and acknowledges alarms from metric readings and SNMP traps. Thread-safe.</summary>
public sealed class AlarmEngine
{
    private readonly Lock _lock = new();

    // Grouped by device, so a poll only touches its own device's alarms.
    private readonly Dictionary<string, Dictionary<string, Alarm>> _alarms = [];
    private readonly Dictionary<string, Dictionary<string, MetricReading>> _latest = [];
    private readonly Dictionary<string, DateTimeOffset> _pending = [];

    // For switch ports: which device is on a port, and which ports have been seen working.
    private Dictionary<(string Device, string Port), string> _connected = [];
    private readonly Dictionary<string, HashSet<string>> _worked = [];

    // How often conditions became true recently, by device.
    private sealed class Counter
    {
        public bool? Was;
        public readonly Queue<DateTimeOffset> Times = [];
    }
    private readonly Dictionary<string, Dictionary<string, Counter>> _counters = [];
    private NmsConfig _config = new();
    private Dictionary<string, DeviceDef> _devices = [];
    private List<(AlarmRuleDef Rule, IReadOnlyList<AlarmConditionDef> Conditions)> _rules = [];

    /// <summary>Called inside the engine's lock, so handlers must only queue work.</summary>
    public event Action<Alarm, AlarmEvent>? Changed;

    public void Configure(NmsConfig config, DateTimeOffset now)
    {
        lock (_lock)
        {
            _config = config;
            _devices = config.Devices.ToDictionary(d => d.Id);
            _rules = [.. config.AlarmRules.Where(r => r.Enabled).Select(r => (r, r.AllConditions()))];
            foreach (var gone in _latest.Keys.Where(id => !_devices.ContainsKey(id)).ToList()) _latest.Remove(gone);

            UpdatePorts(config);
            ClearObsolete(now);
        }
    }

    /// <summary>Clears alarms whose rule or device no longer exists.</summary>
    private void ClearObsolete(DateTimeOffset now)
    {
        var rules = _rules.Select(r => r.Rule.Id)
            .Concat(_config.TrapRules.Where(r => r.Enabled).Select(r => r.Id))
            .Concat(_config.EventRules.Where(r => r.Enabled).Select(r => r.Id))
            .Concat(_config.PatternRules.Where(r => r.Enabled).Select(r => r.Id)).ToHashSet();
        foreach (var alarm in _alarms.Values.SelectMany(a => a.Values).ToList())
        {
            var device = _devices.GetValueOrDefault(alarm.Device);
            if (rules.Contains(alarm.Rule) && (device is { Enabled: true } || ServerAlarms.Is(alarm.Device))) continue;
            Clear(device ?? new DeviceDef { Id = alarm.Device }, null, alarm.Key, now);
            Remove(alarm);
        }
    }

    private void UpdatePorts(NmsConfig config)
    {
        var before = _connected;
        _connected = [];
        foreach (var l in config.Links)
        {
            if (l.FromPort.Length > 0) _connected[(l.From, PortNames.Key(l.FromPort))] = l.To;
            if (l.ToPort.Length > 0) _connected[(l.To, PortNames.Key(l.ToPort))] = l.From;
        }

        // When a device was removed or moved, its old port may be empty from now on.
        foreach (var (device, port) in before.Keys.Where(k => !_connected.ContainsKey(k)))
            _worked.GetValueOrDefault(device)?.Remove(port);
    }

    /// <summary>Loads open alarms when this server takes over devices.</summary>
    public void Restore(IEnumerable<Alarm> alarms)
    {
        lock (_lock)
        {
            foreach (var alarm in alarms)
            {
                Set(alarm);
                Worked(alarm.Device).Add(PortNames.Key(alarm.Instance));
            }

            // A rule may have been removed while no server was running.
            ClearObsolete(DateTimeOffset.UtcNow);
        }
    }

    private HashSet<string> Worked(string device)
    {
        if (!_worked.TryGetValue(device, out var ports)) _worked[device] = ports = [];
        return ports;
    }

    /// <summary>Tells that a switch port was seen working by the server that polled the device before.</summary>
    public void PortWorked(string device, string port)
    {
        lock (_lock) Worked(device).Add(PortNames.Key(port));
    }

    /// <summary>Forgets devices that another server now owns, without clearing their alarms.</summary>
    public void Release(IEnumerable<string> devices)
    {
        lock (_lock)
            foreach (var id in devices)
            {
                _alarms.Remove(id);
                _latest.Remove(id);
                _worked.Remove(id);
                _counters.Remove(id);
                foreach (var key in _pending.Keys.Where(k => k.Split('|')[1] == id).ToList()) _pending.Remove(key);
            }
    }

    /// <summary>
    /// Stores one poll's readings, then evaluates the rules that use them. Pass a whole poll at once,
    /// so rules with several conditions never compare old readings with new ones.
    /// </summary>
    public void Observe(DeviceDef device, string? type, IReadOnlyList<MetricReading> readings, DateTimeOffset now)
    {
        lock (_lock)
        {
            var latest = Latest(device.Id);
            foreach (var r in readings) latest[r.Metric] = r;
            var updated = readings.Select(r => r.Metric).ToHashSet();
            foreach (var (rule, conditions) in _rules)
                if (conditions.Any(c => updated.Contains(c.Metric))
                    && DeviceRules.Matches(rule.Match, device.Id, type, device.Site, device.Tags))
                    Evaluate(rule, conditions, device, type, latest, now);
        }
    }

    private Dictionary<string, MetricReading> Latest(string device)
    {
        if (!_latest.TryGetValue(device, out var latest)) _latest[device] = latest = [];
        return latest;
    }

    private void Evaluate(AlarmRuleDef rule, IReadOnlyList<AlarmConditionDef> conditions, DeviceDef device, string? type,
        Dictionary<string, MetricReading> latest, DateTimeOffset now)
    {
        // "All" pairs up rows with the same name, such as status and traffic of one port, and raises
        // one alarm per row. "Any" raises a single alarm for the device.
        List<string> rows = [""];
        if (rule.Combine == Combine.All)
        {
            var named = conditions.Where(c => c.Instance is null)
                .SelectMany(c => latest.GetValueOrDefault(c.Metric)?.Values ?? []).Select(v => v.Instance)
                .Where(i => i.Length > 0).Distinct().ToList();
            if (named.Count > 0) rows = named;
        }

        var fixedRows = string.Join(", ", conditions.Select(c => c.Instance).OfType<string>().Distinct());
        var evaluated = new HashSet<string>();
        foreach (var row in rows)
        {
            var label = row.Length > 0 ? row : fixedRows;
            var key = Key(rule.Id, device.Id, label);
            evaluated.Add(key);
            var open = IsOpen(device.Id, key);

            MetricValue? Find(AlarmConditionDef c)
            {
                var values = latest.GetValueOrDefault(c.Metric)?.Values ?? [];
                bool Holds(MetricValue v) => c.Counts()
                    ? Counted(rule.Id, c, device.Id, v, now) >= c.Times
                    : IsTrue(c.When, v.Value, open ? c.ClearValue ?? c.Value : c.Value);

                // Every row has to be counted, not only up to the first that matches.
                if (c.Counts() && rule.Combine == Combine.Any && c.Instance is null) foreach (var v in values) Holds(v);
                if (c.Instance is not null) return values.FirstOrDefault(v => v.Instance == c.Instance && Holds(v));
                if (rule.Combine == Combine.Any) return values.FirstOrDefault(Holds);
                var value = values.FirstOrDefault(v => v.Instance == row) ?? values.FirstOrDefault(v => v.Instance.Length == 0);
                return value is not null && Holds(value) ? value : null;
            }

            var matches = conditions.Select(c => (Condition: c, Value: Find(c))).ToList();
            var isTrue = rule.Combine == Combine.All
                ? matches.All(m => m.Value is not null)
                : matches.Any(m => m.Value is not null);

            string? connected = null;
            if (rule.SwitchPorts)
            {
                var port = PortNames.Key(label);
                connected = _connected.GetValueOrDefault((device.Id, port));
                if (conditions.Any(c => IsWorking(latest.GetValueOrDefault(c.Metric), label))) Worked(device.Id).Add(port);
                else if (connected is null && !Worked(device.Id).Contains(port)) isTrue = false;
            }
            if (open)
            {
                if (!isTrue) Clear(device, type, key, now);
                continue;
            }
            if (!isTrue)
            {
                _pending.Remove(key);
                continue;
            }

            _pending.TryAdd(key, now);
            if ((now - _pending[key]).TotalSeconds < rule.ForSeconds) continue;
            _pending.Remove(key);

            var found = matches.Where(m => m.Value is not null).ToList();
            var first = latest.GetValueOrDefault(found[0].Condition.Metric)?.Definition;
            var values = string.Join(", ", found.Select(m =>
            {
                var metric = latest.GetValueOrDefault(m.Condition.Metric)?.Definition;
                return $"{metric?.Name ?? m.Condition.Metric} {DeviceRules.Format(metric, m.Condition.Counts() ? m.Condition.Value : m.Value!.Value)}"
                    + (m.Condition.Counts() ? $" {Counted(rule.Id, m.Condition, device.Id, m.Value!, now)} times in {m.Condition.WithinMinutes} min" : "");
            }));
            var message = Message(connected is null ? rule.Message : rule.ConnectedMessage, rule.Name, device, label)
                .Replace("{connected}", connected is null ? "" : _devices.GetValueOrDefault(connected) is { Name.Length: > 0 } peer ? peer.Name : connected)
                .Replace("{values}", values)
                .Replace("{value}", DeviceRules.Format(first, found[0].Value!.Value, withUnit: false))
                .Replace("{unit}", first?.Unit ?? "");
            Raise(key, rule.Id, device, type, label, rule.Severity, message, now);
        }

        foreach (var alarm in Alarms(device.Id).Where(a => a.Rule == rule.Id && !evaluated.Contains(a.Key)).ToList())
            Clear(device, type, alarm.Key, now);
    }

    /// <summary>Notes whether the condition is true now, and returns how often it became true within its time.</summary>
    private int Counted(string rule, AlarmConditionDef c, string device, MetricValue v, DateTimeOffset now) =>
        Count(device, $"{rule}|{c.Metric}|{c.When}|{c.Value}|{v.Instance}",
            was => IsTrue(c.When, v.Value, was == true ? c.ClearValue ?? c.Value : c.Value), c.WithinMinutes!.Value, now);

    private int Count(string device, string key, Func<bool?, bool> isTrue, double minutes, DateTimeOffset now)
    {
        if (!_counters.TryGetValue(device, out var counters)) _counters[device] = counters = [];
        if (!counters.TryGetValue(key, out var counter)) counters[key] = counter = new();
        var isNow = isTrue(counter.Was);

        // If it is already true when first seen, it is not known when that began.
        if (isNow && counter.Was == false) counter.Times.Enqueue(now);
        counter.Was = isNow;
        while (counter.Times.TryPeek(out var oldest) && (now - oldest).TotalMinutes > minutes) counter.Times.Dequeue();
        return counter.Times.Count;
    }

    /// <summary>Longest time that any counting condition looks back, and the metrics concerned.</summary>
    public (double Minutes, List<string> Metrics) CountingNeeds()
    {
        lock (_lock)
        {
            var counting = _rules.SelectMany(r => r.Conditions).Where(c => c.Counts()).ToList();
            return (counting.Select(c => c.WithinMinutes!.Value).DefaultIfEmpty().Max(), [.. counting.Select(c => c.Metric).Distinct()]);
        }
    }

    /// <summary>Replays stored readings, oldest first, so counting goes on after a restart or takeover.</summary>
    public void SeedCounts(string device, IEnumerable<MetricValue> readings)
    {
        lock (_lock)
            foreach (var v in readings)
                foreach (var (rule, conditions) in _rules)
                    foreach (var c in conditions.Where(c => c.Counts() && c.Metric == v.Metric && (c.Instance is null || c.Instance == v.Instance)))
                        Counted(rule.Id, c, device, v, v.Time);
    }

    private static bool IsWorking(MetricReading? reading, string row) => reading?.Definition is { } metric
        && reading.Values.FirstOrDefault(v => v.Instance == row) is { } value
        && metric.States.GetValueOrDefault((int)value.Value)?.Health == Health.Ok;

    /// <summary>Raises or clears the alarm of a combined alert. It belongs to the device of the first step.</summary>
    public void SetPattern(PatternRuleDef rule, bool isMet, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(rule.Steps[0].Device, out var device)) return;
            var key = Key(rule.Id, device.Id, "");
            if (isMet) Raise(key, rule.Id, device, device.Type, "", rule.Severity, PatternEvaluator.Message(rule, _config), now);
            else Clear(device, device.Type, key, now);
        }
    }

    /// <summary>Raises or clears the alarm about one of the monitoring servers.</summary>
    public void SetServer(string server, bool hasFailed, DateTimeOffset now)
    {
        lock (_lock)
        {
            var subject = new DeviceDef { Id = ServerAlarms.IdOf(server), Name = server };
            foreach (var rule in _config.EventRules.Where(r => r is { Enabled: true, Event: NmsEvent.ServerFailed }))
            {
                var key = Key(rule.Id, subject.Id, "");
                if (hasFailed) Raise(key, rule.Id, subject, null, "", rule.Severity, rule.Text().Replace("{server}", server), now);
                else Clear(subject, null, key, now);
            }
        }
    }

    public void Trap(DeviceDef device, string? type, string trapOid, IReadOnlyDictionary<string, string> variables, DateTimeOffset now) =>
        Happened(device, type, r => r.LogText is null && r.Oid == trapOid, variables, TrapText.Words(variables) ?? "", now);

    public void Log(DeviceDef device, string? type, string message, DateTimeOffset now) =>
        Happened(device, type, r => r.LogText is not null && LogText.Contains(message, r.LogText), new Dictionary<string, string>(), message, now);

    private void Happened(DeviceDef device, string? type, Func<TrapRuleDef, bool> isMeant, IReadOnlyDictionary<string, string> variables, string text, DateTimeOffset now)
    {
        lock (_lock)
        {
            foreach (var rule in _config.TrapRules)
            {
                if (!rule.Enabled || !isMeant(rule)
                    || !DeviceRules.Matches(rule.Match, device.Id, type, device.Site, device.Tags)) continue;
                var instance = rule.InstanceOid is null
                    ? ""
                    : variables.FirstOrDefault(v => DeviceRules.IsUnder(v.Key, rule.InstanceOid)).Value ?? "";
                if (rule.Clears is not null)
                    Clear(device, type, Key(rule.Clears, device.Id, instance), now);
                if (rule is { Times: > 1, WithinMinutes: { } minutes })
                {
                    // Each trap is one occurrence, so the counter is set back before the next.
                    var counterKey = $"{rule.Id}|{instance}";
                    Count(device.Id, counterKey, _ => false, minutes, now);
                    if (Count(device.Id, counterKey, _ => true, minutes, now) < rule.Times) continue;
                }
                if (rule.Severity is not null)
                    Raise(Key(rule.Id, device.Id, instance), rule.Id, device, type, instance, rule.Severity,
                        Message(rule.Message, rule.Name, device, instance).Replace("{text}", text), now);
            }
        }
    }

    private string Message(string template, string rule, DeviceDef device, string instance) => template
        .Replace("{device}", device.Name.Length > 0 ? device.Name : device.Id)
        .Replace("{site}", _config.Sites.FirstOrDefault(s => s.Id == device.Site)?.Name ?? device.Site ?? "")
        .Replace("{rule}", rule)
        .Replace("{instance}", instance);

    internal static bool IsTrue(Comparison when, double value, double limit) => when switch
    {
        Comparison.Above => value > limit,
        Comparison.Below => value < limit,
        Comparison.Equal => value == limit,
        _ => value != limit,
    };

    private static string Key(string rule, string device, string instance) => $"{rule}|{device}|{instance}";

    private IEnumerable<Alarm> Alarms(string device) => _alarms.GetValueOrDefault(device)?.Values ?? Enumerable.Empty<Alarm>();

    private Alarm? Find(string device, string key) => _alarms.GetValueOrDefault(device)?.GetValueOrDefault(key);

    private bool IsOpen(string device, string key) => Find(device, key) is { ClearedAt: null };

    private void Set(Alarm alarm)
    {
        if (!_alarms.TryGetValue(alarm.Device, out var list)) _alarms[alarm.Device] = list = [];
        list[alarm.Key] = alarm;
    }

    private void Remove(Alarm alarm)
    {
        if (!_alarms.TryGetValue(alarm.Device, out var list)) return;
        list.Remove(alarm.Key);
        if (list.Count == 0) _alarms.Remove(alarm.Device);
    }

    private Alarm Route(Alarm alarm, DeviceDef device, string? type, AlarmEvent happened)
    {
        var own = _config.AlarmRules.FirstOrDefault(r => r.Id == alarm.Rule)?.Notify
            ?? _config.TrapRules.FirstOrDefault(r => r.Id == alarm.Rule)?.Notify
            ?? _config.PatternRules.FirstOrDefault(r => r.Id == alarm.Rule)?.Notify
            ?? _config.EventRules.FirstOrDefault(r => r.Id == alarm.Rule && r.Event == NmsEvent.ServerFailed)?.Notify ?? [];
        return alarm with { Channels = NotificationRouter.Channels(_config, alarm, device, type, own, happened) };
    }

    private void Raise(string key, string rule, DeviceDef device, string? type, string instance, string severity,
        string message, DateTimeOffset now)
    {
        if (IsOpen(device.Id, key)) return;

        // It recovered, but came back before anyone acknowledged it. The new alarm takes its place and keeps count.
        var before = Find(device.Id, key);
        var alarm = Route(new Alarm
        {
            Key = key, Rule = rule, Device = device.Id, Instance = instance,
            Severity = severity, Message = message, RaisedAt = now, Times = (before?.Times ?? 0) + 1, FirstAt = before is null ? null : before.FirstAt ?? before.RaisedAt,
        }, device, type, AlarmEvent.Raised);
        Set(alarm);
        Changed?.Invoke(alarm, AlarmEvent.Raised);
    }

    private void Clear(DeviceDef device, string? type, string key, DateTimeOffset now)
    {
        _pending.Remove(key);
        if (Find(device.Id, key) is not { ClearedAt: null } alarm) return;
        alarm = Route(alarm with { ClearedAt = now }, device, type, AlarmEvent.Cleared);
        if (alarm.AcknowledgedAt is null && _config.System?.Alarms.KeepClearedUntilAcknowledged != false) Set(alarm);
        else Remove(alarm);
        Changed?.Invoke(alarm, AlarmEvent.Cleared);
    }

    /// <summary>Acknowledges one occurrence. A newer occurrence of the same alarm is left alone.</summary>
    public bool Acknowledge(string device, Guid id, string user, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (Alarms(device).FirstOrDefault(a => a.Id == id) is not { AcknowledgedAt: null } alarm) return false;
            alarm = alarm with { AcknowledgedAt = now, AcknowledgedBy = user };

            // A new device has no condition that could end it, so acknowledging it does. The same goes for a
            // trap that no other trap clears.
            if (_config.EventRules.Any(r => r.Id == alarm.Rule && r.Event == NmsEvent.DeviceDiscovered)
                || _config.TrapRules.Any(r => r.Id == alarm.Rule) && !_config.TrapRules.Any(r => r.Enabled && r.Clears == alarm.Rule)) alarm = alarm with { ClearedAt = alarm.ClearedAt ?? now };
            if (alarm.ClearedAt is null) Set(alarm);
            else Remove(alarm);
            Changed?.Invoke(alarm, AlarmEvent.Acknowledged);
            return true;
        }
    }

    public List<Alarm> Current()
    {
        lock (_lock) return [.. _alarms.Values.SelectMany(a => a.Values)];
    }
}
