using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>
/// Finds alarms with the same cause, so that one incident shows as one alarm. It compares when alarms
/// happened rather than what is down now, so they stay together after the fault is repaired.
/// </summary>
public sealed class AlarmRelations
{
    // Alarms of one incident arrive in any order, depending on when each device was last polled.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(60);

    private readonly NmsConfig _config;
    private readonly IReadOnlyDictionary<string, DeviceDef> _devices;
    private readonly Func<string, bool> _isDown;
    private readonly Dictionary<string, AlarmRuleDef> _rules;
    private readonly ILookup<string, Alarm> _unreachable;
    private readonly ILookup<(string Device, string Port), Alarm> _ports;
    private readonly ILookup<string, (LinkDef Link, string Port, string Peer, string PeerPort)> _links;

    public AlarmRelations(NmsConfig config, IReadOnlyDictionary<string, DeviceDef> devices, IReadOnlyList<Alarm> alarms, Func<string, bool> isDown)
    {
        (_config, _devices, _isDown) = (config, devices, isDown);
        _rules = config.AlarmRules.ToDictionary(r => r.Id);
        _unreachable = alarms.Where(IsUnreachable).ToLookup(a => a.Device);
        _ports = alarms.Where(IsPort).ToLookup(a => (a.Device, PortNames.Key(a.Instance)));
        _links = config.Links.SelectMany(l => new[] { (l.From, (l, l.FromPort, l.To, l.ToPort)), (l.To, (l, l.ToPort, l.From, l.FromPort)) })
            .ToLookup(x => x.Item1, x => x.Item2);
    }

    private bool IsUnreachable(Alarm a) =>
        _rules.GetValueOrDefault(a.Rule)?.AllConditions().Any(c => c.Metric == ConfigValidator.ReachableMetric) == true;
    private bool IsPort(Alarm a) => _rules.GetValueOrDefault(a.Rule)?.SwitchPorts == true;

    private static bool Together(Alarm cause, Alarm effect) =>
        cause.RaisedAt <= effect.RaisedAt + Slack && (cause.ClearedAt ?? DateTimeOffset.MaxValue) >= effect.RaisedAt;

    /// <summary>
    /// Returns the alarm that stands for the whole incident. "Hidden" can be true without such an alarm,
    /// when an upstream device is known to be down but has no alarm rule of its own.
    /// </summary>
    public (bool Hidden, Alarm? Main) Find(Alarm alarm)
    {
        var (hidden, main) = Direct(alarm);
        for (var step = 0; main is not null && step < 10; step++)
        {
            var (_, next) = Direct(main);
            if (next is null || next.Id == alarm.Id) break;
            main = next;
        }
        return (hidden, main);
    }

    private (bool Hidden, Alarm? Main) Direct(Alarm a)
    {
        if (IsUnreachable(a))
        {
            var upstream = Upstream(a);
            if (upstream.Hidden) return upstream;

            // A device with a single cable: the port alarm came first and already names it.
            var cables = _links[a.Device].ToList();
            if (cables.Count == 1 && _ports[(cables[0].Peer, PortNames.Key(cables[0].PeerPort))].FirstOrDefault(p => Together(p, a)) is { } port)
                return (true, port);
            return (false, null);
        }

        if (!IsPort(a)) return Upstream(a);
        foreach (var cable in _links[a.Device].Where(l => l.Port.Length > 0 && PortNames.Same(l.Port, a.Instance)))
        {
            // A switch with several cables: its own alarm says more than one alarm per neighbour.
            if (_links[cable.Peer].Count() > 1 && _unreachable[cable.Peer].FirstOrDefault(u => Together(u, a)) is { } device) return (true, device);

            // A cut cable between two switches is reported by both ends.
            if (cable.Link.To == a.Device
                && _ports[(cable.Peer, PortNames.Key(cable.PeerPort))].FirstOrDefault(p => Together(p, a) || Together(a, p)) is { } otherEnd)
                return (true, otherEnd);
        }
        return (false, null);
    }

    /// <summary>
    /// Applies when the only ways to reach the device were down. In a ring, a device with another
    /// working neighbour is not a side effect, and neither is an alarm from a device that still answers.
    /// </summary>
    private (bool Hidden, Alarm? Main) Upstream(Alarm a)
    {
        if (_rules.GetValueOrDefault(a.Rule) is not { SuppressWhenParentDown: true }) return (false, null);
        if (!IsUnreachable(a) && !WasDown(a.Device, a)) return (false, null);

        for (var parent = _devices.GetValueOrDefault(a.Device)?.Parent; parent is not null; parent = _devices.GetValueOrDefault(parent)?.Parent)
        {
            if (!WasDown(parent, a)) continue;
            var otherWay = _links[a.Device].Any(l => l.Peer != parent && _devices.GetValueOrDefault(l.Peer) is { Enabled: true } peer
                && peer.Type != ConfigValidator.UnmanagedType && peer.Parent != a.Device && !WasDown(l.Peer, a));
            return otherWay ? (false, null) : (true, _unreachable[parent].FirstOrDefault(u => Together(u, a)));
        }
        return (false, null);
    }

    private bool WasDown(string device, Alarm during) =>
        _unreachable[device].Any(u => Together(u, during)) || during.ClearedAt is null && _isDown(device);

    /// <summary>Marks related alarms and gives each main alarm the highest severity of its incident.</summary>
    public static List<Alarm> Apply(NmsConfig config, IReadOnlyDictionary<string, DeviceDef> devices, IReadOnlyList<Alarm> alarms, Func<string, bool> isDown)
    {
        var relations = new AlarmRelations(config, devices, alarms, isDown);
        int Rank(string id) => config.Severities.FirstOrDefault(s => s.Id == id)?.Rank ?? 0;
        var marked = alarms.Select(a =>
        {
            var (hidden, main) = relations.Find(a);
            return a with { Suppressed = hidden, PartOf = main?.Id };
        }).ToList();
        var worst = marked.Where(a => a.PartOf is not null && a.ClearedAt is null).GroupBy(a => a.PartOf!.Value)
            .ToDictionary(g => g.Key, g => g.MaxBy(a => Rank(a.Severity))!.Severity);
        return [.. marked.Select(a => worst.TryGetValue(a.Id, out var severity) && Rank(severity) > Rank(a.Severity) ? a with { Severity = severity } : a)];
    }
}
