using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>What the device reported about itself over SNMP.</summary>
public sealed record DeviceIdentity(string? SysObjectId, string? SysDescr, string? SysName);

public sealed record MetricValue(string Metric, string Instance, double Value, DateTimeOffset Time);

/// <summary>All current rows of one metric.</summary>
public sealed record MetricReading(string Metric, MetricDef? Definition, IReadOnlyList<MetricValue> Values);

public sealed record DeviceStatus
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>The type whose metrics are polled; null while an "auto" device is unrecognised.</summary>
    public string? Type { get; init; }
    public string? DetectedType { get; init; }
    public string Icon { get; init; } = "device";
    public string? Site { get; init; }
    public string Address { get; init; } = "";
    public int Port { get; init; }
    public string? Parent { get; init; }
    public bool Enabled { get; init; }

    /// <summary>Null until the first poll finishes.</summary>
    public bool? Connected { get; init; }
    public DateTimeOffset? LastSeen { get; init; }
    public string? LastError { get; init; }
    public DeviceIdentity? Identity { get; init; }
    public string? SettingsUrl { get; init; }
    public List<string> Tags { get; init; } = [];
    public Dictionary<string, string> Attributes { get; init; } = [];
    public List<MetricValue> Values { get; init; } = [];
}

public sealed record Alarm
{
    /// <summary>Identifies this occurrence; Key stays the same each time the condition recurs.</summary>
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Key { get; init; }
    public required string Rule { get; init; }
    public required string Device { get; init; }
    public string Instance { get; init; } = "";
    public required string Severity { get; init; }
    public required string Message { get; init; }

    /// <summary>Channel ids the latest event was routed to.</summary>
    public List<string> Channels { get; init; } = [];
    public DateTimeOffset RaisedAt { get; init; }
    public DateTimeOffset? ClearedAt { get; init; }
    public DateTimeOffset? AcknowledgedAt { get; init; }
    public string? AcknowledgedBy { get; init; }

    /// <summary>How often this happened since someone last acknowledged it, and when that began.</summary>
    public int Times { get; init; } = 1;
    public DateTimeOffset? FirstAt { get; init; }

    /// <summary>True for a side effect of another problem, which has its own alarm.</summary>
    public bool Suppressed { get; init; }

    /// <summary>The alarm that stands for the whole incident.</summary>
    public Guid? PartOf { get; init; }
}

public enum ServerState { Working, NoLink, Stopped, Failed }

/// <param name="Online">The server that reports this has a working link to it.</param>
/// <param name="Devices">How many devices it polls.</param>
/// <param name="LastSeen">When it last reported to the database, or when it was stopped. Null if that is not known.</param>
public sealed record NodeStatus(string Id, bool Online, int Shards, bool SameConfig, ServerState State = ServerState.Working,
    int Devices = 0, string Url = "", string Version = "", DateTimeOffset? LastSeen = null)
{
    /// <summary>After this time, a server that is gone is taken for one that was given up.</summary>
    public static readonly TimeSpan GivenUp = TimeSpan.FromDays(7);

    public bool IsExpected(DateTimeOffset now) => State is ServerState.Working or ServerState.NoLink || LastSeen > now - GivenUp;
}

/// <summary>Alarms about the monitoring servers themselves. Where other alarms name a device, these name the server.</summary>
public static class ServerAlarms
{
    public const string Rule = "server-failed";
    public const string Prefix = "server:";

    public static string IdOf(string server) => Prefix + server;
    public static bool Is(string device) => device.StartsWith(Prefix, StringComparison.Ordinal);
    public static string NameOf(string device) => device[Prefix.Length..];
}

/// <summary>What a screen wants to follow. Status of every device is always included.</summary>
public sealed record WatchRequest
{
    /// <summary>Metrics wanted from every device.</summary>
    public List<string> Metrics { get; init; } = [];

    /// <summary>Devices whose every metric is wanted.</summary>
    public List<string> Devices { get; init; } = [];
}

/// <summary>One line of the live stream. It is sent every second, so silence means the link is lost.</summary>
public sealed record LiveUpdate
{
    public required string Node { get; init; }
    public DateTimeOffset Time { get; init; }

    /// <summary>True for the first update, which replaces everything known before.</summary>
    public bool Full { get; init; }
    public bool DatabaseOnline { get; init; }
    public required string ConfigVersion { get; init; }

    /// <summary>Problems in the latest files. If any are errors, the previous configuration is still running.</summary>
    public List<string>? ConfigIssues { get; init; }
    public List<NodeStatus>? Nodes { get; init; }

    /// <summary>Only devices that changed.</summary>
    public List<DeviceStatus> Devices { get; init; } = [];
    public List<string> Removed { get; init; } = [];

    /// <summary>Between servers only: recent traps that combined alerts wait for.</summary>
    public List<TrapSeen>? Traps { get; init; }

    /// <summary>All open alarms, or null if nothing changed.</summary>
    public List<Alarm>? Alarms { get; init; }
}

/// <summary>Acknowledges several alarms at once.</summary>
public sealed record AcknowledgeRequest(List<Guid> Alarms);

public enum EventKind { State, Connection, Trap, AlarmRaised, AlarmCleared, AlarmAcknowledged, Change, Log }

/// <summary>One line of the event history.</summary>
public sealed record EventItem
{
    public DateTimeOffset Time { get; init; }

    /// <summary>Empty for a trap from an unknown sender and for changes that are not about one device.</summary>
    public string Device { get; init; } = "";
    public EventKind Kind { get; init; }
    public string Text { get; init; } = "";

    /// <summary>The metric, trap OID, alarm rule or logging program it came from.</summary>
    public string Source { get; init; } = "";
    public string Instance { get; init; } = "";
    public double? Value { get; init; }

    /// <summary>How often it happened between Time and LastTime.</summary>
    public int Count { get; init; } = 1;
    public DateTimeOffset? LastTime { get; init; }
    public string? Severity { get; init; }
    public string? User { get; init; }
    public Dictionary<string, string>? Detail { get; init; }
}

public sealed record EventQuery
{
    public string? Device { get; init; }
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }

    /// <summary>Empty means all.</summary>
    public List<EventKind> Kinds { get; init; } = [];
    public string? Search { get; init; }

    /// <summary>Only these devices; null means all.</summary>
    public List<string>? Devices { get; init; }

    /// <summary>Of the log messages, only those of this level or worse. 0 is the worst.</summary>
    public int? LogLevel { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 200;
}

public sealed record EventPage(List<EventItem> Items, bool More);

public sealed record AlertTestRequest(AlarmRuleDef Rule, double Days);
public sealed record PatternTestRequest(PatternRuleDef Rule, double Days);

/// <summary>A trap or log message that a combined alert waits for, passed between servers.</summary>
public sealed record TrapSeen(Guid Id, string Device, string Oid, DateTimeOffset Time);
public sealed record Firing(string Device, string Message, DateTimeOffset From, DateTimeOffset? To);

/// <summary>What an alert would have done with past readings. The newest firings come first.</summary>
public sealed record AlertTestResult(int Count, DateTimeOffset Since, int Devices, bool Partial, List<Firing> Firings);

public enum Role { Viewer, Operator, Engineer, Admin }

/// <summary>A page that someone made in the app. It is either their own or shared with everyone.</summary>
/// <param name="Version">0 for a new one. It rises with every change, so that nobody overwrites a colleague's.</param>
public sealed record SavedDashboard(Guid Id, string Name, string Owner, bool Shared, int Version, ViewDef View)
{
    public const int MaxName = 60, MaxPanes = 40, MaxColumns = 12;

    public bool CanChange(Role role, string user) => Shared ? role >= Role.Engineer : Owner == user;

    /// <summary>
    /// Why it cannot be saved, or null. Devices that no longer exist are no reason: the page then shows them no more,
    /// and its other panes can still be changed.
    /// </summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxName) return $"Give it a name of up to {MaxName} characters.";
        if (View is not { Columns: >= 1 and <= MaxColumns, Widgets: { Count: <= MaxPanes } widgets }) return $"A dashboard has at most {MaxPanes} panes in {MaxColumns} columns.";
        foreach (var w in widgets)
        {
            if (w is not { Title: not null, TileMetrics: not null, Instances: not null, Match: { Types: not null, Sites: not null, Tags: not null, Devices: not null } }
                || !Enum.IsDefined(w.Type) || !Enum.IsDefined(w.GroupBy)) return "A pane is not valid.";
            if (w.NeedsMetric() && string.IsNullOrWhiteSpace(w.Metric)) return "Choose a reading for every pane.";
            if (w.ColumnSpan < 1 || w.ColumnSpan > View.Columns || w.RowSpan is < 1 or > 12) return "A pane is too large or too small.";
            if (w.Min >= w.Max) return "The lowest value must be below the highest one.";
            if (w.RangeMinutes is not (> 0 and <= 60 * 24 * 800)) return "The period is not valid.";
            if (w.LogLevel is not null && !LogText.Levels.Contains(w.LogLevel)) return "The level is not valid.";
        }
        return null;
    }
}
public sealed record LoginRequest(string Name, string Password);
public sealed record LoginResponse(string Token, string Name, Role Role, DateTimeOffset ExpiresAt, bool Company = false);
public sealed record PasswordChange(string Current, string New);

/// <summary>Ways to sign in besides a name and password.</summary>
public sealed record SignInOptions(CompanySignInInfo? Company);
public sealed record CompanySignInInfo(string Name, string AuthorizeUrl, string ClientId, string Scopes, string RedirectUri);

/// <summary>The code that the company's sign-in page gave to the app, and the app's proof that it asked for it.</summary>
public sealed record CompanyLogin(string Code, string Verifier, string Nonce, string RedirectUri);
public sealed record UserRequest(string? Password, Role Role, bool Disabled);

/// <param name="Company">Signs in with the company account, which also decides the role.</param>
public sealed record UserInfo(string Name, Role Role, bool Disabled, bool Company = false, bool Locked = false, DateTimeOffset? LastLogin = null);

public sealed record DeviceSettings(DeviceOverride Values, bool FromFile);
public sealed record DiscoveryRequest(string Device);

/// <summary>A network that discovery may contact, such as 192.168.1.0/24.</summary>
public sealed record AllowedNetwork(string Network);
public sealed record FoundDevice(string Key, string Name, string? Address, string? Description, string Icon,
    bool AnswersSnmp, string? ExistingId, string? Note);
public sealed record DiscoveryStatus
{
    public bool Running { get; init; }
    public string Root { get; init; } = "";
    public string Message { get; init; } = "";
    public int Found { get; init; }

    /// <summary>True when the devices are waiting for approval.</summary>
    public bool NeedsApproval { get; init; }
    public List<FoundDevice> Devices { get; init; } = [];
    public List<string> Warnings { get; init; } = [];

    /// <summary>The schedule in words, or "off".</summary>
    public string Schedule { get; init; } = "off";
    public DateTimeOffset? NextRun { get; init; }
    public bool OnPortUp { get; init; }
    public List<DiscoveryRun> History { get; init; } = [];
}

public enum DiscoveryReason { Manual, PortUp, Schedule }
public sealed record DiscoveryRun(DateTimeOffset StartedAt, DiscoveryReason Reason, string Root, int Found, int Added, string Message);

/// <summary>Attributes that discovery puts on the devices it adds.</summary>
public static class DiscoveryAttributes
{
    public const string From = "discoveredFrom", At = "discoveredAt", Chassis = "chassis", Icon = "icon", Description = "description";

    /// <summary>Type to use once an engineer approves the device.</summary>
    public const string Awaiting = "awaitingApprovalAs";
}

/// <summary>The part of the configuration that screens need. It never contains credentials.</summary>
public sealed record UiConfig
{
    public required string Version { get; init; }
    public required string SystemName { get; init; }
    public List<SeverityDef> Severities { get; init; } = [];
    public List<DeviceTypeDef> DeviceTypes { get; init; } = [];
    public List<SiteDef> Sites { get; init; } = [];
    public List<ViewDef> Views { get; init; } = [];
    public Dictionary<string, string> Icons { get; init; } = [];
    public List<string> CredentialIds { get; init; } = [];
    public List<LinkDef> Links { get; init; } = [];
    public List<AlarmRuleDef> AlarmRules { get; init; } = [];

    /// <summary>Rules created in the app, which can be edited there. The rest come from files.</summary>
    public List<string> EditableRules { get; init; } = [];
    public List<TrapRuleDef> TrapRules { get; init; } = [];
    public List<string> EditableTrapRules { get; init; } = [];
    public List<PatternRuleDef> PatternRules { get; init; } = [];
    public List<string> EditablePatternRules { get; init; } = [];
    public List<ChannelInfo> Channels { get; init; } = [];

    /// <summary>Networks that discovery may contact, and those of them that were allowed in the app.</summary>
    public List<string> AllowedNetworks { get; init; } = [];
    public List<string> RemovableNetworks { get; init; } = [];
}

public sealed record HistoryPoint(DateTimeOffset Time, double Value);
public sealed record HistorySeries(string Device, string Instance, List<HistoryPoint> Points);
/// <summary>A channel without its addresses or secrets.</summary>
public sealed record ChannelInfo(string Id, string Name, ChannelType Type);

public static class NmsJson
{
    public static readonly JsonSerializerOptions Options = Configure(new(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        return options;
    }
}
