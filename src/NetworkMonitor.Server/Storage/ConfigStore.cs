using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Snmp;

namespace NetworkMonitor.Server.Storage;

/// <summary>A valid configuration in use, with lookups prepared.</summary>
public sealed class ActiveConfig(NmsConfig config, ManagedState managed, string filesHash, string version)
{
    private readonly ConcurrentDictionary<string, SnmpAccess> _access = [];
    private readonly Dictionary<string, CredentialDef> _credentials = config.Credentials.ToDictionary(c => c.Id);

    public NmsConfig Config => config;
    public ManagedState Managed => managed;
    public SystemConfig System => config.System!;
    public string FilesHash => filesHash;
    public string Version => version;
    public Dictionary<string, DeviceDef> Devices { get; } = config.Devices.ToDictionary(d => d.Id);
    public Dictionary<string, DeviceTypeDef> Types { get; } = config.DeviceTypes.ToDictionary(t => t.Id);
    public ILookup<string, DeviceDef> ByAddress { get; } = config.Devices.Where(d => d.Enabled && d.Address.Length > 0).ToLookup(d => d.Address);
    public int LeastLogLevel { get; } = Array.IndexOf(LogText.Levels, config.System?.Logs.Level);

    /// <summary>Shared by all devices that use the credential, because deriving SNMPv3 keys is slow.</summary>
    public SnmpAccess Access(string credential) => _access.GetOrAdd(credential, id => new(_credentials[id]));

    /// <summary>Channels that a server has to send to. Desktop pop-ups are shown by the apps.</summary>
    public List<string> ExternalChannels(IEnumerable<string> ids) =>
        [.. ids.Where(id => config.NotificationChannels.FirstOrDefault(c => c.Id == id) is { Type: not ChannelType.Desktop })];

    public UiConfig ForScreens() => new()
    {
        Version = version,
        SystemName = System.Name,
        Severities = config.Severities,
        DeviceTypes = config.DeviceTypes,
        Sites = config.Sites,
        Views = [.. config.Views.OrderBy(v => v.Order)],
        Icons = config.Icons,
        CredentialIds = [.. config.Credentials.Select(c => c.Id)],
        Links = config.Links,
        AlarmRules = config.AlarmRules,
        EditableRules = [.. managed.AlarmRules.Keys],
        TrapRules = config.TrapRules,
        EditableTrapRules = [.. managed.TrapRules.Keys],
        PatternRules = config.PatternRules,
        EditablePatternRules = [.. managed.PatternRules.Keys],
        AllowedNetworks = System.Discovery.AllowedNetworks,
        RemovableNetworks = [.. managed.AllowedNetworks.Keys],
        Channels = [.. config.NotificationChannels.Select(c => new ChannelInfo(c.Id, c.Name, c.Type))],
    };
}

public sealed record ConfigChange(string Kind, string Id, object? Body);
public sealed record Actor(string Name, string Address);

/// <summary>Combines the YAML files with app edits from the database, and keeps the last valid result.</summary>
public sealed class ConfigStore(NpgsqlDataSource db, ServerOptions options, ILogger<ConfigStore> log)
{
    public const string Topic = "nms_config";
    public const string DeviceSettingsKind = "device-settings", DeviceKind = "device", AlertRuleKind = "alert-rule", TrapRuleKind = "trap-rule", PatternRuleKind = "pattern-rule", LinkKind = "link", NetworkKind = "allowed-network";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile ActiveConfig? _current;
    private string _stamp = "";

    public ActiveConfig Current => _current ?? throw new InvalidOperationException("The configuration is not loaded yet.");
    public List<string> Issues { get; private set; } = [];
    public event Action? Changed;

    /// <summary>Throws if the configuration is invalid, since there is no earlier one to fall back to.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        await ReloadAsync(ct);
        if (_current is null)
            throw new InvalidOperationException("The configuration has errors:\n" + string.Join('\n', Issues));
    }

    public async Task ReloadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _stamp = Stamp();
            var files = ConfigLoader.ReadFolder(options.ConfigFolder);
            Apply(files, await ReadManaged(ct));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reloads if a file was added, removed or saved.</summary>
    public async Task CheckFilesAsync(CancellationToken ct)
    {
        if (Stamp() != _stamp) await ReloadAsync(ct);
    }

    private string Stamp() => string.Join('|', ConfigLoader.Folders(options.ConfigFolder)
        .SelectMany(folder => new DirectoryInfo(folder).EnumerateFiles("*.y*ml", SearchOption.AllDirectories))
        .OrderBy(f => f.FullName, StringComparer.Ordinal).Select(f => $"{f.FullName}:{f.LastWriteTimeUtc.Ticks}:{f.Length}"));

    private void Apply(List<(string Name, string Yaml)> files, ManagedState managed)
    {
        var filesHash = Hash(string.Join('\0', files.Select(f => f.Name.Replace('\\', '/') + '\0' + f.Yaml.ReplaceLineEndings("\n"))));
        var version = Hash(filesHash + JsonSerializer.Serialize(managed, NmsJson.Options));
        if (version == _current?.Version && Issues.All(i => !i.StartsWith("Error"))) return;

        var result = ConfigLoader.Load(files, managed);
        Issues = [.. result.Issues.Select(i => i.ToString())];
        if (!result.IsValid)
        {
            log.LogError("The new configuration has errors, so the previous one stays in use:\n{Issues}", string.Join('\n', Issues));
            return;
        }
        _current = new(result.Config, managed, filesHash, version);
        log.LogInformation("Configuration {Version} loaded with {Devices} devices.", version, result.Config.Devices.Count);
        Changed?.Invoke();
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    private async Task<ManagedState> ReadManaged(CancellationToken ct)
    {
        var managed = new ManagedState();
        await using var command = db.CreateCommand("select kind, id, body::text from config_items order by kind, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) Put(managed, reader.GetString(0), reader.GetString(1), reader.GetString(2));
        return managed;
    }

    private static void Put(ManagedState m, string kind, string id, string? json)
    {
        void Set<T>(Dictionary<string, T> items)
        {
            if (json is null) items.Remove(id);
            else items[id] = JsonSerializer.Deserialize<T>(json, NmsJson.Options)!;
        }

        switch (kind)
        {
            case DeviceSettingsKind: Set(m.DeviceSettings); break;
            case DeviceKind: Set(m.Devices); break;
            case AlertRuleKind: Set(m.AlarmRules); break;
            case TrapRuleKind: Set(m.TrapRules); break;
            case PatternRuleKind: Set(m.PatternRules); break;
            case LinkKind: Set(m.Links); break;
            case NetworkKind: Set(m.AllowedNetworks); break;
        }
    }

    /// <summary>Problems that a new or changed alert would cause. An empty list means it can be used.</summary>
    public List<string> Check(AlarmRuleDef rule) => Check(m => m.AlarmRules[rule.Id] = rule);
    public List<string> Check(PatternRuleDef rule) => Check(m => m.PatternRules[rule.Id] = rule);

    private List<string> Check(Action<ManagedState> change)
    {
        var managed = JsonSerializer.Deserialize<ManagedState>(JsonSerializer.Serialize(Current.Managed, NmsJson.Options), NmsJson.Options)!;
        change(managed);
        return [.. ConfigLoader.Load(ConfigLoader.ReadFolder(options.ConfigFolder), managed).Issues
            .Where(i => i.Level == IssueLevel.Error).Select(i => $"{i.Source}: {i.Message}")];
    }

    /// <summary>
    /// Saves app edits if the resulting configuration is valid, together with an audit entry.
    /// Returns the problems found; an empty list means the changes are live.
    /// </summary>
    public async Task<List<string>> SaveAsync(IReadOnlyList<ConfigChange> changes, Actor actor, string action, string target,
        CancellationToken ct, IEnumerable<NpgsqlBatchCommand>? also = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var files = ConfigLoader.ReadFolder(options.ConfigFolder);
            var managed = await ReadManaged(ct);
            var bodies = changes.Select(c => c.Body is null ? null : JsonSerializer.Serialize(c.Body, NmsJson.Options)).ToList();
            for (var i = 0; i < changes.Count; i++) Put(managed, changes[i].Kind, changes[i].Id, bodies[i]);

            var result = ConfigLoader.Load(files, managed);
            if (!result.IsValid)
                return [.. result.Issues.Where(i => i.Level == IssueLevel.Error).Select(i => $"{i.Source}: {i.Message}")];

            await using (var connection = await db.OpenConnectionAsync(ct))
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                // The history shows what was deleted by its name.
                var detail = changes.Count == 1 ? bodies[0] : null;
                if (changes is [{ Body: null } removed])
                {
                    await using var find = new NpgsqlCommand("select body::text from config_items where kind = $1 and id = $2", connection)
                        { Parameters = { new() { Value = removed.Kind }, new() { Value = removed.Id } } };
                    detail = await find.ExecuteScalarAsync(ct) as string;
                }

                await using var batch = new NpgsqlBatch(connection);
                for (var i = 0; i < changes.Count; i++)
                {
                    var (kind, id) = (changes[i].Kind, changes[i].Id);
                    batch.BatchCommands.Add(bodies[i] is { } body
                        ? new("""
                            insert into config_items (kind, id, body, updated_by) values ($1, $2, $3, $4)
                            on conflict (kind, id) do update set body = excluded.body, updated_by = excluded.updated_by, updated_at = now()
                            """)
                        {
                            Parameters =
                            {
                                new() { Value = kind }, new() { Value = id },
                                new() { Value = body, NpgsqlDbType = NpgsqlDbType.Jsonb }, new() { Value = actor.Name },
                            },
                        }
                        : new("delete from config_items where kind = $1 and id = $2")
                            { Parameters = { new() { Value = kind }, new() { Value = id } } });
                }
                foreach (var command in also ?? []) batch.BatchCommands.Add(command);
                batch.BatchCommands.Add(AuditLog.Entry(actor, action, target, detail));
                batch.BatchCommands.Add(new($"select pg_notify('{Topic}', '')"));
                await batch.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
            Apply(files, managed);
            return [];
        }
        finally { _gate.Release(); }
    }
}

public static class AuditLog
{
    public static NpgsqlBatchCommand Entry(Actor actor, string action, string target, string? detail = null) =>
        new("insert into audit (user_name, address, action, target, detail) values ($1, $2, $3, $4, $5)")
        {
            Parameters =
            {
                new() { Value = actor.Name }, new() { Value = actor.Address }, new() { Value = action }, new() { Value = target },
                new() { Value = (object?)detail ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb },
            },
        };

    public static async Task WriteAsync(NpgsqlDataSource db, Actor actor, string action, string target, CancellationToken ct)
    {
        await using var batch = db.CreateBatch();
        batch.BatchCommands.Add(Entry(actor, action, target));
        await batch.ExecuteNonQueryAsync(ct);
    }
}
