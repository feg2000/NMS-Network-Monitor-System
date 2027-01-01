using System.Net;
using System.Text.Json;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Server.Snmp;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>
/// Discovers devices when asked, on a schedule, or when a switch port comes up. Requests are
/// shared through the database, and only one discovery runs at a time in the whole cluster.
/// </summary>
public sealed class DiscoveryRunner(ConfigStore config, NpgsqlDataSource db, IHostApplicationLifetime lifetime, ILogger<DiscoveryRunner> log)
{
    private const long LockId = 7_364_002;
    private const int MaxRetries = 3;
    private static readonly Actor Automatic = new("discovery", "");

    private sealed record Outcome(DiscoveryResult Result, List<string> Added, List<string> Problems, bool MissingAddress);

    private readonly Lock _lock = new();
    private (DiscoveryResult Result, DeviceDef Root, HashSet<string> Pinged)? _pending;
    private DiscoveryStatus _status = new();

    // ---- Started by an engineer

    /// <summary>Returns the reason it could not start, or null.</summary>
    public string? Start(string deviceId, Actor actor)
    {
        if (CheckRoot(deviceId, config.Current) is { } problem) return problem;
        if (!IsAllowed(deviceId, config.Current)) return $"{config.Current.Devices[deviceId].Address} is not in a network that Discover may contact. An administrator can allow it on the page of the device.";
        lock (_lock)
        {
            if (_status.Running) return "A discovery is already running.";
            _status = new() { Running = true, Root = deviceId, Message = "Starting" };
            _pending = null;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await WithLock(() => RunManual(deviceId, actor, lifetime.ApplicationStopping), lifetime.ApplicationStopping))
                    lock (_lock) _status = _status with { Running = false, Message = "Another discovery is running. Try again in a minute." };
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Discovery from {Device} failed.", deviceId);
                lock (_lock) _status = _status with { Running = false, Message = ex.Message };
            }
        });
        return null;
    }

    private static string? CheckRoot(string deviceId, ActiveConfig current) =>
        !current.Devices.TryGetValue(deviceId, out var root) ? "Unknown device."
        : root.Credential is null ? "This device has no SNMP credential."
        : !IPAddress.TryParse(root.Address, out _) ? "Discovery needs a device with an IP address."
        : null;

    private static bool IsAllowed(string deviceId, ActiveConfig current) =>
        NetworkRanges.Contains(current.System.Discovery.AllowedNetworks, current.Devices[deviceId].Address);

    private async Task RunManual(string root, Actor actor, CancellationToken ct)
    {
        var review = config.Current.System.Discovery.AddDevices == AddDiscovered.Review;
        var outcome = await Discover(root, DiscoveryReason.Manual, actor, apply: !review, ct);
        await using (var remember = db.CreateCommand("insert into discovery_roots values ($1) on conflict do nothing"))
        {
            remember.Parameters.Add(new() { Value = root });
            await remember.ExecuteNonQueryAsync(ct);
        }
        ShowResult(outcome.Result, outcome.Problems.Count > 0
            ? "Could not add the devices: " + string.Join(' ', outcome.Problems)
            : $"Found {outcome.Result.Nodes.Count} devices and {outcome.Result.Links.Count} links.", review);
    }

    private void ShowResult(DiscoveryResult result, string message, bool needsApproval)
    {
        var current = config.Current;
        var existing = new Existing(current);
        lock (_lock)
            _status = _status with
            {
                Running = false, Message = message, NeedsApproval = needsApproval, Found = result.Nodes.Count, Warnings = result.Warnings,
                Devices = [.. result.Nodes.Select(n => new FoundDevice(n.Key, NameOf(n), n.Address?.ToString(), n.Description,
                    Icon(n, current), n.Identity is not null, existing.Find(n), n.Note))],
            };
    }

    /// <summary>Adds devices that an engineer chose from a result that was waiting for approval.</summary>
    public async Task<List<string>> AddChosenAsync(IReadOnlyCollection<string> keys, Actor actor, CancellationToken ct)
    {
        if (_pending is not { } pending) return ["There is no discovery result waiting."];
        var (_, problems) = await Apply(pending.Result, pending.Root, pending.Pinged, keys, DiscoveryReason.Manual, actor, ct);
        if (problems.Count == 0) ShowResult(pending.Result, "The devices were added.", needsApproval: false);
        return problems;
    }

    public async Task<DiscoveryStatus> GetStatusAsync(CancellationToken ct)
    {
        var options = config.Current.System.Discovery;
        var history = new List<DiscoveryRun>();
        await using var command = db.CreateCommand("select started_at, reason, root, found, added, message from discovery_runs order by id desc limit 10");
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            history.Add(new(r.GetFieldValue<DateTimeOffset>(0), Enum.Parse<DiscoveryReason>(r.GetString(1)), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetString(5)));
        return _status with
        {
            Schedule = ScheduleTimes.Describe(options.Schedule), NextRun = ScheduleTimes.Next(options.Schedule, DateTimeOffset.UtcNow),
            OnPortUp = options.OnPortUp, History = history,
        };
    }

    // ---- Started by the system

    /// <summary>Asks for a look at a switch soon. Several ports coming up together lead to one look.</summary>
    public void PortUp(string device)
    {
        var options = config.Current.System.Discovery;
        if (!options.OnPortUp || CheckRoot(device, config.Current) is not null || !IsAllowed(device, config.Current)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var command = db.CreateCommand("""
                    insert into discovery_queue (device, due_at) values ($1, now() + $2)
                    on conflict (device) do update set retries = 0, due_at = coalesce(discovery_queue.due_at,
                        greatest(excluded.due_at, discovery_queue.last_run + interval '1 minute'))
                    """);
                command.Parameters.Add(new() { Value = device });
                command.Parameters.Add(new() { Value = TimeSpan.FromSeconds(options.PortUpDelaySeconds) });
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException ex) { log.LogWarning("A port came up on {Device}, but the discovery could not be queued: {Reason}", device, ex.Message); }
        });
    }

    /// <summary>Runs whatever is due. Every server calls this; each request goes to one of them.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        var schedule = config.Current.System.Discovery.Schedule;

        // The description is part of the name, so a changed schedule starts fresh instead of catching up at once.
        if (ScheduleTimes.Latest(schedule, DateTimeOffset.UtcNow) is { } slot
            && await ClaimSlotAsync(db, $"discovery {ScheduleTimes.Describe(schedule)}", slot, ct))
            await WaitForLock(() => RunSchedule(schedule, ct), ct);

        await using var claim = db.CreateCommand("""
            update discovery_queue set due_at = null, last_run = now()
            where device = (select device from discovery_queue where due_at <= now() order by due_at limit 1 for update skip locked)
            returning device, retries
            """);
        string device;
        int retries;
        await using (var r = await claim.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return;
            (device, retries) = (r.GetString(0), r.GetInt32(1));
        }
        await WaitForLock(async () =>
        {
            if (await TryDiscover(device, DiscoveryReason.PortUp, ct) is not { MissingAddress: true } || retries >= MaxRetries) return;

            // Its hardware address is known but its IP address is not, which can take a little longer.
            await using var again = db.CreateCommand("update discovery_queue set due_at = coalesce(due_at, now() + interval '2 minutes'), retries = $2 where device = $1");
            again.Parameters.Add(new() { Value = device });
            again.Parameters.Add(new() { Value = retries + 1 });
            await again.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <summary>True for exactly one caller per time slot. A schedule that is new does not run until its next time.</summary>
    public static async Task<bool> ClaimSlotAsync(NpgsqlDataSource db, string name, DateTimeOffset slot, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            insert into job_slots (name, slot) values ($1, $2)
            on conflict (name) do update set slot = excluded.slot where job_slots.slot < excluded.slot
            returning xmax <> 0
            """);
        command.Parameters.Add(new() { Value = name });
        command.Parameters.Add(new() { Value = slot.ToUniversalTime() });
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private async Task RunSchedule(DiscoverySchedule schedule, CancellationToken ct)
    {
        var roots = new List<string>(schedule.Roots);
        await using (var command = db.CreateCommand("select device from discovery_roots order by device"))
        await using (var r = await command.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) roots.Add(r.GetString(0));
        roots = [.. roots.Distinct().Where(id => CheckRoot(id, config.Current) is null)];
        if (roots.Count == 0) log.LogWarning("The scheduled discovery has nowhere to start. Use Discover once, or set system.discovery.schedule.roots.");

        var seen = new HashSet<string>();
        foreach (var root in roots)
        {
            // Usually one start reaches the whole network, so the others would only repeat it.
            if (seen.Contains(root)) continue;
            if (await TryDiscover(root, DiscoveryReason.Schedule, ct) is not { } outcome) continue;
            var existing = new Existing(config.Current);
            seen.UnionWith(outcome.Result.Nodes.Where(n => n.Identity is not null).Select(existing.Find).OfType<string>());
        }
    }

    private async Task<Outcome?> TryDiscover(string root, DiscoveryReason reason, CancellationToken ct)
    {
        try { return await Discover(root, reason, Automatic, apply: true, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Automatic discovery from {Device} failed: {Reason}", root, ex.Message);
            await Record(reason, root, 0, 0, ex.Message, ct);
            return null;
        }
    }

    private async Task WaitForLock(Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (await WithLock(action, ct)) return;
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    private async Task<bool> WithLock(Func<Task> action, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using (var take = new NpgsqlCommand($"select pg_try_advisory_lock({LockId})", connection))
            if (await take.ExecuteScalarAsync(ct) is not true) return false;
        try { await action(); }
        finally
        {
            await using var release = new NpgsqlCommand($"select pg_advisory_unlock({LockId})", connection);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
        return true;
    }

    // ---- The work itself

    private async Task<Outcome> Discover(string rootId, DiscoveryReason reason, Actor actor, bool apply, CancellationToken ct)
    {
        var current = config.Current;
        if (CheckRoot(rootId, current) is { } problem) throw new InvalidOperationException(problem);
        var root = current.Devices[rootId];
        var options = current.System.Discovery;
        int PortOf(DeviceDef d) => d.Port ?? current.Types.GetValueOrDefault(d.Type)?.Port ?? 161;

        // After a port change only that switch is read again. A full walk would load the whole network each time.
        var known = reason == DiscoveryReason.PortUp
            ? current.Config.Devices.Select(d => IPAddress.TryParse(d.Address, out var ip) ? ip : null).OfType<IPAddress>().ToHashSet()
            : null;
        var progress = new Progress<DiscoveryProgress>(p =>
        {
            lock (_lock)
                if (_status.Running && reason == DiscoveryReason.Manual) _status = _status with { Found = p.Found, Message = $"Reading {p.Current}" };
        });
        var crawler = new NetworkCrawler(new SnmpReader(current.Access, TimeSpan.FromSeconds(options.TimeoutSeconds)), options, PortOf(root),
            [.. options.Credentials.Prepend(root.Credential!).Distinct()], progress, known);
        if (known is not null)
            foreach (var source in await AddressSources(root, current, ct))
                await crawler.ReadAddressesAsync(IPAddress.Parse(source.Address), PortOf(source), source.Credential!, ct);

        var result = await crawler.RunAsync(IPAddress.Parse(root.Address), ct);
        var pinged = options.Ping ? await PingSilentAsync(result, options,
            a => Pinger.TryAsync(a, TimeSpan.FromSeconds(options.TimeoutSeconds), 1, ct), ct) : [];
        if (!apply)
        {
            _pending = (result, root, pinged);
            await Record(reason, rootId, result.Nodes.Count, 0, "Waiting for approval.", ct);
            return new(result, [], [], false);
        }

        var (added, problems) = await Apply(result, root, pinged, null, reason, actor, ct);
        await Record(reason, rootId, result.Nodes.Count, added.Count, problems.Count == 0 ? "" : string.Join(' ', problems), ct);
        if (added.Count > 0) log.LogInformation("Discovery from {Root} added {Devices}.", rootId, string.Join(", ", added));
        return new(result, added, problems, result.Nodes.Any(n => n.Address is null));
    }

    /// <summary>Devices that earlier discoveries started from. The router is normally one of them.</summary>
    private async Task<List<DeviceDef>> AddressSources(DeviceDef root, ActiveConfig current, CancellationToken ct)
    {
        var sources = new List<DeviceDef>();
        await using var command = db.CreateCommand("select device from discovery_roots");
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            if (r.GetString(0) != root.Id && CheckRoot(r.GetString(0), current) is null) sources.Add(current.Devices[r.GetString(0)]);
        return sources;
    }

    /// <summary>Keys of the devices that ignore SNMP but answer ping. Only addresses the walk may contact are tried.</summary>
    public static async Task<HashSet<string>> PingSilentAsync(DiscoveryResult result, DiscoveryConfig options,
        Func<IPAddress, Task<double?>> ping, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(options.MaxConcurrent);
        var answers = await Task.WhenAll(result.Nodes.Where(n => n is { Silent: true, Address: not null }).Select(async n =>
        {
            await gate.WaitAsync(ct);
            try { return (n.Key, Answers: await ping(n.Address!) is not null, Problem: ""); }
            catch (PingUnavailable ex) { return (n.Key, Answers: false, Problem: ex.Message); }
            finally { gate.Release(); }
        }));
        result.Warnings.AddRange(answers.Select(a => a.Problem).Where(p => p.Length > 0).Distinct());
        return [.. answers.Where(a => a.Answers).Select(a => a.Key)];
    }

    private async Task Record(DiscoveryReason reason, string root, int found, int added, string message, CancellationToken ct)
    {
        await using var batch = db.CreateBatch();
        batch.BatchCommands.Add(new("insert into discovery_runs (reason, root, found, added, message) values ($1, $2, $3, $4, $5)")
        {
            Parameters = { new() { Value = reason.ToString() }, new() { Value = root }, new() { Value = found }, new() { Value = added }, new() { Value = message } },
        });
        batch.BatchCommands.Add(new("delete from discovery_runs where started_at < now() - interval '90 days'"));
        await batch.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Finds configured devices by IP address or, for devices without one, by hardware address.</summary>
    private sealed class Existing(ActiveConfig current)
    {
        private readonly Dictionary<string, string> _byAddress = current.Config.Devices.Where(d => d.Address.Length > 0)
            .GroupBy(d => d.Address).ToDictionary(g => g.Key, g => g.First().Id);
        private readonly Dictionary<string, string> _byChassis = current.Config.Devices.Where(d => d.Attributes.ContainsKey(DiscoveryAttributes.Chassis))
            .GroupBy(d => d.Attributes[DiscoveryAttributes.Chassis]).ToDictionary(g => g.Key, g => g.First().Id);

        public string? Find(DiscoveredNode n) =>
            n.Address is not null && _byAddress.TryGetValue(n.Address.ToString(), out var a) ? a
            : n.Chassis is not null && _byChassis.TryGetValue(n.Chassis, out var c) ? c : null;
    }

    private static string Icon(DiscoveredNode n, ActiveConfig current) =>
        DeviceRules.Identify(current.Config.DeviceTypes, n.Identity ?? new(null, n.Description, n.Name))?.Icon ?? "device";

    private static string NameOf(DiscoveredNode n) => n.Name is not null && n.Name != n.Chassis ? n.Name
        : n.Chassis is { Length: 12 } mac ? "MAC " + string.Join(':', mac.Chunk(2).Select(c => new string(c))) : n.Name ?? n.Key;

    /// <summary>
    /// Adds new devices, completes earlier ones that are now better known, and updates links. Settings an
    /// engineer made and devices from the files are never altered.
    /// </summary>
    private async Task<(List<string> Added, List<string> Problems)> Apply(DiscoveryResult result, DeviceDef root, HashSet<string> pinged,
        IReadOnlyCollection<string>? keys, DiscoveryReason reason, Actor actor, CancellationToken ct)
    {
        var current = config.Current;
        var existing = new Existing(current);
        var used = current.Devices.Keys.ToHashSet();
        var ids = new Dictionary<string, string>();
        var changes = new List<ConfigChange>();
        var alarms = new List<NpgsqlBatchCommand>();
        var added = new List<string>();
        var review = reason != DiscoveryReason.Manual && current.System.Discovery.AddDevices == AddDiscovered.Review;

        foreach (var node in result.Nodes)
        {
            var type = node.Identity is not null ? ConfigValidator.AutoType
                : pinged.Contains(node.Key) ? ConfigValidator.PingType : ConfigValidator.UnmanagedType;
            if (existing.Find(node) is { } known)
            {
                ids[node.Key] = known;
                if (Complete(known, node, type, root, current) is { } better) changes.Add(new(ConfigStore.DeviceKind, known, better));
                continue;
            }
            if (keys is not null && !keys.Contains(node.Key)) continue;

            var id = UniqueId(NameOf(node), used);
            ids[node.Key] = id;
            added.Add(id);
            var parent = node.Parent is null ? null : ids.GetValueOrDefault(node.Parent);
            var attributes = new Dictionary<string, string>
            {
                [DiscoveryAttributes.From] = root.Id, [DiscoveryAttributes.At] = DateTimeOffset.UtcNow.ToString("O"),
            };
            if (node.Identity is null) attributes[DiscoveryAttributes.Icon] = Icon(node, current);
            if (node.Description is not null) attributes[DiscoveryAttributes.Description] = node.Description;
            if (node.Chassis is not null) attributes[DiscoveryAttributes.Chassis] = node.Chassis;
            if (review) attributes[DiscoveryAttributes.Awaiting] = type;
            var device = new DeviceDef
            {
                Id = id, Name = NameOf(node), Address = node.Address?.ToString() ?? "",
                Type = review ? ConfigValidator.UnmanagedType : type,
                Credential = node.Credential, Port = node.Identity is not null ? root.Port : null, Parent = parent,
                Site = (parent is null ? null : current.Devices.GetValueOrDefault(parent)?.Site) ?? root.Site,
                Tags = ["discovered"], Attributes = attributes,
            };
            changes.Add(new(ConfigStore.DeviceKind, id, device));

            // Someone who starts a discovery sees the result, so only automatic ones announce what they find.
            if (reason != DiscoveryReason.Manual) alarms.AddRange(Announce(device, node, result, ids, current));
        }

        UpdateLinks(result, ids, current, changes);
        if (changes.Count == 0) return (added, []);
        var problems = await config.SaveAsync(changes, actor, "discovery", root.Id, ct, alarms);
        return (problems.Count == 0 ? added : [], problems);
    }

    private static DeviceDef? Complete(string id, DiscoveredNode node, string type, DeviceDef root, ActiveConfig current)
    {
        if (!current.Managed.Devices.TryGetValue(id, out var saved) || saved.Attributes.ContainsKey(DiscoveryAttributes.Awaiting)
            || current.Managed.DeviceSettings.GetValueOrDefault(id)?.Type is not null) return null;
        var d = JsonSerializer.Deserialize<DeviceDef>(JsonSerializer.Serialize(saved, NmsJson.Options), NmsJson.Options)!;
        var changed = false;

        // Better: shown only, then ping, then SNMP. A device that is silent today is not downgraded.
        static int Level(string t) => t == ConfigValidator.UnmanagedType ? 0 : t == ConfigValidator.PingType ? 1 : 2;
        if (Level(type) > Level(d.Type))
        {
            d.Type = type;
            if (node.Identity is not null) (d.Credential, d.Port) = (node.Credential, root.Port);
            changed = true;
        }
        if (node.Address?.ToString() is { } address && address != d.Address && Level(d.Type) < 2)
        {
            if (d.Name == d.Address || d.Name.StartsWith("MAC ")) d.Name = NameOf(node);
            d.Address = address;
            changed = true;
        }

        // Until it answers SNMP, a device may be known only by its address.
        if (node.Identity is not null && d.Name == d.Address && NameOf(node) is { } name && name != d.Name && name != node.Key)
        {
            d.Name = name;
            changed = true;
        }
        if (node.Chassis is not null && !d.Attributes.ContainsKey(DiscoveryAttributes.Chassis))
        {
            d.Attributes[DiscoveryAttributes.Chassis] = node.Chassis;
            changed = true;
        }
        return changed ? d : null;
    }

    private static IEnumerable<NpgsqlBatchCommand> Announce(DeviceDef device, DiscoveredNode node, DiscoveryResult result,
        Dictionary<string, string> ids, ActiveConfig current)
    {
        var link = result.Links.FirstOrDefault(l => l.To == node.Key && l.From == node.Parent) ?? result.Links.FirstOrDefault(l => l.To == node.Key || l.From == node.Key);
        var port = link is null ? "" : link.To == node.Key ? link.FromPort : link.ToPort;
        var parent = node.Parent is null ? null : current.Devices.GetValueOrDefault(ids.GetValueOrDefault(node.Parent, ""))?.Name ?? ids.GetValueOrDefault(node.Parent);
        foreach (var rule in current.Config.EventRules.Where(r => r is { Enabled: true, Event: NmsEvent.DeviceDiscovered }
            && DeviceRules.Matches(r.Match, device.Id, device.Type, device.Site, device.Tags)))
        {
            var alarm = new Alarm
            {
                Key = $"{rule.Id}|{device.Id}|", Rule = rule.Id, Device = device.Id, Severity = rule.Severity, RaisedAt = DateTimeOffset.UtcNow,
                Message = rule.Message.Replace("{device}", device.Name).Replace("{address}", device.Address.Length > 0 ? device.Address : "no IP address yet")
                    .Replace("{site}", current.Config.Sites.FirstOrDefault(s => s.Id == device.Site)?.Name ?? device.Site ?? "")
                    .Replace("{parent}", parent ?? "unknown").Replace("{port}", port.Length > 0 ? port : "unknown"),
            };
            alarm = alarm with { Channels = NotificationRouter.Channels(current.Config, alarm, device, device.Type, rule.Notify, AlarmEvent.Raised) };
            foreach (var command in AlarmStore.CreateWithDevice(alarm, current.ExternalChannels(alarm.Channels),
                TimeSpan.FromSeconds(current.System.Alarms.NotifyDelaySeconds))) yield return command;
        }
    }

    /// <summary>Changes only links that differ, so an unchanged network causes no configuration change.</summary>
    private static void UpdateLinks(DiscoveryResult result, Dictionary<string, string> ids, ActiveConfig current, List<ConfigChange> changes)
    {
        // The same cable may be reported from either end.
        static string Cable(string from, string fromPort, string to, string toPort)
        {
            string[] ends = [$"{from}|{fromPort}", $"{to}|{toPort}"];
            Array.Sort(ends, StringComparer.Ordinal);
            return string.Join('|', ends);
        }

        var wanted = new Dictionary<string, LinkDef>();
        foreach (var l in result.Links)
            if (ids.TryGetValue(l.From, out var from) && ids.TryGetValue(l.To, out var to))
                wanted[Cable(from, l.FromPort, to, l.ToPort)] = new() { From = from, FromPort = l.FromPort, To = to, ToPort = l.ToPort };

        // Only devices that were read in this run can tell that a link is gone.
        var seen = ids.Values.ToHashSet();
        var read = result.Nodes.Where(n => n.Identity is not null && ids.ContainsKey(n.Key)).Select(n => ids[n.Key]).ToHashSet();
        foreach (var (id, l) in current.Managed.Links)
            if (seen.Contains(l.From) && seen.Contains(l.To) && (read.Contains(l.From) || read.Contains(l.To))
                && !wanted.ContainsKey(Cable(l.From, l.FromPort, l.To, l.ToPort))) changes.Add(new(ConfigStore.LinkKind, id, null));

        var present = current.Config.Links.Select(l => Cable(l.From, l.FromPort, l.To, l.ToPort)).ToHashSet();
        foreach (var (cable, link) in wanted)
            if (!present.Contains(cable)) changes.Add(new(ConfigStore.LinkKind, cable, link));
    }

    private static string UniqueId(string name, HashSet<string> used)
    {
        var slug = string.Concat(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');
        if (slug.Length == 0) slug = "device";
        var id = slug;
        for (var n = 2; !used.Add(id); n++) id = $"{slug}-{n}";
        return id;
    }
}
