using Avalonia.Media;
using Avalonia.Threading;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop;

/// <summary>Everything currently known, as the screens see it. Used on the UI thread only.</summary>
public sealed class AppState(INmsClient client, Role role)
{
    private readonly Dictionary<string, DeviceStatus> _devices = [];
    private readonly Dictionary<string, IBrush> _brushes = [];
    private readonly Dictionary<string, Geometry> _icons = [];
    private Dictionary<string, Alarm> _worst = [];

    public INmsClient Client => client;
    public Role Role => role;
    public string User { get; init; } = "";
    public Controls.PaneSizes Panes { get; init; } = new();

    /// <summary>Signed in with a company account, so there is no password here to change.</summary>
    public bool CompanyAccount { get; init; }
    public UiConfig Config { get; private set; } = new() { Version = "", SystemName = "" };
    public IReadOnlyDictionary<string, DeviceStatus> Devices => _devices;
    public List<Alarm> Alarms { get; private set; } = [];
    public LiveUpdate? Last { get; private set; }
    public bool Linked { get; private set; }

    /// <summary>Pages that this person made or that someone shared.</summary>
    public List<SavedDashboard> Dashboards { get; private set; } = [];
    public event Action? DashboardsChanged;
    private DateTime _dashboardsAt;

    /// <summary>New readings or alarms arrived.</summary>
    public event Action? Updated;
    public event Action? ConfigChanged;
    public event Action<Alarm>? NewAlarm;

    /// <summary>Set by the main window; opens the settings page of a device.</summary>
    public Action<string>? OpenDevice { get; set; }

    /// <summary>Opens the event history, for one device or for all.</summary>
    public Action<string?>? OpenEvents { get; set; }

    /// <summary>Opens the form for a new or existing alert.</summary>
    public Action<Views.AlertStart>? OpenAlert { get; set; }

    public void SetConfig(UiConfig config)
    {
        Config = config;
        _brushes.Clear();
        _icons.Clear();
        ConfigChanged?.Invoke();
    }

    public void Apply(LiveUpdate update)
    {
        if (update.Full) _devices.Clear();
        foreach (var d in update.Devices) _devices[d.Id] = d;
        foreach (var id in update.Removed) _devices.Remove(id);
        if (update.Alarms is { } alarms)
        {
            var known = Alarms.Select(a => a.Id).ToHashSet();
            var first = Last is null;
            Alarms = alarms;
            _worst = alarms.Where(a => a.ClearedAt is null && !a.Suppressed).GroupBy(a => a.Device)
                .ToDictionary(g => g.Key, g => g.MaxBy(a => Rank(a.Severity))!);
            if (!first)
                foreach (var alarm in alarms.Where(a => !known.Contains(a.Id) && a.ClearedAt is null && !a.Suppressed)) NewAlarm?.Invoke(alarm);
        }
        Last = update;
        Linked = true;
        Updated?.Invoke();
    }

    public async Task LoadDashboardsAsync()
    {
        _dashboardsAt = DateTime.UtcNow;
        var found = await client.GetDashboardsAsync();
        if (found.Select(d => (d.Id, d.Version)).SequenceEqual(Dashboards.Select(d => (d.Id, d.Version)))) return;
        Dashboards = found;
        DashboardsChanged?.Invoke();
    }

    /// <summary>Looks for pages that colleagues shared or changed. Without an answer, the known ones stay.</summary>
    public Task FollowDashboardsAsync() => DateTime.UtcNow - _dashboardsAt < TimeSpan.FromMinutes(1) ? Task.CompletedTask : Try(LoadDashboardsAsync, _ => { });

    public void SetUnlinked()
    {
        if (!Linked) return;
        Linked = false;
        Updated?.Invoke();
    }

    public int Rank(string severity) => Config.Severities.FirstOrDefault(s => s.Id == severity)?.Rank ?? 0;
    public SeverityDef? Severity(string id) => Config.Severities.FirstOrDefault(s => s.Id == id);

    /// <summary>Name of a device, or of a server for an alarm about one.</summary>
    public string NameOf(string device) => ServerAlarms.Is(device) ? $"Server {ServerAlarms.NameOf(device)}" : _devices.GetValueOrDefault(device)?.Name ?? device;
    public string SiteName(string? id) => Config.Sites.FirstOrDefault(s => s.Id == id)?.Name ?? id ?? "No site";
    public DeviceTypeDef? TypeOf(DeviceStatus d) => Config.DeviceTypes.FirstOrDefault(t => t.Id == d.Type);
    public MetricDef? Metric(DeviceStatus? d, string id) =>
        (d is null ? null : TypeOf(d)?.Metrics.FirstOrDefault(m => m.Id == id))
        ?? Config.DeviceTypes.SelectMany(t => t.Metrics).FirstOrDefault(m => m.Id == id);
    /// <summary>Readings that a widget shows.</summary>
    public IEnumerable<(DeviceStatus Device, MetricValue Value)> Readings(WidgetDef widget) =>
        Matching(widget.Match).SelectMany(d => d.Values.Where(v => v.Metric == widget.Metric && widget.Shows(v.Instance)).Select(v => (d, v)));
    public IEnumerable<DeviceStatus> Matching(MatchDef match) => _devices.Values.Where(d => DeviceRules.Matches(match, d)).OrderBy(d => d.Name, StringComparer.CurrentCulture);
    public Alarm? WorstAlarm(string device) => _worst.GetValueOrDefault(device);

    public static bool AwaitsApproval(DeviceStatus d) => d.Attributes.ContainsKey(DiscoveryAttributes.Awaiting);

    /// <summary>Status in words, so colour is never the only sign.</summary>
    public string StatusText(DeviceStatus d) =>
        !d.Enabled ? "Disabled"
        : AwaitsApproval(d) ? "Waiting for approval"
        : d.Type == ConfigValidator.UnmanagedType ? "Not monitored"
        : d.Connected switch { null => "Waiting", false => "Disconnected", true => WorstAlarm(d.Id) is { } a ? Severity(a.Severity)?.Name ?? a.Severity : "OK" };

    public IBrush StatusBrush(DeviceStatus d) =>
        AwaitsApproval(d) ? Palette.Series[1]
        : !d.Enabled || d.Type == ConfigValidator.UnmanagedType || d.Connected is null ? Palette.Unknown
        : d.Connected == false ? Palette.Down
        : WorstAlarm(d.Id) is { } a ? SeverityBrush(a.Severity) : Palette.Ok;

    /// <summary>
    /// Critical when a device or port at either end is down, Ok when the link is known to work,
    /// otherwise Unknown. Port states come from any table of states whose rows are named like the port.
    /// </summary>
    public Health LinkHealth(LinkDef link)
    {
        var (from, to) = (End(link.From, link.FromPort), End(link.To, link.ToPort));
        if (from == Health.Critical || to == Health.Critical) return Health.Critical;

        // One end is enough: a port that is up proves the cable works even if the other end is not monitored.
        return from == Health.Ok || to == Health.Ok ? Health.Ok : Health.Unknown;

        Health End(string id, string port)
        {
            if (!_devices.TryGetValue(id, out var d) || !d.Enabled || d.Connected is null) return Health.Unknown;
            if (d.Connected == false) return Health.Critical;
            var states = port.Length == 0 ? [] : d.Values.Where(v => PortNames.Same(v.Instance, port))
                .Select(v => Metric(d, v.Metric) is { Kind: MetricKind.State, Table: true } m
                    ? m.States.GetValueOrDefault((int)v.Value)?.Health ?? Health.Unknown : (Health?)null)
                .OfType<Health>().ToList();
            return states.Contains(Health.Critical) ? Health.Critical : states.Contains(Health.Ok) ? Health.Ok
                : states.Count == 0 && Both(link) ? Health.Ok : Health.Unknown;
        }

        // Without port states, two devices that both answer are taken as connected.
        bool Both(LinkDef l) => _devices.GetValueOrDefault(l.From)?.Connected == true && _devices.GetValueOrDefault(l.To)?.Connected == true;
    }

    public IBrush LinkBrush(LinkDef link) => LinkHealth(link) switch { Health.Critical => Palette.Down, Health.Ok => Palette.Ok, _ => Palette.Unknown };

    public IBrush SeverityBrush(string id) => Brush(Severity(id)?.Color ?? "#808080");

    public IBrush Brush(string color)
    {
        if (!_brushes.TryGetValue(color, out var brush)) _brushes[color] = brush = new SolidColorBrush(Color.Parse(color));
        return brush;
    }

    public Geometry Icon(string id)
    {
        if (_icons.TryGetValue(id, out var icon)) return icon;
        try { icon = Geometry.Parse(Config.Icons.GetValueOrDefault(id, "M4 5 H20 V19 H4 Z")); }
        catch (Exception) { icon = Geometry.Parse("M4 5 H20 V19 H4 Z"); }
        return _icons[id] = icon;
    }

    /// <summary>Runs an action for a button and reports a failure instead of crashing.</summary>
    public static async Task Try(Func<Task> action, Action<string> report)
    {
        try { await action(); }
        catch (ApiException ex) { Dispatcher.UIThread.Post(() => report(ex.Message)); }
    }
}
