using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NetworkMonitor.Core.Configuration;

public enum IssueLevel { Warning, Error }

public sealed record ConfigIssue(IssueLevel Level, string Source, string Message)
{
    public override string ToString() => $"{Level}: {Source}: {Message}";
}

public sealed record ConfigResult(NmsConfig Config, IReadOnlyList<ConfigIssue> Issues)
{
    public bool IsValid => Issues.All(i => i.Level != IssueLevel.Error);
}

/// <summary>Reads every YAML file under a folder, merges them, expands templates and validates.</summary>
public static partial class ConfigLoader
{
    private const int MaxRepeat = 10_000;

    public static ConfigResult LoadFolder(string folder, ManagedState? managed = null)
    {
        if (Folders(folder).FirstOrDefault(f => !Directory.Exists(f)) is { } missing)
            return new(new NmsConfig(), [new(IssueLevel.Error, missing, "Configuration folder not found.")]);
        return Load(ReadFolder(folder), managed);
    }

    /// <summary>Several folders can be given, separated by semicolons.</summary>
    public static string[] Folders(string folders) => folders.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Reads all YAML files. A file in a later folder replaces the one with the same name in an earlier folder.</summary>
    public static List<(string Name, string Yaml)> ReadFolder(string folders)
    {
        var files = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Folders(folders))
            foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                         .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".yaml" or ".yml"))
                files[Path.GetRelativePath(folder, file)] = file;
        return [.. files.Select(f => (f.Key, File.ReadAllText(f.Value)))];
    }

    public static ConfigResult Load(IEnumerable<(string Name, string Yaml)> files, ManagedState? managed = null)
    {
        // Unknown keys are errors by default, so a misspelled setting is never silently ignored.
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build();

        var merged = new NmsConfig();
        var issues = new List<ConfigIssue>();

        foreach (var (name, yaml) in files)
        {
            NmsConfig? part;
            try
            {
                part = deserializer.Deserialize<NmsConfig?>(yaml);
            }
            catch (YamlException ex)
            {
                var detail = ex.InnerException is null ? ex.Message : $"{ex.Message} {ex.InnerException.Message}";
                issues.Add(new(IssueLevel.Error, $"{name}:{ex.Start.Line}", detail));
                continue;
            }

            if (part is null) continue;

            if (part.System is not null)
            {
                if (merged.System is not null)
                    issues.Add(new(IssueLevel.Error, name, "The 'system' section is already defined in another file."));
                else
                    merged.System = part.System;
            }

            // An empty "devices:" key deserializes to null.
            merged.Severities.AddRange(part.Severities ?? []);
            merged.Credentials.AddRange(part.Credentials ?? []);
            merged.DeviceTypes.AddRange(part.DeviceTypes ?? []);
            merged.Sites.AddRange(part.Sites ?? []);
            merged.AlarmRules.AddRange(part.AlarmRules ?? []);
            merged.TrapRules.AddRange(part.TrapRules ?? []);
            merged.EventRules.AddRange(part.EventRules ?? []);
            merged.PatternRules.AddRange(part.PatternRules ?? []);
            merged.Views.AddRange(part.Views ?? []);
            merged.Links.AddRange(part.Links ?? []);
            foreach (var (id, path) in part.Icons ?? [])
                if (!merged.Icons.TryAdd(id, path))
                    issues.Add(new(IssueLevel.Error, name, $"Icon '{id}' is already defined."));
            merged.NotificationChannels.AddRange(part.NotificationChannels ?? []);
            merged.NotificationRules.AddRange(part.NotificationRules ?? []);
            foreach (var device in part.Devices ?? [])
                merged.Devices.AddRange(Expand(device, name, issues));
        }

        merged.System ??= new SystemConfig();

        // Always available, so discovery can use it. A type with this id in the files replaces it.
        if (merged.DeviceTypes.All(t => t.Id != ConfigValidator.PingType))
            merged.DeviceTypes.Add(new()
            {
                Id = ConfigValidator.PingType, Name = "Ping only", Protocol = Protocol.Ping,
                Metrics = [new() { Id = "ping-time", Name = "Ping time", Unit = "ms", Decimals = 0, Deadband = 5 }],
            });

        // Losing a server must not go unnoticed only because the files are older than this alarm. A rule for it in the files replaces this one.
        if (merged.EventRules.All(r => r.Event != NmsEvent.ServerFailed) && merged.EventRules.All(r => r.Id != ServerAlarms.Rule)
            && merged.Severities.OrderByDescending(s => s.Rank).Take(2).LastOrDefault() is { } severity)
            merged.EventRules.Add(new()
            {
                Id = ServerAlarms.Rule, Name = "Server failed", Event = NmsEvent.ServerFailed, Severity = severity.Id,
                Notify = [.. merged.NotificationChannels.Where(c => c.Type == ChannelType.Desktop).Select(c => c.Id)],
            });
        ManagedConfig.Apply(merged, managed ?? new(), issues);
        issues.AddRange(ConfigValidator.Validate(merged));
        return new(merged, issues);
    }

    private static IEnumerable<DeviceDef> Expand(DeviceDef d, string source, List<ConfigIssue> issues)
    {
        if (d.Repeat is not { } repeat) return [d];

        var count = (long)repeat.To - repeat.From + 1;
        if (count is < 1 or > MaxRepeat)
        {
            issues.Add(new(IssueLevel.Error, source,
                $"Device '{d.Id}': repeat must produce between 1 and {MaxRepeat} devices."));
            return [];
        }

        return Enumerable.Range(0, (int)count).Select(i =>
        {
            var n = repeat.From + i;
            return new DeviceDef
            {
                Id = Fill(d.Id, n),
                Name = Fill(d.Name, n),
                Type = d.Type,
                Site = FillOptional(d.Site, n),
                Address = Fill(d.Address, n),
                Port = d.Port + i * repeat.PortStep,
                Credential = FillOptional(d.Credential, n),
                Parent = FillOptional(d.Parent, n),
                Enabled = d.Enabled,
                IntervalSeconds = d.IntervalSeconds,
                SettingsUrl = FillOptional(d.SettingsUrl, n),
                Tags = [.. d.Tags.Select(t => Fill(t, n))],
                Attributes = d.Attributes.ToDictionary(a => a.Key, a => Fill(a.Value, n)),
            };
        }).ToList();
    }

    private static string? FillOptional(string? text, int n) => text is null ? null : Fill(text, n);

    private static string Fill(string text, int n) =>
        RepeatToken().Replace(text, m => n.ToString(m.Groups[1].Value, CultureInfo.InvariantCulture));

    [GeneratedRegex(@"\{n(?::(0+))?\}")]
    private static partial Regex RepeatToken();
}
