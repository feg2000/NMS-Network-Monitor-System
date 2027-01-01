using YamlDotNet.Serialization;

namespace NetworkMonitor.Core.Configuration;

/// <summary>
/// The merged configuration. Any YAML file may contain any of these sections;
/// lists from all files are concatenated, and "system" may appear only once.
/// </summary>
public sealed class NmsConfig
{
    public SystemConfig? System { get; set; }
    public List<SeverityDef> Severities { get; set; } = [];
    public List<CredentialDef> Credentials { get; set; } = [];
    public List<DeviceTypeDef> DeviceTypes { get; set; } = [];
    public List<SiteDef> Sites { get; set; } = [];
    public List<DeviceDef> Devices { get; set; } = [];
    public List<AlarmRuleDef> AlarmRules { get; set; } = [];
    public List<TrapRuleDef> TrapRules { get; set; } = [];
    public List<EventRuleDef> EventRules { get; set; } = [];
    public List<PatternRuleDef> PatternRules { get; set; } = [];
    public List<ViewDef> Views { get; set; } = [];
    public List<LinkDef> Links { get; set; } = [];

    /// <summary>Icon drawings by name, as SVG path data on a 24 x 24 grid.</summary>
    public Dictionary<string, string> Icons { get; set; } = [];

    public List<ChannelDef> NotificationChannels { get; set; } = [];
    public List<NotificationRuleDef> NotificationRules { get; set; } = [];

    /// <summary>Devices as written in the files, before overrides.</summary>
    [YamlIgnore]
    public Dictionary<string, DeviceDef> BaseDevices { get; set; } = [];
}

public sealed class SystemConfig
{
    public string Name { get; set; } = "Network Monitor";
    public ClusterConfig Cluster { get; set; } = new();
    public PollingConfig Polling { get; set; } = new();
    public TrapListenerConfig Traps { get; set; } = new();
    public LogListenerConfig Logs { get; set; } = new();
    public StorageConfig Storage { get; set; } = new();
    public AlarmOptions Alarms { get; set; } = new();
    public DiscoveryConfig Discovery { get; set; } = new();
    public CompanySignInConfig? CompanySignIn { get; set; }
}

/// <summary>Sign-in with the company's accounts through OpenID Connect. Accounts with a password keep working.</summary>
public sealed class CompanySignInConfig
{
    /// <summary>Shown on the button.</summary>
    public string Name { get; set; } = "company account";

    /// <summary>Address of the provider, without /.well-known/openid-configuration.</summary>
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";

    /// <summary>Only if the provider requires one. Accepts ${env:NAME} or ${file:path}.</summary>
    public string? ClientSecret { get; set; }
    public string Scopes { get; set; } = "openid profile email";
    public string NameClaim { get; set; } = "preferred_username";

    /// <summary>Claim with the person's roles or groups.</summary>
    public string RoleClaim { get; set; } = "roles";

    /// <summary>For each role here, the values of the claim that give it. People without any have no access.</summary>
    public Dictionary<string, List<string>> Roles { get; set; } = [];

    /// <summary>Where the browser returns to on the operator's PC. Without a port, any free one is used.</summary>
    public string RedirectUri { get; set; } = "http://localhost";
}

public enum AddDiscovered { Automatic, Review }

/// <summary>Limits for walking the network from a root device.</summary>
public sealed class DiscoveryConfig
{
    /// <summary>Only addresses in these networks are ever contacted.</summary>
    public List<string> AllowedNetworks { get; set; } = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"];
    public int MaxDepth { get; set; } = 10;
    public int MaxDevices { get; set; } = 500;
    public int MaxConcurrent { get; set; } = 8;
    public double TimeoutSeconds { get; set; } = 2;

    /// <summary>Credential ids to try after the root device's own.</summary>
    public List<string> Credentials { get; set; } = [];

    /// <summary>Also use MAC and ARP tables, to find devices that do not report their links.</summary>
    public bool UseForwardingTables { get; set; } = true;

    /// <summary>Whether devices that answer SNMP are monitored at once or wait for approval.</summary>
    public AddDiscovered AddDevices { get; set; } = AddDiscovered.Automatic;

    /// <summary>Watch devices that do not answer SNMP with ping, if they answer that.</summary>
    public bool Ping { get; set; } = true;

    /// <summary>Look at a switch again when one of its ports comes up.</summary>
    public bool OnPortUp { get; set; } = true;

    /// <summary>Time a newly connected device gets to start and obtain an address.</summary>
    public double PortUpDelaySeconds { get; set; } = 30;
    public DiscoverySchedule Schedule { get; set; } = new();
}

/// <summary>Repeats discovery from the devices it was started from before.</summary>
public sealed class DiscoverySchedule
{
    /// <summary>"off", "hourly", "daily", "weekly", or a time such as 30m, 6h or 2d.</summary>
    public string Every { get; set; } = "off";

    /// <summary>Time of day. Shorter intervals are counted from it.</summary>
    public string At { get; set; } = "02:00";

    /// <summary>Used by "weekly".</summary>
    public DayOfWeek Day { get; set; } = DayOfWeek.Sunday;

    /// <summary>Time zone name; empty uses the server's own.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Extra devices to start from.</summary>
    public List<string> Roots { get; set; } = [];
}

public sealed class AlarmOptions
{
    public bool KeepClearedUntilAcknowledged { get; set; } = true;

    /// <summary>Wait before notifying, so brief faults and side effects of a bigger outage are not sent.</summary>
    public double NotifyDelaySeconds { get; set; } = 10;
}

/// <summary>
/// Settings shared by all servers. Each server's own id, address, database connection and
/// secrets come from its environment, not from these files.
/// </summary>
public sealed class ClusterConfig
{
    /// <summary>Number of device groups that are spread over the servers.</summary>
    public int Shards { get; set; } = 64;
    public double HeartbeatSeconds { get; set; } = 2;

    /// <summary>How long after its last heartbeat a server's devices move to the others.</summary>
    public double LeaseSeconds { get; set; } = 10;
}

public sealed class PollingConfig
{
    public double IntervalSeconds { get; set; } = 10;
    public double TimeoutSeconds { get; set; } = 2;
    public int Retries { get; set; } = 1;
    public int MaxConcurrent { get; set; } = 256;

    /// <summary>Failed polls in a row before a device counts as unreachable.</summary>
    public int FailuresBeforeDown { get; set; } = 2;
}

public sealed class TrapListenerConfig
{
    public bool Enabled { get; set; } = true;
    public string Address { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 162;
}

/// <summary>Receives the devices' own log messages (syslog over UDP).</summary>
public sealed class LogListenerConfig
{
    public bool Enabled { get; set; }
    public string Address { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 514;

    /// <summary>Less important messages are ignored: emergency, alert, critical, error, warning, notice, info or debug.</summary>
    public string Level { get; set; } = "notice";

    /// <summary>Different messages kept from one device in a minute. More are only counted.</summary>
    public int MaxPerMinute { get; set; } = 100;
}

public sealed class StorageConfig
{
    /// <summary>Retention of individual readings.</summary>
    public double RawRetentionDays { get; set; } = 14;

    /// <summary>Retention of the 5-minute minimum, average and maximum.</summary>
    public double SummaryRetentionDays { get; set; } = 730;
    public double AlarmRetentionDays { get; set; } = 730;

    /// <summary>Retention of traps, state changes and lost connections.</summary>
    public double EventRetentionDays { get; set; } = 90;
    public double LogRetentionDays { get; set; } = 30;

    /// <summary>Readings held in memory while the database is unreachable. The oldest are dropped first.</summary>
    public int BufferedReadings { get; set; } = 2_000_000;
}

public sealed class SeverityDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Rank { get; set; }
    public string Color { get; set; } = "#808080";
}

public enum SnmpVersion { V1, V2c, V3 }
public enum SnmpAuth { None, Md5, Sha1, Sha256, Sha384, Sha512 }
public enum SnmpPrivacy { None, Des, Aes128, Aes192, Aes256 }

public sealed class CredentialDef
{
    public string Id { get; set; } = "";
    public SnmpVersion Version { get; set; } = SnmpVersion.V2c;

    // Secrets accept ${env:NAME} or ${file:path} so they can stay out of the YAML.
    public string? Community { get; set; }
    public string? User { get; set; }
    public SnmpAuth Auth { get; set; }
    public string? AuthPassphrase { get; set; }
    public SnmpPrivacy Privacy { get; set; }
    public string? PrivacyPassphrase { get; set; }
}

public enum Protocol { Snmp, OpenMetrics, Ping }
public enum MetricKind { Gauge, Counter, State }
public enum Health { Unknown, Ok, Warning, Critical }

public sealed class DeviceTypeDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "device";
    public Protocol Protocol { get; set; } = Protocol.Snmp;
    public int Port { get; set; } = 161;

    /// <summary>HTTP path, used only by the OpenMetrics protocol.</summary>
    public string Path { get; set; } = "/metrics";
    public double? IntervalSeconds { get; set; }

    /// <summary>The device's own web page; {address} is replaced.</summary>
    public string? SettingsUrl { get; set; }

    /// <summary>Rules that recognise this type from an SNMP query. Any one may match.</summary>
    public List<IdentifyDef> Identify { get; set; } = [];
    public List<MetricDef> Metrics { get; set; } = [];
}

/// <summary>When both fields are given, both must match.</summary>
public sealed class IdentifyDef
{
    /// <summary>sysObjectID prefix; the longest match wins.</summary>
    public string? SysObjectId { get; set; }

    /// <summary>Regular expression tested against sysDescr, ignoring case.</summary>
    public string? SysDescr { get; set; }
}

public sealed class MetricDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public MetricKind Kind { get; set; } = MetricKind.Gauge;

    /// <summary>SNMP source. For a table, this is the column OID.</summary>
    public string? Oid { get; set; }
    public bool Table { get; set; }

    /// <summary>Column OID that supplies readable row names, such as ifName.</summary>
    public string? InstanceNameOid { get; set; }

    /// <summary>OpenMetrics source: sample name, plus labels that must match.</summary>
    public string? Sample { get; set; }
    public Dictionary<string, string> Labels { get; set; } = [];

    /// <summary>OpenMetrics label that identifies the instance.</summary>
    public string? InstanceLabel { get; set; }

    // Counters are converted to a per-second rate before scaling.
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }
    public string Unit { get; set; } = "";
    public int Decimals { get; set; } = 1;

    /// <summary>Whether to keep history. Live values and alarms work either way.</summary>
    public bool History { get; set; } = true;

    /// <summary>A reading is stored only when it differs from the last stored one by more than this.</summary>
    public double Deadband { get; set; }

    /// <summary>An unchanged value is still stored this often, which shows the device was being read.</summary>
    public double StoreAtLeastEverySeconds { get; set; } = 300;
    public Dictionary<int, StateDef> States { get; set; } = [];

    /// <summary>Whether changes of a state are listed in the event history. Turn it off for routine changes.</summary>
    public bool Events { get; set; } = true;
}

public sealed class StateDef
{
    public string Name { get; set; } = "";
    public Health Health { get; set; } = Health.Unknown;
}

public sealed class SiteDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Parent { get; set; }
    public Dictionary<string, string> Attributes { get; set; } = [];
}

public sealed class DeviceDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>A device type id, or "auto" to use the type recognised over SNMP.</summary>
    public string Type { get; set; } = "";
    public string? Site { get; set; }
    public string Address { get; set; } = "";
    public int? Port { get; set; }
    public string? Credential { get; set; }

    /// <summary>Upstream device; its outage can suppress this device's alarms.</summary>
    public string? Parent { get; set; }
    public bool Enabled { get; set; } = true;
    public double? IntervalSeconds { get; set; }
    public string? SettingsUrl { get; set; }
    public List<string> Tags { get; set; } = [];
    public Dictionary<string, string> Attributes { get; set; } = [];

    /// <summary>Turns this entry into a template; {n} or {n:00} is replaced in text fields.</summary>
    public RepeatDef? Repeat { get; set; }
}

/// <summary>Only changed fields are set. An empty string removes an optional value.</summary>
public sealed class DeviceOverride
{
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Site { get; set; }
    public string? Address { get; set; }
    public int? Port { get; set; }
    public string? Credential { get; set; }
    public double? IntervalSeconds { get; set; }
    public bool? Enabled { get; set; }
    public string? SettingsUrl { get; set; }
    public List<string>? Tags { get; set; }
}

/// <summary>A cable or radio link between two devices.</summary>
public sealed class LinkDef
{
    public string From { get; set; } = "";
    public string FromPort { get; set; } = "";
    public string To { get; set; } = "";
    public string ToPort { get; set; } = "";
}

public sealed class RepeatDef
{
    public int From { get; set; } = 1;
    public int To { get; set; } = 1;

    /// <summary>Added to the port for each device after the first.</summary>
    public int PortStep { get; set; }
}

/// <summary>Values within one list are alternatives; different lists must all match.</summary>
public sealed class MatchDef
{
    public List<string> Types { get; set; } = [];
    public List<string> Sites { get; set; } = [];
    public List<string> Tags { get; set; } = [];

    /// <summary>Device ids; * is a wildcard.</summary>
    public List<string> Devices { get; set; } = [];
}

public enum Comparison { Above, Below, Equal, NotEqual }

public enum Combine { All, Any }

public sealed class AlarmConditionDef
{
    public string Metric { get; set; } = "";

    /// <summary>One table row, such as a port name. Without it, rows are checked separately.</summary>
    public string? Instance { get; set; }
    public Comparison When { get; set; } = Comparison.Above;
    public double Value { get; set; }

    /// <summary>Optional separate clearing threshold, to stop alarms flapping.</summary>
    public double? ClearValue { get; set; }

    /// <summary>With WithinMinutes: the condition has to become true this often within that time.</summary>
    public int? Times { get; set; }
    public double? WithinMinutes { get; set; }

    public bool Counts() => Times is > 1 && WithinMinutes is > 0;
}

public enum ChannelType { Desktop, Email, Webhook }

public sealed class ChannelDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ChannelType Type { get; set; } = ChannelType.Desktop;

    // Email
    public List<string> To { get; set; } = [];
    public string? From { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public bool SmtpTls { get; set; } = true;
    public string? User { get; set; }
    public string? Password { get; set; }

    /// <summary>Webhook address. May be a ${env:NAME} secret, because such addresses often contain a key.</summary>
    public string? Url { get; set; }
}

public enum AlarmEvent { Raised, Cleared, Acknowledged }

/// <summary>Sends matching alarms from any rule to channels.</summary>
public sealed class NotificationRuleDef
{
    public string Id { get; set; } = "";
    public MatchDef Match { get; set; } = new();

    /// <summary>Severity ids; empty means all.</summary>
    public List<string> Severities { get; set; } = [];
    public List<AlarmEvent> On { get; set; } = [AlarmEvent.Raised, AlarmEvent.Cleared];
    public List<string> Channels { get; set; } = [];
}

public sealed class AlarmRuleDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public MatchDef Match { get; set; } = new();

    // Shorthand for a rule with a single condition; use either this or Conditions.
    public string? Metric { get; set; }
    public Comparison When { get; set; } = Comparison.Above;
    public double Value { get; set; }
    public double? ClearValue { get; set; }

    public List<AlarmConditionDef> Conditions { get; set; } = [];
    public Combine Combine { get; set; } = Combine.All;
    public double ForSeconds { get; set; }
    public string Severity { get; set; } = "";

    /// <summary>Notification channels for this rule, in addition to any notification rules.</summary>
    public List<string> Notify { get; set; } = [];

    public IReadOnlyList<AlarmConditionDef> AllConditions() => Metric is null
        ? Conditions
        : [new() { Metric = Metric, When = When, Value = Value, ClearValue = ClearValue }];
    public string Message { get; set; } = "{device}: {rule}";

    /// <summary>
    /// The rows are switch ports. Empty ports are ignored: a port counts as used when a device is known
    /// on it or it worked before. The alarm is combined with alarms about the device on that port.
    /// </summary>
    public bool SwitchPorts { get; set; }

    /// <summary>With SwitchPorts, the message when the device on the port is known. Adds {connected}.</summary>
    public string ConnectedMessage { get; set; } = "{connected} disconnected from {device}, port {instance}";
    public bool SuppressWhenParentDown { get; set; } = true;
}

public sealed class TrapRuleDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public MatchDef Match { get; set; } = new();
    public string Oid { get; set; } = "";

    /// <summary>Instead of a trap, a log message that contains this text.</summary>
    public string? LogText { get; set; }
    public string? Severity { get; set; }
    public List<string> Notify { get; set; } = [];

    /// <summary>Varbind OID whose value separates alarms on the same device, such as ifIndex.</summary>
    public string? InstanceOid { get; set; }

    /// <summary>With WithinMinutes: raise the alarm only when the trap arrives this often within that time.</summary>
    public int? Times { get; set; }
    public double? WithinMinutes { get; set; }

    /// <summary>Read the device at once instead of waiting for its next poll.</summary>
    public bool Poll { get; set; }

    /// <summary>Id of the trap rule whose alarm this trap clears.</summary>
    public string? Clears { get; set; }
    public string Message { get; set; } = "{device}: {rule}";
}

/// <summary>Raises an alarm when several things happen close together, also on different devices.</summary>
public sealed class PatternRuleDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<PatternStepDef> Steps { get; set; } = [];
    public double WithinMinutes { get; set; } = 5;

    /// <summary>The steps have to begin in the order in which they are listed.</summary>
    public bool InOrder { get; set; }

    /// <summary>A reading that began earlier also counts, as long as it is still true.</summary>
    public bool CountOngoing { get; set; } = true;
    public string Severity { get; set; } = "";
    public List<string> Notify { get; set; } = [];

    /// <summary>Placeholders: {rule} {steps}</summary>
    public string Message { get; set; } = "{rule} ({steps})";
}

/// <summary>A trap, a log message, or a reading that becomes true. "reachable" with value 0 is a lost connection.</summary>
public sealed class PatternStepDef
{
    public string Device { get; set; } = "";
    public string? Oid { get; set; }

    /// <summary>A log message that contains this text.</summary>
    public string? LogText { get; set; }
    public string? Metric { get; set; }
    public string? Instance { get; set; }
    public Comparison When { get; set; } = Comparison.Equal;
    public double Value { get; set; }

    /// <summary>Words used in messages instead of the default description.</summary>
    public string? Label { get; set; }
}

public enum NmsEvent { DeviceDiscovered, ServerFailed }

/// <summary>Raises an alarm for something the system itself noticed. A new device stays until acknowledged, a failed server until it is back.</summary>
public sealed class EventRuleDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public NmsEvent Event { get; set; } = NmsEvent.DeviceDiscovered;
    public MatchDef Match { get; set; } = new();
    public string Severity { get; set; } = "";
    public List<string> Notify { get; set; } = [];

    /// <summary>Placeholders: {device} {address} {site} {parent} {port}, or {server} for a failed server.</summary>
    public string? Message { get; set; }

    public string Text() => Message ?? (Event == NmsEvent.ServerFailed ? "Server {server} is not responding" : "New device {device} on {parent}, port {port}");
}

public enum ViewType { Dashboard, Map, Alarms, Devices, Events }
public enum WidgetType { Stat, Gauge, Chart, Table, AlarmList, DeviceOverview, Topology, Logs }
public enum DeviceGrouping { None, Site, Type, Tag, Status }

public sealed class ViewDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public int Order { get; set; } = 100;
    public ViewType Type { get; set; } = ViewType.Dashboard;
    public MatchDef Match { get; set; } = new();

    public int Columns { get; set; } = 4;
    public List<WidgetDef> Widgets { get; set; } = [];

    // Maps use their own coordinate space and are scaled to fit the window.
    public double Width { get; set; } = 1000;
    public double Height { get; set; } = 600;
    public List<MapPathDef> Paths { get; set; } = [];
    public List<MapNodeDef> Nodes { get; set; } = [];
    public List<MapVehiclesDef> Vehicles { get; set; } = [];
}

public sealed class WidgetDef
{
    public string Title { get; set; } = "";
    public WidgetType Type { get; set; } = WidgetType.Stat;
    public MatchDef Match { get; set; } = new();
    public string? Metric { get; set; }

    /// <summary>Only these rows of a table, such as port names. Empty means all.</summary>
    public List<string> Instances { get; set; } = [];
    public int ColumnSpan { get; set; } = 1;
    public int RowSpan { get; set; } = 1;
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double RangeMinutes { get; set; } = 15;

    /// <summary>Logs: only messages that contain this text, and only this level or worse.</summary>
    public string? LogText { get; set; }
    public string? LogLevel { get; set; }

    // Device overview: one tile per matching device, with connected/total counts per group.
    public DeviceGrouping GroupBy { get; set; } = DeviceGrouping.Site;

    /// <summary>Metric ids shown on each tile; a tile skips those its device type lacks.</summary>
    public List<string> TileMetrics { get; set; } = [];
    public bool ShowDisabled { get; set; }

    /// <summary>Topology: write the port name at each end of a link.</summary>
    public bool ShowPorts { get; set; } = true;

    public bool NeedsMetric() => Type is WidgetType.Stat or WidgetType.Gauge or WidgetType.Chart or WidgetType.Table;
    public bool Shows(string instance) => Instances.Count == 0 || Instances.Any(i => PortNames.Same(i, instance));
}

public sealed class MapPathDef
{
    public string Id { get; set; } = "";
    public string Color { get; set; } = "#607D8B";
    public double Thickness { get; set; } = 6;
    public bool Closed { get; set; }

    /// <summary>Points as [x, y] pairs.</summary>
    public List<List<double>> Points { get; set; } = [];
}

/// <summary>Shows one site or one device at a fixed position.</summary>
public sealed class MapNodeDef
{
    public string? Site { get; set; }
    public string? Device { get; set; }
    public string? Label { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>Moves matching devices along a path using a position metric.</summary>
public sealed class MapVehiclesDef
{
    public MatchDef Match { get; set; } = new();
    public string Path { get; set; } = "";
    public string PositionMetric { get; set; } = "";

    /// <summary>Metric value that corresponds to the end of the path.</summary>
    public double PositionMax { get; set; } = 100;
}
