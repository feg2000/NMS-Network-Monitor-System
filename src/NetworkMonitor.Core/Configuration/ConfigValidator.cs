using System.Text.RegularExpressions;

namespace NetworkMonitor.Core.Configuration;

/// <summary>Checks ids, cross-references and ranges so mistakes are reported before a config goes live.</summary>
public static partial class ConfigValidator
{
    /// <summary>Metric published by the collector for every device: 1 when reachable, 0 when not.</summary>
    public const string ReachableMetric = "reachable";
    public const string AutoType = "auto";

    /// <summary>Type of discovered devices that are drawn but not polled.</summary>
    public const string UnmanagedType = "unmanaged";

    /// <summary>Type of devices that are only checked with ping.</summary>
    public const string PingType = "ping";

    public static List<ConfigIssue> Validate(NmsConfig c)
    {
        var issues = new List<ConfigIssue>();
        void Error(string source, string message) => issues.Add(new(IssueLevel.Error, source, message));
        void Warn(string source, string message) => issues.Add(new(IssueLevel.Warning, source, message));

        HashSet<string> Ids(string section, IEnumerable<string> ids)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) Error(section, "An entry has no id.");
                else if (!seen.Add(id)) Error(section, $"Duplicate id '{id}'.");
            }
            return seen;
        }

        void Reference(string source, string kind, string? id, HashSet<string> known, bool required = false)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                if (required) Error(source, $"A {kind} is required.");
            }
            else if (!known.Contains(id)) Error(source, $"Unknown {kind} '{id}'.");
        }

        var severities = Ids("severities", c.Severities.Select(x => x.Id));
        var credentials = Ids("credentials", c.Credentials.Select(x => x.Id));
        var types = Ids("deviceTypes", c.DeviceTypes.Select(x => x.Id));
        var sites = Ids("sites", c.Sites.Select(x => x.Id));
        var devices = Ids("devices", c.Devices.Select(x => x.Id));
        Ids("alarmRules", c.AlarmRules.Select(x => x.Id));
        var trapRules = Ids("trapRules", c.TrapRules.Select(x => x.Id));
        var channels = Ids("notificationChannels", c.NotificationChannels.Select(x => x.Id));
        Ids("notificationRules", c.NotificationRules.Select(x => x.Id));
        Ids("eventRules", c.EventRules.Select(x => x.Id).Concat(c.AlarmRules.Select(x => x.Id)).Concat(c.TrapRules.Select(x => x.Id)).Distinct());
        Ids("views", c.Views.Select(x => x.Id));
        var typesById = c.DeviceTypes.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        var metrics = c.DeviceTypes.SelectMany(t => t.Metrics).Select(m => m.Id).Append(ReachableMetric).ToHashSet();

        void Match(string source, MatchDef match)
        {
            foreach (var t in match.Types) Reference(source, "device type", t, types);
            foreach (var s in match.Sites) Reference(source, "site", s, sites);
            foreach (var d in match.Devices.Where(d => !d.Contains('*'))) Reference(source, "device", d, devices);
        }

        var system = c.System ?? new SystemConfig();
        if (system.Cluster.Shards is < 1 or > 1024) Error("system.cluster", "shards must be between 1 and 1024.");
        if (system.Cluster.HeartbeatSeconds <= 0 || system.Cluster.LeaseSeconds < system.Cluster.HeartbeatSeconds * 3)
            Error("system.cluster", "heartbeatSeconds must be above 0, and leaseSeconds at least three times as long.");
        if (system.Polling.IntervalSeconds <= 0 || system.Polling.TimeoutSeconds <= 0)
            Error("system.polling", "intervalSeconds and timeoutSeconds must be above 0.");
        if (system.Polling.MaxConcurrent < 1 || system.Polling.FailuresBeforeDown < 1 || system.Polling.Retries < 0)
            Error("system.polling", "maxConcurrent and failuresBeforeDown must be at least 1, and retries at least 0.");
        if (!ValidPort(system.Traps.Port)) Error("system.traps", $"Invalid port {system.Traps.Port}.");
        if (!ValidPort(system.Logs.Port)) Error("system.logs", $"Invalid port {system.Logs.Port}.");
        if (!LogText.Levels.Contains(system.Logs.Level)) Error("system.logs", $"Unknown level '{system.Logs.Level}'. Use {string.Join(", ", LogText.Levels)}.");
        if (system.Logs.MaxPerMinute < 1) Error("system.logs", "maxPerMinute must be at least 1.");
        if (system.Storage.RawRetentionDays < 1 || system.Storage.SummaryRetentionDays < 1 || system.Storage.AlarmRetentionDays < 1 || system.Storage.EventRetentionDays < 1 || system.Storage.LogRetentionDays < 1)
            Error("system.storage", "Retention must be at least 1 day.");
        if (system.Storage.BufferedReadings < 1000) Error("system.storage", "bufferedReadings must be at least 1000.");

        var discovery = system.Discovery;
        foreach (var network in discovery.AllowedNetworks.Where(n => !System.Net.IPNetwork.TryParse(n, out _)))
            Error("system.discovery", $"'{network}' is not a valid network such as 10.20.0.0/16.");
        if (discovery.PortUpDelaySeconds < 0) Error("system.discovery", "portUpDelaySeconds cannot be negative.");
        if (ScheduleTimes.Problem(discovery.Schedule) is { } problem) Error("system.discovery.schedule", problem);
        foreach (var id in discovery.Schedule.Roots) Reference("system.discovery.schedule", "device", id, devices);
        foreach (var id in discovery.Credentials) Reference("system.discovery", "credential", id, credentials);
        if (discovery.MaxDepth < 0 || discovery.MaxDevices < 1 || discovery.MaxConcurrent < 1 || discovery.TimeoutSeconds <= 0)
            Error("system.discovery", "maxDepth cannot be negative, and the other limits must be above 0.");

        if (system.CompanySignIn is { } signIn)
        {
            const string source = "system.companySignIn";
            if (!Uri.TryCreate(signIn.Authority, UriKind.Absolute, out var authority) || authority.Scheme != "https" && !(authority.Scheme == "http" && authority.IsLoopback))
                Error(source, "authority must be an https address.");
            if (string.IsNullOrWhiteSpace(signIn.ClientId)) Error(source, "clientId is required.");
            if (!signIn.Scopes.Split(' ').Contains("openid")) Error(source, "scopes must include openid.");
            if (!Uri.TryCreate(signIn.RedirectUri, UriKind.Absolute, out var redirect) || redirect.Scheme != "http" || !redirect.IsLoopback)
                Error(source, "redirectUri must be an address on the operator's PC, such as http://localhost.");
            if (signIn.Roles.Values.All(v => v.Count == 0)) Error(source, "roles is required. Without it, nobody could sign in.");
            foreach (var role in signIn.Roles.Keys.Where(r => !Enum.GetNames<Role>().Contains(r, StringComparer.OrdinalIgnoreCase)))
                Error(source, $"Unknown role '{role}'. Use viewer, operator, engineer or admin.");
            if (IsPlainText(signIn.ClientSecret)) Warn(source, "clientSecret is stored in plain text; use ${env:NAME} or ${file:path}.");
        }

        foreach (var s in c.Severities.Where(s => !HexColor().IsMatch(s.Color)))
            Error($"severities.{s.Id}", $"'{s.Color}' is not a #RRGGBB colour.");

        foreach (var cred in c.Credentials) Credential(cred);

        foreach (var t in c.DeviceTypes)
        {
            var source = $"deviceTypes.{t.Id}";
            Ids($"{source}.metrics", t.Metrics.Select(m => m.Id));
            if (!ValidPort(t.Port)) Error(source, $"Invalid port {t.Port}.");
            if (t.IntervalSeconds <= 0) Error(source, "intervalSeconds must be above 0.");
            if (t.Id is AutoType or UnmanagedType) Error(source, $"'{t.Id}' is a reserved type id.");
            if (!c.Icons.ContainsKey(t.Icon) && t.Id != PingType) Warn(source, $"Icon '{t.Icon}' is not defined, so a plain one is used.");
            foreach (var i in t.Identify)
            {
                if (i.SysObjectId is null && i.SysDescr is null)
                    Error(source, "An identify rule needs sysObjectId or sysDescr.");
                if (i.SysObjectId is not null && !IsOid(i.SysObjectId))
                    Error(source, $"'{i.SysObjectId}' is not a valid OID.");
                if (i.SysDescr is not null && !IsRegex(i.SysDescr))
                    Error(source, $"'{i.SysDescr}' is not a valid regular expression.");
            }
            foreach (var m in t.Metrics)
            {
                var ms = $"{source}.{m.Id}";
                if (m.Id == ReachableMetric) Error(ms, $"'{ReachableMetric}' is a built-in metric id.");
                if (t.Protocol == Protocol.Snmp && !IsOid(m.Oid)) Error(ms, $"'{m.Oid}' is not a valid OID.");
                if (m.InstanceNameOid is not null && !IsOid(m.InstanceNameOid))
                    Error(ms, $"'{m.InstanceNameOid}' is not a valid OID.");
                if (t.Protocol == Protocol.OpenMetrics && string.IsNullOrWhiteSpace(m.Sample))
                    Error(ms, "An OpenMetrics metric needs a 'sample' name.");
                if (m.Kind == MetricKind.State && m.States.Count == 0)
                    Error(ms, "A state metric needs a 'states' list.");
                if (m.Deadband < 0 || m.StoreAtLeastEverySeconds <= 0)
                    Error(ms, "deadband cannot be negative, and storeAtLeastEverySeconds must be above 0.");
                if (m.Decimals is < 0 or > 10) Error(ms, "decimals must be between 0 and 10.");
            }
        }

        foreach (var s in c.Sites) Reference($"sites.{s.Id}", "parent site", s.Parent, sites);
        Cycles("sites", c.Sites.Select(s => (s.Id, s.Parent)));

        foreach (var d in c.Devices)
        {
            var source = $"devices.{d.Id}";
            if (d.Type is not (AutoType or UnmanagedType)) Reference(source, "device type", d.Type, types, required: true);
            Reference(source, "site", d.Site, sites);
            Reference(source, "parent device", d.Parent, devices);
            Reference(source, "credential", d.Credential, credentials);
            if (string.IsNullOrWhiteSpace(d.Address) && d.Type != UnmanagedType) Error(source, "An address is required.");
            if (d.Port is { } port && !ValidPort(port)) Error(source, $"Invalid port {port}.");
            if (d.IntervalSeconds <= 0) Error(source, "intervalSeconds must be above 0.");
            if (d.Credential is null
                && (d.Type == AutoType || typesById.TryGetValue(d.Type, out var type) && type.Protocol == Protocol.Snmp))
                Error(source, "An SNMP device needs a credential.");
        }
        Cycles("devices", c.Devices.Select(d => (d.Id, d.Parent)));

        foreach (var l in c.Links)
        {
            Reference("links", "device", l.From, devices, required: true);
            Reference("links", "device", l.To, devices, required: true);
        }

        foreach (var r in c.AlarmRules)
        {
            var source = $"alarmRules.{r.Id}";
            Reference(source, "severity", r.Severity, severities, required: true);
            foreach (var id in r.Notify) Reference(source, "notification channel", id, channels);
            Match(source, r.Match);
            if (r.ForSeconds < 0) Error(source, "forSeconds cannot be negative.");
            if (r.Metric is not null && r.Conditions.Count > 0)
                Error(source, "Use either 'metric' or 'conditions', not both.");
            if (r.AllConditions().Count == 0) Error(source, "At least one condition is required.");
            foreach (var condition in r.AllConditions())
            {
                Reference(source, "metric", condition.Metric, metrics, required: true);
                if (Counting(condition.Times, condition.WithinMinutes) is { } wrong) Error(source, wrong);
                if (condition.ClearValue is not { } clear) continue;
                if (condition.When is Comparison.Equal or Comparison.NotEqual)
                    Error(source, "clearValue only applies to 'above' and 'below'.");
                else if (condition.When == Comparison.Above ? clear > condition.Value : clear < condition.Value)
                    Error(source, "clearValue is on the wrong side of value, so the alarm would clear immediately.");
            }
        }

        foreach (var r in c.TrapRules)
        {
            var source = $"trapRules.{r.Id}";
            if (r.LogText is null ? !IsOid(r.Oid) : r.Oid.Length > 0) Error(source, r.LogText is null ? $"'{r.Oid}' is not a valid OID." : "Use either oid or logText, not both.");
            if (r.LogText is not null && r.LogText.Trim().Length < 3) Error(source, "logText needs at least 3 characters, or it would fit almost anything.");
            if (r.InstanceOid is not null && !IsOid(r.InstanceOid))
                Error(source, $"'{r.InstanceOid}' is not a valid OID.");
            Reference(source, "trap rule", r.Clears, trapRules);
            if (Counting(r.Times, r.WithinMinutes) is { } wrong) Error(source, wrong);
            foreach (var id in r.Notify) Reference(source, "notification channel", id, channels);
            Reference(source, "severity", r.Severity, severities, required: r.Clears is null && !r.Poll);
            Match(source, r.Match);
        }

        Ids("patternRules", c.PatternRules.Select(x => x.Id));
        foreach (var r in c.PatternRules)
        {
            var source = $"patternRules.{r.Id}";
            Reference(source, "severity", r.Severity, severities, required: true);
            foreach (var id in r.Notify) Reference(source, "notification channel", id, channels);
            if (r.Steps.Count is < 2 or > 10) Error(source, "A combined alert needs 2 to 10 steps.");
            if (r.WithinMinutes is <= 0 or > 1440) Error(source, "withinMinutes must be above 0 and at most 1440, which is a day.");
            foreach (var step in r.Steps)
            {
                Reference(source, "device", step.Device, devices, required: true);
                if (new[] { step.Oid, step.Metric, step.LogText }.Count(x => x is not null) != 1) Error(source, "Each step needs one of metric, oid or logText.");
                if (step.LogText is not null && step.LogText.Trim().Length < 3) Error(source, "logText needs at least 3 characters, or it would fit almost anything.");
                if (step.Oid is not null && !IsOid(step.Oid)) Error(source, $"'{step.Oid}' is not a valid OID.");
                Reference(source, "metric", step.Metric, metrics);
            }
        }

        foreach (var r in c.EventRules)
        {
            var source = $"eventRules.{r.Id}";
            Reference(source, "severity", r.Severity, severities, required: true);
            foreach (var id in r.Notify) Reference(source, "notification channel", id, channels);
            Match(source, r.Match);
        }

        foreach (var ch in c.NotificationChannels)
        {
            var source = $"notificationChannels.{ch.Id}";
            if (ch.Type == ChannelType.Email && (ch.To.Count == 0 || string.IsNullOrEmpty(ch.From) || string.IsNullOrEmpty(ch.SmtpHost)))
                Error(source, "An email channel needs to, from and smtpHost.");
            if (ch.Type == ChannelType.Webhook && string.IsNullOrEmpty(ch.Url)) Error(source, "A webhook channel needs a url.");
            if (!ValidPort(ch.SmtpPort)) Error(source, $"Invalid smtpPort {ch.SmtpPort}.");
            if (IsPlainText(ch.Password)) Warn(source, "Password is stored in plain text; use ${env:NAME} or ${file:path}.");
        }
        foreach (var r in c.NotificationRules)
        {
            var source = $"notificationRules.{r.Id}";
            Match(source, r.Match);
            foreach (var id in r.Severities) Reference(source, "severity", id, severities);
            foreach (var id in r.Channels) Reference(source, "notification channel", id, channels);
            if (r.Channels.Count == 0) Error(source, "At least one channel is required.");
        }

        foreach (var v in c.Views) View(v);
        return issues;

        void Credential(CredentialDef cred)
        {
            var source = $"credentials.{cred.Id}";
            if (cred.Version != SnmpVersion.V3)
            {
                if (string.IsNullOrEmpty(cred.Community)) Error(source, "SNMP v1 and v2c need a community.");
                return;
            }

            if (string.IsNullOrEmpty(cred.User)) Error(source, "SNMP v3 needs a user.");
            if (cred.Auth != SnmpAuth.None && string.IsNullOrEmpty(cred.AuthPassphrase))
                Error(source, "authPassphrase is required when auth is set.");
            if (cred.Privacy != SnmpPrivacy.None && string.IsNullOrEmpty(cred.PrivacyPassphrase))
                Error(source, "privacyPassphrase is required when privacy is set.");
            if (cred.Privacy != SnmpPrivacy.None && cred.Auth == SnmpAuth.None)
                Error(source, "SNMP v3 privacy requires auth.");
            if (cred.Auth is SnmpAuth.Md5 or SnmpAuth.Sha1 || cred.Privacy == SnmpPrivacy.Des)
                Warn(source, "MD5, SHA-1 and DES are weak; use SHA-256 and AES if the equipment supports them.");
            if (IsPlainText(cred.AuthPassphrase) || IsPlainText(cred.PrivacyPassphrase))
                Warn(source, "Passphrase is stored in plain text; use ${env:NAME} or ${file:path}.");
        }

        void View(ViewDef v)
        {
            var source = $"views.{v.Id}";
            Match(source, v.Match);
            if (v.Columns < 1) Error(source, "columns must be at least 1.");
            foreach (var w in v.Widgets)
            {
                var ws = $"{source}.{w.Title}";
                Match(ws, w.Match);
                Reference(ws, "metric", w.Metric, metrics, required: w.NeedsMetric());
                if (w.LogLevel is not null && !LogText.Levels.Contains(w.LogLevel)) Error(ws, $"Unknown level '{w.LogLevel}'. Use {string.Join(", ", LogText.Levels)}.");
                foreach (var id in w.TileMetrics) Reference(ws, "tile metric", id, metrics);
                if (w.ColumnSpan < 1 || w.ColumnSpan > v.Columns || w.RowSpan < 1)
                    Error(ws, "columnSpan must fit within the view's columns, and rowSpan must be at least 1.");
                if (w.Min >= w.Max) Error(ws, "min must be below max.");
                if (w.RangeMinutes <= 0) Error(ws, "rangeMinutes must be above 0.");
            }

            if (v.Width <= 0 || v.Height <= 0) Error(source, "width and height must be above 0.");
            var paths = Ids($"{source}.paths", v.Paths.Select(p => p.Id));
            foreach (var p in v.Paths)
            {
                if (p.Points.Count < 2 || p.Points.Any(pt => pt.Count != 2))
                    Error($"{source}.{p.Id}", "A path needs at least two [x, y] points.");
                if (!HexColor().IsMatch(p.Color)) Error($"{source}.{p.Id}", $"'{p.Color}' is not a #RRGGBB colour.");
            }
            foreach (var n in v.Nodes)
            {
                if (n.Site is null == n.Device is null) Error(source, "A map node needs either a site or a device.");
                Reference(source, "site", n.Site, sites);
                Reference(source, "device", n.Device, devices);
            }
            foreach (var m in v.Vehicles)
            {
                Match(source, m.Match);
                Reference(source, "path", m.Path, paths, required: true);
                Reference(source, "metric", m.PositionMetric, metrics, required: true);
                if (m.PositionMax <= 0) Error(source, "positionMax must be above 0.");
            }
        }

        void Cycles(string section, IEnumerable<(string Id, string? Parent)> items)
        {
            var parents = items.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First().Parent);
            foreach (var start in parents.Keys)
            {
                var visited = new HashSet<string>();
                var current = start;
                while (current is not null && visited.Add(current))
                    current = parents.GetValueOrDefault(current);
                if (current == start) Error(section, $"'{start}' is its own ancestor through 'parent'.");
            }
        }
    }

    private static bool IsRegex(string pattern)
    {
        try { _ = new Regex(pattern); return true; }
        catch (ArgumentException) { return false; }
    }

    private static string? Counting(int? times, double? minutes) =>
        times is null && minutes is null ? null
        : times is null || minutes is null ? "Use times and withinMinutes together."
        : times is < 2 or > 1000 ? "times must be between 2 and 1000."
        : minutes is <= 0 or > 10080 ? "withinMinutes must be above 0 and at most 10080, which is a week."
        : null;

    private static bool ValidPort(int port) => port is > 0 and <= 65535;
    private static bool IsPlainText(string? secret) => !string.IsNullOrEmpty(secret) && !secret.StartsWith("${");
    private static bool IsOid(string? oid) => oid is not null && OidPattern().IsMatch(oid);

    [GeneratedRegex(@"^[0-2](\.\d+)+$")]
    private static partial Regex OidPattern();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();
}
