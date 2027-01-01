namespace NetworkMonitor.Core.Configuration;

/// <summary>Everything created or edited in the app. It is stored in the database and shared by all servers.</summary>
public sealed class ManagedState
{
    public Dictionary<string, DeviceOverride> DeviceSettings { get; set; } = [];
    public Dictionary<string, DeviceDef> Devices { get; set; } = [];
    public Dictionary<string, AlarmRuleDef> AlarmRules { get; set; } = [];
    public Dictionary<string, TrapRuleDef> TrapRules { get; set; } = [];
    public Dictionary<string, PatternRuleDef> PatternRules { get; set; } = [];
    public Dictionary<string, LinkDef> Links { get; set; } = [];

    /// <summary>Networks that an administrator allowed for discovery, besides those in the files.</summary>
    public Dictionary<string, AllowedNetwork> AllowedNetworks { get; set; } = [];
}

public static class ManagedConfig
{
    internal static void Apply(NmsConfig config, ManagedState managed, List<ConfigIssue> issues)
    {
        void Add<T>(string kind, IEnumerable<T> items, List<T> target, Func<T, string> id)
        {
            var known = target.Select(id).ToHashSet();
            foreach (var item in items)
            {
                if (known.Add(id(item))) target.Add(item);
                else issues.Add(new(IssueLevel.Warning, "database", $"The {kind} '{id(item)}' is also in a configuration file, which takes priority."));
            }
        }

        Add("device", managed.Devices.Values, config.Devices, d => d.Id);
        Add("alert rule", managed.AlarmRules.Values, config.AlarmRules, r => r.Id);
        Add("trap rule", managed.TrapRules.Values, config.TrapRules, r => r.Id);
        Add("combined alert", managed.PatternRules.Values, config.PatternRules, r => r.Id);

        if (config.System is { } system)
            system.Discovery.AllowedNetworks = [.. system.Discovery.AllowedNetworks.Union(managed.AllowedNetworks.Values.Select(n => n.Network))];

        for (var i = 0; i < config.Devices.Count; i++)
        {
            var original = config.Devices[i];
            config.BaseDevices.TryAdd(original.Id, original);
            if (managed.DeviceSettings.TryGetValue(original.Id, out var change))
                config.Devices[i] = Merge(original, change);
        }

        // Discovered links simply disappear along with a removed device.
        var devices = config.Devices.Select(d => d.Id).ToHashSet();
        config.Links.AddRange(managed.Links.Values.Where(l => devices.Contains(l.From) && devices.Contains(l.To)));
    }

    private static DeviceDef Merge(DeviceDef d, DeviceOverride o) => new()
    {
        Id = d.Id,
        Name = o.Name ?? d.Name,
        Type = o.Type ?? d.Type,
        Site = Optional(o.Site, d.Site),
        Address = o.Address ?? d.Address,
        Port = o.Port ?? d.Port,
        Credential = Optional(o.Credential, d.Credential),
        Parent = d.Parent,
        Enabled = o.Enabled ?? d.Enabled,
        IntervalSeconds = o.IntervalSeconds ?? d.IntervalSeconds,
        SettingsUrl = Optional(o.SettingsUrl, d.SettingsUrl),
        Tags = o.Tags ?? d.Tags,
        Attributes = d.Attributes,
    };

    private static string? Optional(string? change, string? original) =>
        change is null ? original : change.Length == 0 ? null : change;

    /// <summary>Keeps only the fields that differ, so later edits to the main files still take effect.</summary>
    public static DeviceOverride Difference(DeviceDef original, DeviceOverride wanted) => new()
    {
        Name = Changed(wanted.Name, original.Name),
        Type = Changed(wanted.Type, original.Type),
        Site = Changed(wanted.Site, original.Site),
        Address = Changed(wanted.Address, original.Address),
        Port = wanted.Port == original.Port ? null : wanted.Port,
        Credential = Changed(wanted.Credential, original.Credential),
        IntervalSeconds = wanted.IntervalSeconds == original.IntervalSeconds ? null : wanted.IntervalSeconds,
        Enabled = wanted.Enabled == original.Enabled ? null : wanted.Enabled,
        SettingsUrl = Changed(wanted.SettingsUrl, original.SettingsUrl),
        Tags = wanted.Tags is null || wanted.Tags.SequenceEqual(original.Tags) ? null : wanted.Tags,
    };

    private static string? Changed(string? wanted, string? original) =>
        wanted is null || wanted == (original ?? "") ? null : wanted;
}
