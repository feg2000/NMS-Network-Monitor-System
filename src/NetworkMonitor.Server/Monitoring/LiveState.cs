using System.Collections.Concurrent;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>Current state of every device in the cluster, from this server's polling and its peers' streams.</summary>
public sealed class LiveState
{
    private sealed record Entry(DeviceStatus Status, long Version, long StatusVersion, string Source);

    private readonly ConcurrentDictionary<string, Entry> _devices = [];
    private readonly ConcurrentDictionary<string, List<Alarm>> _alarmsByNode = [];

    // Alarms of devices that are changing hands. Without them, alarms would disappear for a moment.
    private static readonly TimeSpan HandoverTime = TimeSpan.FromSeconds(20);
    private readonly ConcurrentDictionary<Guid, (Alarm Alarm, DateTimeOffset Until, bool Own)> _changingHands = [];
    private long _version;
    private long _alarmVersion;
    private List<Alarm> _alarms = [];

    private static readonly TimeSpan TrapTime = TimeSpan.FromMinutes(2), TrapRepeat = TimeSpan.FromSeconds(10);
    private readonly Lock _trapLock = new();
    private readonly Dictionary<Guid, (TrapSeen Trap, long Number, DateTimeOffset Added, bool Own)> _traps = [];
    private long _trapNumber;

    /// <summary>Notes a trap once, whether it came to this server or through another one.</summary>
    public void NoteTrap(TrapSeen trap, bool own)
    {
        lock (_trapLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var old in _traps.Where(t => now - t.Value.Added > TrapTime).Select(t => t.Key).ToList()) _traps.Remove(old);
            _traps.TryAdd(trap.Id, (trap, ++_trapNumber, now, own));
        }
    }

    /// <summary>Traps noted since the last call.</summary>
    public List<TrapSeen> NewTraps(ref long after)
    {
        lock (_trapLock)
        {
            var from = after;
            after = _trapNumber;
            return [.. _traps.Values.Where(t => t.Number > from).OrderBy(t => t.Number).Select(t => t.Trap)];
        }
    }

    /// <summary>This server's own recent traps. They are sent several times, in case a link breaks for a moment.</summary>
    public List<TrapSeen>? OwnTraps()
    {
        lock (_trapLock)
        {
            var now = DateTimeOffset.UtcNow;
            var own = _traps.Values.Where(t => t.Own && now - t.Added < TrapRepeat).Select(t => t.Trap).ToList();
            return own.Count > 0 ? own : null;
        }
    }

    public void Update(DeviceStatus status, string source)
    {
        var version = Interlocked.Increment(ref _version);
        _devices.AddOrUpdate(status.Id,
            _ => new(status, version, version, source),
            (_, old) => new(status, version, SameStatus(old.Status, status) ? old.StatusVersion : version, source));
    }

    private static bool SameStatus(DeviceStatus a, DeviceStatus b) =>
        a.Connected == b.Connected && a.Type == b.Type && a.DetectedType == b.DetectedType && a.Icon == b.Icon
        && a.LastError == b.LastError && a.Name == b.Name && a.Site == b.Site && a.Address == b.Address && a.Port == b.Port
        && a.Enabled == b.Enabled && a.Parent == b.Parent && a.SettingsUrl == b.SettingsUrl && a.Identity == b.Identity
        && a.Tags.SequenceEqual(b.Tags);

    public void KeepOnly(IReadOnlyDictionary<string, DeviceDef> configured)
    {
        foreach (var id in _devices.Keys.Where(id => !configured.ContainsKey(id))) _devices.TryRemove(id, out _);
    }

    public DeviceStatus? Find(string id) => _devices.GetValueOrDefault(id)?.Status;
    public IEnumerable<DeviceStatus> All => _devices.Values.Select(e => e.Status);

    /// <summary>How many devices each server polls.</summary>
    public Dictionary<string, int> CountByServer() => _devices.Values.GroupBy(e => e.Source).ToDictionary(g => g.Key, g => g.Count());
    public bool IsDown(string id) => Find(id)?.Connected == false;

    public IReadOnlyList<Alarm> Alarms => _alarms;

    public void SetAlarms(string node, List<Alarm> alarms) => _alarmsByNode[node] = alarms;

    /// <summary>
    /// Keeps alarms visible until the server that takes their devices reports them. Only a server's own
    /// ones are passed on; otherwise two servers could each take the other for the new owner.
    /// </summary>
    public void HandOver(IEnumerable<Alarm> alarms, DateTimeOffset now, bool own = true)
    {
        foreach (var alarm in alarms) _changingHands[alarm.Id] = (alarm, now + HandoverTime, own);
    }

    /// <summary>Merges alarms from all live servers and works out which are side effects.</summary>
    public void RefreshAlarms(ActiveAlarms config, IReadOnlySet<string> liveNodes, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        foreach (var node in _alarmsByNode.Keys.Where(n => !liveNodes.Contains(n)))
            if (_alarmsByNode.TryRemove(node, out var left)) HandOver(left, now, own: false);
        var reported = _alarmsByNode.Values.SelectMany(a => a).Select(a => a.Id).ToHashSet();
        foreach (var (id, item) in _changingHands)
            if (item.Until < now || reported.Contains(id) || !config.Devices.ContainsKey(item.Alarm.Device) && !ServerAlarms.Is(item.Alarm.Device)) _changingHands.TryRemove(id, out _);

        // During a handover two servers can briefly list the same alarm.
        var merged = _alarmsByNode.Values.SelectMany(a => a).Concat(_changingHands.Values.Select(c => c.Alarm)).GroupBy(a => a.Id)
            .Select(g => g.OrderByDescending(a => (a.AcknowledgedAt is not null ? 1 : 0) + (a.ClearedAt is not null ? 1 : 0)).First())
            .OrderByDescending(a => a.RaisedAt).ToList();
        merged = AlarmRelations.Apply(config.Config, config.Devices, merged, IsDown);

        static (Guid, DateTimeOffset?, DateTimeOffset?, bool, Guid?, string) State(Alarm a) =>
            (a.Id, a.ClearedAt, a.AcknowledgedAt, a.Suppressed, a.PartOf, a.Severity);
        if (merged.Select(State).SequenceEqual(_alarms.Select(State))) return;
        _alarms = merged;
        Interlocked.Increment(ref _alarmVersion);
    }

    public readonly record struct ActiveAlarms(NmsConfig Config, IReadOnlyDictionary<string, DeviceDef> Devices);

    /// <summary>Remembers what one client has already received.</summary>
    public sealed class Cursor
    {
        internal long Version;
        internal long Alarms = -1;
        internal readonly HashSet<string> Sent = [];
    }

    /// <summary>Changes since the last call, limited to what the client follows.</summary>
    public (List<DeviceStatus> Devices, List<string> Removed, List<Alarm>? Alarms) Changes(Cursor cursor, WatchRequest watch)
    {
        var metrics = watch.Metrics.ToHashSet();
        var full = watch.Devices.ToHashSet();
        var until = Interlocked.Read(ref _version);
        var changed = new List<DeviceStatus>();
        foreach (var (id, e) in _devices)
        {
            var isNew = !cursor.Sent.Contains(id);
            if (!isNew && e.Version <= cursor.Version) continue;
            var values = full.Contains(id) ? e.Status.Values : [.. e.Status.Values.Where(v => metrics.Contains(v.Metric))];
            if (!isNew && e.StatusVersion <= cursor.Version && values.Count == 0) continue;
            changed.Add(e.Status with { Values = values });
            cursor.Sent.Add(id);
        }

        var removed = cursor.Sent.Where(id => !_devices.ContainsKey(id)).ToList();
        cursor.Sent.ExceptWith(removed);
        cursor.Version = until;

        var alarmVersion = Interlocked.Read(ref _alarmVersion);
        var alarms = alarmVersion == cursor.Alarms ? null : _alarms;
        cursor.Alarms = alarmVersion;
        return (changed, removed, alarms);
    }

    /// <summary>What this server polled itself, for its peers.</summary>
    public (List<DeviceStatus> Devices, List<Alarm> Alarms) OwnChanges(Cursor cursor, string node)
    {
        var until = Interlocked.Read(ref _version);
        var devices = _devices.Values.Where(e => e.Source == node && e.Version > cursor.Version).Select(e => e.Status).ToList();
        cursor.Version = until;
        return (devices, [.. (_alarmsByNode.GetValueOrDefault(node) ?? []).Concat(_changingHands.Values.Where(c => c.Own).Select(c => c.Alarm)).DistinctBy(a => a.Id)]);
    }
}
