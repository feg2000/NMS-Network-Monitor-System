using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>A trap or a log message on its way to the server that polls the device.</summary>
/// <param name="Age">Seconds since it arrived. A time would depend on the clocks of the servers.</param>
public sealed record DeviceMessage(TrapMessage? Trap, LogMessage? Log, double Age = 0);

/// <summary>Runs this server's share of the monitoring and keeps it in step with the other servers.</summary>
public sealed class MonitoringService(
    NpgsqlDataSource db, ServerOptions options, ConfigStore config, AlarmStore alarmStore, HistoryStore history,
    LiveState live, AlarmSaver saver, Notifier notifier, TrapReceiver traps, LogReceiver deviceLogs, DiscoveryRunner discovery, EventLog events, EventStore eventStore, AlertTester tester, IHttpClientFactory http,
    ILoggerFactory logs) : BackgroundService
{
    public const string KeyHeader = "X-Nms-Cluster-Key";

    private sealed record Running(DeviceWorker Worker, string Fingerprint, CancellationTokenSource Stop, Task Task);

    private readonly ILogger _log = logs.CreateLogger<MonitoringService>();
    private readonly AlarmEngine _engine = new();
    private readonly HistoryFilter _filter = new();
    private readonly ConcurrentDictionary<string, Running> _workers = [];
    private readonly ConcurrentDictionary<string, byte> _mine = [];
    private readonly ConcurrentDictionary<string, Dictionary<string, double>> _states = [];
    private readonly ConcurrentDictionary<string, bool> _connections = [];
    private readonly ConcurrentDictionary<string, bool> _peersOnline = [];
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Task)> _peers = [];
    private readonly SemaphoreSlim _configChanged = new(0, 1);
    private SemaphoreSlim _pollGate = null!;
    private ClusterMembership _cluster = null!;
    private HistoryBuffer _buffer = null!;
    private long _polls;
    private ActiveConfig? _reconciled;
    private readonly ConcurrentQueue<(DeviceMessage Message, DateTimeOffset Received, DateTimeOffset Next)> _forOthers = [];

    public bool DatabaseOnline { get; private set; }
    public bool Ready { get; private set; }
    public long Polls => Interlocked.Read(ref _polls);
    public int OwnedDevices => _mine.Count;
    public HistoryBuffer Buffer => _buffer;
    public string Version { get; } = typeof(MonitoringService).Assembly.GetName().Version?.ToString() ?? "";

    private volatile List<NodeStatus> _nodes = [];
    public List<NodeStatus> Nodes() => _nodes;

    private List<NodeStatus> FindNodes()
    {
        var hash = config.Current.FilesHash;
        var devices = live.CountByServer();
        return [.. _cluster.Known.Select(n =>
        {
            var (id, self) = (n.Info.Id, n.Info.Id == options.NodeId);
            var linked = self || n.IsLive && _peersOnline.GetValueOrDefault(id);
            var state = linked ? ServerState.Working : n.IsLive ? ServerState.NoLink : n.IsStopped ? ServerState.Stopped : ServerState.Failed;
            return new NodeStatus(id, linked, self ? _cluster.Owned.Count : 0, !n.IsLive || n.Info.ConfigHash == hash, state,
                n.IsLive ? devices.GetValueOrDefault(id) : 0, n.Info.Url, n.Info.Version, n.LastSeen);
        })];
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var system = config.Current.System;
        _pollGate = new(system.Polling.MaxConcurrent);
        _buffer = new(history, system.Storage.BufferedReadings, logs.CreateLogger<HistoryBuffer>());
        _cluster = new(db, () => new(options.NodeId, options.Url.ToString(), Version, config.Current.FilesHash), system.Cluster)
        {
            Releasing = ReleaseShards,
        };
        _engine.Changed += OnAlarm;
        _engine.Configure(config.Current.Config, DateTimeOffset.UtcNow);
        config.Changed += () => { try { _configChanged.Release(); } catch (SemaphoreFullException) { } };

        // The saver and buffer outlive the rest, so the last changes are stored during shutdown.
        using var storing = new CancellationTokenSource();
        var storage = new[] { saver.RunAsync(storing.Token), _buffer.RunAsync(storing.Token), events.RunAsync(storing.Token) };
        await _cluster.JoinAsync(ct);
        DatabaseOnline = true;

        await Task.WhenAll(ClusterLoop(ct), Listen(ct), Maintain(ct), Every(1, RefreshAlarms, ct), Every(1, () => CheckPatterns(ct), ct), notifier.RunAsync(ct),
            Every(2, () => config.CheckFilesAsync(ct), ct), Every(2, () => discovery.RunDueAsync(ct), ct), traps.RunAsync(m => Receive(new(m, null)), ct),
            deviceLogs.RunAsync(m => Receive(new(null, m)), ct), Every(0.25, () => PassOn(ct), ct));

        try { await _cluster.LeaveAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not hand devices over; the other servers take them when the lease ends."); }
        foreach (var peer in _peers.Values) await peer.Stop.CancelAsync();
        await StopWorkers([.. _workers.Keys]);
        await saver.SettleAsync(TimeSpan.FromSeconds(5));
        try { await _buffer.FlushAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (Exception ex) { _log.LogWarning(ex, "Some readings could not be stored before stopping."); }
        await storing.CancelAsync();
        await Task.WhenAll(storage).ContinueWith(_ => { }, CancellationToken.None);
        try { await events.FinishAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (Exception ex) { _log.LogWarning(ex, "Some events could not be stored before stopping."); }
    }

    private async Task Every(double seconds, Func<Task> action, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await action(); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogWarning(ex, "A background task failed and will be retried."); }
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ClusterLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _cluster.TickAsync(ct);
                await CheckServers(ct);
                if (!DatabaseOnline) _log.LogInformation("The database is back.");
                DatabaseOnline = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (DatabaseOnline) _log.LogWarning("The database is unreachable; polling continues. {Reason}", ex.Message);
                DatabaseOnline = false;

                // Nobody could report meanwhile. When the database is back, the others get the time to do so.
                _watching = null;
                _silent.Clear();
            }
            catch (OperationCanceledException) { return; }

            try
            {
                await Reconcile(ct);
                ConnectPeers(ct);
                Ready = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogError(ex, "Could not update the list of polled devices."); }

            // A configuration change is applied at once instead of at the next heartbeat.
            try
            {
                if (await _configChanged.WaitAsync(TimeSpan.FromSeconds(config.Current.System.Cluster.HeartbeatSeconds), ct))
                {
                    _engine.Configure(config.Current.Config, DateTimeOffset.UtcNow);
                    live.KeepOnly(config.Current.Devices);

                    // Updates about devices this server did not know yet were ignored, so ask for everything again.
                    foreach (var peer in _peers.Values) await peer.Stop.CancelAsync();
                    _peers.Clear();
                }
            }
            catch (OperationCanceledException) { return; }
        }
    }

    // Servers that this one answers for, by the same shares as the devices, so that only one raises the alarm.
    private readonly ConcurrentDictionary<string, byte> _servers = [];
    private readonly Dictionary<string, DateTimeOffset> _silent = [];
    private DateTimeOffset? _watching;

    /// <summary>Raises an alarm when another server fails, and clears it when that one is back, was stopped properly or was removed.</summary>
    private async Task CheckServers(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var lease = TimeSpan.FromSeconds(config.Current.System.Cluster.LeaseSeconds);
        _watching ??= now;
        var nodes = _cluster.Known.ToDictionary(n => ServerAlarms.IdOf(n.Info.Id));
        Forget([.. _servers.Keys.Where(id => !_cluster.Owns(id))]);
        var gained = nodes.Keys.Union(await alarmStore.ServersWithAlarmsAsync(ct)).Where(id => _cluster.Owns(id) && !_servers.ContainsKey(id)).ToList();
        if (gained.Count > 0) _engine.Restore(await alarmStore.OpenAsync(gained, ct));
        foreach (var id in gained) _servers[id] = 0;

        foreach (var id in _servers.Keys)
        {
            if (nodes.GetValueOrDefault(id) is not { IsLive: false, IsStopped: false } node)
            {
                _silent.Remove(id);
                _engine.SetServer(ServerAlarms.NameOf(id), hasFailed: false, now);
                continue;
            }

            // After a start, for example of the whole site, the others may need a moment longer.
            _silent.TryAdd(id, now);
            if (node.LastSeen > now - NodeStatus.GivenUp && now - _silent[id] >= lease && now - _watching >= lease * 6)
                _engine.SetServer(ServerAlarms.NameOf(id), hasFailed: true, now);
        }
    }

    /// <summary>Starts, stops and restarts workers so they match the configuration and this server's shards.</summary>
    private async Task Reconcile(CancellationToken ct)
    {
        var current = config.Current;
        var wanted = current.Config.Devices.Where(d => _cluster.Owns(d.Id)).ToDictionary(d => d.Id);

        var lost = _mine.Keys.Where(id => !wanted.ContainsKey(id)).ToList();
        var changed = ReferenceEquals(current, _reconciled) ? [] : _workers.Where(w => wanted.TryGetValue(w.Key, out var d) && DeviceWorker.Fingerprint(d, current) != w.Value.Fingerprint)
            .Select(w => w.Key).ToList();
        await StopWorkers([.. lost, .. changed]);
        Forget(lost);

        var gained = wanted.Keys.Where(id => !_mine.ContainsKey(id)).ToList();
        if (gained.Count > 0)
        {
            try { _engine.Restore(await alarmStore.OpenAsync(gained, ct)); }
            catch (NpgsqlException ex) { _log.LogWarning("Open alarms could not be read, so some may be raised again: {Reason}", ex.Message); }
            try { await SeedCounts(gained, ct); }
            catch (NpgsqlException ex) { _log.LogWarning("Alerts that count occurrences start again from zero: {Reason}", ex.Message); }
            foreach (var id in gained)
            {
                if (live.Find(id) is { } last) GoOnFrom(last, current);
                _mine[id] = 0;
            }
            _log.LogInformation("Now responsible for {Count} more devices, {Total} in total.", gained.Count, _mine.Count);
        }

        foreach (var device in wanted.Values.Where(d => !_workers.ContainsKey(d.Id)))
        {
            var worker = new DeviceWorker(device, current, http.CreateClient("device"), _pollGate, OnPoll, _log, live.Find(device.Id));
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _workers[device.Id] = new(worker, DeviceWorker.Fingerprint(device, current), stop, Task.Run(() => worker.RunAsync(stop.Token), ct));
        }
        _reconciled = current;
    }

    /// <summary>
    /// Starts from what the previous server last read, so a port or device that fails during the takeover is still
    /// noticed as a change.
    /// </summary>
    private void GoOnFrom(DeviceStatus last, ActiveConfig current)
    {
        if (last.Connected is not { } up || last.Type is null || current.Types.GetValueOrDefault(last.Type) is not { } type) return;
        _connections[last.Id] = up;
        var states = _states.GetOrAdd(last.Id, _ => []);
        foreach (var metric in type.Metrics.Where(m => m.Kind == MetricKind.State))
            foreach (var v in last.Values.Where(v => v.Metric == metric.Id))
            {
                states[$"{v.Metric}|{v.Instance}"] = v.Value;
                if (metric.Table && metric.States.GetValueOrDefault((int)v.Value)?.Health == Health.Ok) _engine.PortWorked(last.Id, v.Instance);
            }
    }

    private async Task SeedCounts(IReadOnlyCollection<string> devices, CancellationToken ct)
    {
        var (minutes, metrics) = _engine.CountingNeeds();
        if (metrics.Count == 0) return;
        await foreach (var (device, value) in tester.ReadAsync(devices, metrics, DateTimeOffset.UtcNow.AddMinutes(-minutes), 2_000_000, ct))
            _engine.SeedCounts(device, [value]);
    }

    private async Task ReleaseShards(IReadOnlyCollection<int> shards)
    {
        var ids = _mine.Keys.Concat(_servers.Keys).Where(id => shards.Contains(_cluster.ShardOf(id))).ToList();
        await StopWorkers(ids);
        await saver.SettleAsync(TimeSpan.FromSeconds(3));
        Forget(ids);
    }

    private async Task StopWorkers(IReadOnlyCollection<string> ids)
    {
        var stopping = ids.Select(id => _workers.TryRemove(id, out var w) ? w : null).OfType<Running>().ToList();
        foreach (var w in stopping) await w.Stop.CancelAsync();
        await Task.WhenAll(stopping.Select(w => w.Task));
        foreach (var w in stopping) w.Stop.Dispose();
    }

    private void Forget(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        var leaving = ids.ToHashSet();
        live.HandOver(_engine.Current().Where(a => leaving.Contains(a.Device)), DateTimeOffset.UtcNow);
        _engine.Release(ids);
        _filter.Forget(ids.ToHashSet());
        foreach (var id in ids)
        {
            _mine.TryRemove(id, out _);
            _servers.TryRemove(id, out _);
            _states.TryRemove(id, out _);
            _connections.TryRemove(id, out _);
        }
    }

    private void OnPoll(PollResult result)
    {
        Interlocked.Increment(ref _polls);
        live.Update(result.Status, options.NodeId);
        if (!result.Device.Enabled) return;
        if (NoteChanges(result)) discovery.PortUp(result.Device.Id);
        _engine.Observe(result.Device, result.Status.Type, result.Readings, DateTimeOffset.UtcNow);
        foreach (var reading in result.Readings)
            if (reading.Definition is { } metric)
                foreach (var v in reading.Values)
                {
                    var series = new SeriesKey(result.Device.Id, v.Metric, v.Instance);
                    if (_filter.ShouldStore(series, metric, v.Value, v.Time)) _buffer.Add(new(series, v.Time, v.Value));
                }
    }

    /// <summary>
    /// Adds state changes and lost connections to the event history. Returns true if a port changed to
    /// working. The first poll only sets the starting point.
    /// </summary>
    private bool NoteChanges(PollResult result)
    {
        var (id, now) = (result.Device.Id, DateTimeOffset.UtcNow);
        if (result.Status.Connected is { } up)
        {
            if (_connections.TryGetValue(id, out var was) && was != up)
                events.Add(new()
                {
                    Time = now, Device = id, Kind = EventKind.Connection, Source = ConfigValidator.ReachableMetric, Value = up ? 1 : 0,
                    Text = up ? "Connected again" : $"Disconnected. {result.Status.LastError}".Trim(),
                });
            _connections[id] = up;
        }

        var states = _states.GetOrAdd(id, _ => []);
        var portUp = false;
        foreach (var reading in result.Readings.Where(r => r.Definition is { Kind: MetricKind.State }))
            foreach (var v in reading.Values)
            {
                var metric = reading.Definition!;
                var key = $"{v.Metric}|{v.Instance}";
                if (states.TryGetValue(key, out var before) && before != v.Value)
                {
                    Health Of(double value) => metric.States.GetValueOrDefault((int)value)?.Health ?? Health.Unknown;
                    portUp |= metric.Table && Of(v.Value) == Health.Ok && Of(before) != Health.Ok;
                    if (metric.Events)
                        events.Add(new()
                        {
                            Time = v.Time, Device = id, Kind = EventKind.State, Source = v.Metric, Instance = v.Instance, Value = v.Value,
                            Text = $"{metric.Name} {v.Instance}".Trim() + $": {DeviceRules.Format(metric, before)} \u2192 {DeviceRules.Format(metric, v.Value)}",
                        });
                }
                states[key] = v.Value;
            }
        return portUp;
    }

    private void OnAlarm(Alarm alarm, AlarmEvent happened)
    {
        var shard = _cluster.ShardOf(alarm.Device);
        if (!_cluster.Owned.TryGetValue(shard, out var epoch)) return;
        var open = alarm.ClearedAt is null
            || alarm.AcknowledgedAt is null && config.Current.System.Alarms.KeepClearedUntilAcknowledged;
        saver.Add(new(alarm, happened, open, shard, epoch));
    }

    private readonly Dictionary<string, (PatternEvaluator Evaluator, string Fingerprint)> _patterns = [];
    private HashSet<string>? _knownPatterns;
    private long _trapsRead;

    /// <summary>
    /// Follows the combined alerts whose first device this server polls. The devices of the other steps
    /// may belong to other servers, whose readings and traps arrive through the live links.
    /// </summary>
    private async Task CheckPatterns(CancellationToken ct)
    {
        var rules = config.Current.Config.PatternRules.Where(r => r.Enabled).ToList();
        _knownPatterns ??= [.. rules.Select(r => r.Id)];
        var mine = rules.Where(r => _mine.ContainsKey(r.Steps[0].Device)).ToDictionary(r => r.Id);
        foreach (var id in _patterns.Keys.Where(id => !mine.ContainsKey(id)).ToList()) _patterns.Remove(id);

        var traps = live.NewTraps(ref _trapsRead);
        foreach (var rule in mine.Values)
        {
            var fingerprint = JsonSerializer.Serialize(rule, NmsJson.Options);
            if (!_patterns.TryGetValue(rule.Id, out var pattern) || pattern.Fingerprint != fingerprint)
            {
                pattern = (new(rule), fingerprint);

                // After a restart or takeover the last minutes are read again. A new rule starts from now.
                if (_knownPatterns.Contains(rule.Id))
                {
                    try
                    {
                        var (readings, seen) = await tester.ReadStepsAsync(rule, DateTimeOffset.UtcNow.AddMinutes(-rule.WithinMinutes - 6), ct);
                        foreach (var (device, value) in readings.OrderBy(r => r.Value.Time)) pattern.Evaluator.Reading(device, value);
                        foreach (var trap in seen) pattern.Evaluator.Trap(trap.Device, trap.Oid, trap.Time);
                    }
                    catch (NpgsqlException ex) { _log.LogWarning("The combined alert {Rule} starts without its recent history: {Reason}", rule.Name, ex.Message); }
                }
                _patterns[rule.Id] = pattern;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var device in rule.Steps.Select(s => s.Device).Distinct())
            {
                if (live.Find(device) is not { Connected: { } up } status) continue;
                pattern.Evaluator.Reading(device, new(ConfigValidator.ReachableMetric, "", up ? 1 : 0, now));
                if (!up) pattern.Evaluator.Lost(device);
                else foreach (var value in status.Values) pattern.Evaluator.Reading(device, value);
            }
            foreach (var trap in traps) pattern.Evaluator.Trap(trap.Device, trap.Oid, trap.Time);
            _engine.SetPattern(rule, pattern.Evaluator.IsMet(now), now);
        }
        _knownPatterns = [.. rules.Select(r => r.Id)];
    }

    private Task RefreshAlarms()
    {
        _nodes = FindNodes();
        live.SetAlarms(options.NodeId, _engine.Current());
        var current = config.Current;
        live.RefreshAlarms(new(current.Config, current.Devices), _cluster.LiveNodes.Select(n => n.Id).Append(options.NodeId).ToHashSet());

        // Someone who has taken note of an incident does not have to acknowledge each side effect as well.
        AcknowledgeRelated(live.Alarms.Where(a => a.AcknowledgedAt is not null).ToDictionary(a => a.Id));
        return Task.CompletedTask;
    }

    private void Receive(DeviceMessage m)
    {
        if (!Take(m) && _forOthers.Count < MaxWaiting) _forOthers.Enqueue((m, DateTimeOffset.UtcNow, default));
    }

    private const int MaxWaiting = 20_000;

    /// <summary>
    /// Passes messages about other servers' devices on. While devices move from one server to another, for example
    /// after a crash, nobody polls them for some seconds, so a message is kept until a server has taken it.
    /// </summary>
    private async Task PassOn(CancellationToken ct)
    {
        var keep = TimeSpan.FromSeconds(config.Current.System.Cluster.LeaseSeconds * 3);
        for (var left = _forOthers.Count; left > 0;)
        {
            var now = DateTimeOffset.UtcNow;
            var batch = new List<(DeviceMessage Message, DateTimeOffset Received)>();
            for (; left > 0 && batch.Count < 100 && _forOthers.TryDequeue(out var item); left--)
            {
                if (item.Next > now) _forOthers.Enqueue(item);
                else if (!Take(item.Message with { Age = (now - item.Received).TotalSeconds })) batch.Add((item.Message, item.Received));
            }
            if (batch.Count == 0) continue;

            var taken = new bool[batch.Count];
            await Task.WhenAll(_cluster.LiveNodes.Where(n => n.Id != options.NodeId).Select(async n =>
            {
                try
                {
                    using var client = PeerClient(n, TimeSpan.FromSeconds(3));
                    using var response = await client.PostAsJsonAsync("internal/messages", batch.Select(b => b.Message with { Age = (now - b.Received).TotalSeconds }), NmsJson.Options, ct);
                    var answers = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<List<bool>>(ct);
                    for (var i = 0; i < taken.Length; i++) if (answers![i]) taken[i] = true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogDebug(ex, "Could not pass messages to {Node}.", n.Id); }
            }));
            for (var i = 0; i < taken.Length; i++)
                if (!taken[i] && now - batch[i].Received < keep) _forOthers.Enqueue((batch[i].Message, batch[i].Received, now.AddSeconds(1)));
        }
    }

    /// <summary>Handles a message if this server polls the device. Returns false if it does not.</summary>
    public bool Take(DeviceMessage m)
    {
        var id = m.Trap?.Device ?? m.Log!.Device;
        if (!_mine.ContainsKey(id) || !config.Current.Devices.TryGetValue(id, out var device)) return false;
        var now = DateTimeOffset.UtcNow;
        if (m.Trap is { } trap && events.IsNew(id, trap.Stamp, trap.Oid, trap.Variables, now)) HandleTrap(device, trap, now.AddSeconds(-m.Age));
        if (m.Log is { } line && events.IsNewLog(id, line.Raw, line.Via, now)) HandleLog(device, line, now.AddSeconds(-m.Age));
        return true;
    }

    private void HandleTrap(DeviceDef device, TrapMessage trap, DateTimeOffset at)
    {
        var current = config.Current.Config;
        events.AddTrap(current, device.Id, trap.Oid, trap.Variables, at);
        if (current.PatternRules.Any(r => r.Enabled && r.Steps.Any(s => s.Device == device.Id && s.Oid == trap.Oid)))
            live.NoteTrap(new(Guid.CreateVersion7(), device.Id, trap.Oid, at), own: true);
        _engine.Trap(device, live.Find(device.Id)?.Type, trap.Oid, trap.Variables, at);
        PollIf(device, r => r.LogText is null && r.Oid == trap.Oid);
        if (trap.Oid == TrapReceiver.LinkUp) discovery.PortUp(device.Id);
    }

    private void HandleLog(DeviceDef device, LogMessage m, DateTimeOffset at)
    {
        events.AddLog(device.Id, m.Level, m.Facility, m.Program, m.Text, config.Current.System.Logs.MaxPerMinute, at);
        foreach (var text in config.Current.Config.PatternRules.Where(r => r.Enabled).SelectMany(r => r.Steps)
                     .Where(s => s.Device == device.Id && s.LogText is not null && LogText.Contains(m.Text, s.LogText)).Select(s => s.LogText!).Distinct())
            live.NoteTrap(new(Guid.CreateVersion7(), device.Id, LogText.Key(text), at), own: true);
        _engine.Log(device, live.Find(device.Id)?.Type, m.Text, at);
        PollIf(device, r => r.LogText is not null && LogText.Contains(m.Text, r.LogText));
    }

    private void PollIf(DeviceDef device, Func<TrapRuleDef, bool> isMeant)
    {
        if (config.Current.Config.TrapRules.Any(r => r is { Enabled: true, Poll: true } && isMeant(r)) && _workers.TryGetValue(device.Id, out var running)) running.Worker.PollNow();
    }

    private HttpClient PeerClient(NodeInfo node, TimeSpan timeout)
    {
        var client = http.CreateClient("peer");
        client.BaseAddress = new(node.Url);
        client.Timeout = timeout;
        client.DefaultRequestHeaders.Add(KeyHeader, options.ClusterKey);
        return client;
    }

    private void ConnectPeers(CancellationToken ct)
    {
        var nodes = _cluster.LiveNodes.Where(n => n.Id != options.NodeId).ToDictionary(n => n.Id);
        foreach (var id in _peers.Keys.Where(id => !nodes.ContainsKey(id)).ToList())
        {
            _peers.Remove(id, out var gone);
            gone.Stop.Cancel();
            _peersOnline.TryRemove(id, out _);
        }
        foreach (var node in nodes.Values.Where(n => !_peers.ContainsKey(n.Id)))
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _peers[node.Id] = (stop, Task.Run(() => FollowPeer(node, stop.Token), ct));
        }
    }

    private async Task FollowPeer(NodeInfo node, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = PeerClient(node, Timeout.InfiniteTimeSpan);
                await using var stream = await client.GetStreamAsync("internal/live", ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct) is { } line)
                {
                    var update = JsonSerializer.Deserialize<LiveUpdate>(line, NmsJson.Options)!;
                    _peersOnline[node.Id] = true;
                    foreach (var device in update.Devices.Where(d => !_mine.ContainsKey(d.Id) && config.Current.Devices.ContainsKey(d.Id)))
                        live.Update(device, node.Id);
                    live.SetAlarms(node.Id, update.Alarms ?? []);
                    foreach (var trap in update.Traps ?? []) live.NoteTrap(trap, own: false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogDebug(ex, "Lost the link to {Node}.", node.Id); }
            catch (OperationCanceledException) { return; }
            _peersOnline[node.Id] = false;
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Hears about edits and acknowledgements made on other servers.</summary>
    private async Task Listen(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await db.OpenConnectionAsync(ct);
                connection.Notification += (_, e) =>
                {
                    if (e.Channel == ConfigStore.Topic) _ = Safely(() => config.ReloadAsync(ct));
                    else if (Guid.TryParse(e.Payload, out var id)) _ = Safely(async () => Acknowledged(await alarmStore.GetAsync(id, ct)));
                };
                await using (var listen = new NpgsqlCommand($"listen {ConfigStore.Topic}; listen {AlarmStore.AcknowledgedTopic}", connection))
                    await listen.ExecuteNonQueryAsync(ct);

                // Catch up on anything missed while not listening.
                await config.ReloadAsync(ct);
                while (true)
                {
                    foreach (var alarm in (await alarmStore.OpenAsync([.. _mine.Keys, .. _servers.Keys], ct)).Where(a => a.AcknowledgedAt is not null)) Acknowledged(alarm);
                    var until = DateTime.UtcNow.AddMinutes(1);
                    while (DateTime.UtcNow < until) await connection.WaitAsync(until - DateTime.UtcNow, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogDebug(ex, "Not hearing from the database."); }
            catch (OperationCanceledException) { return; }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void Acknowledged(Alarm? alarm)
    {
        if (alarm?.AcknowledgedAt is not { } at) return;
        AcknowledgeRelated(new() { [alarm.Id] = alarm });
        _engine.Acknowledge(alarm.Device, alarm.Id, alarm.AcknowledgedBy ?? "", at);
    }

    private void AcknowledgeRelated(Dictionary<Guid, Alarm> acknowledged)
    {
        if (acknowledged.Count == 0) return;
        foreach (var a in live.Alarms)
            if (a is { PartOf: { } id, AcknowledgedAt: null } && acknowledged.TryGetValue(id, out var main) && _mine.ContainsKey(a.Device))
                _engine.Acknowledge(a.Device, a.Id, main.AcknowledgedBy ?? "", main.AcknowledgedAt!.Value);
    }

    private async Task Safely(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not apply a change from the database."); }
    }

    private async Task Maintain(CancellationToken ct)
    {
        var nextCleanup = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await history.SummariseAsync(TimeSpan.FromSeconds(30), ct);
                if (DateTime.UtcNow > nextCleanup)
                {
                    var storage = config.Current.System.Storage;
                    foreach (var name in await history.DropExpiredAsync(storage.RawRetentionDays, storage.SummaryRetentionDays, ct))
                        _log.LogInformation("Deleted expired history {Name}.", name);
                    await eventStore.DropExpiredAsync(storage.EventRetentionDays, storage.LogRetentionDays, ct);
                    await using var clean = db.CreateCommand("""
                        delete from alarms where not is_open and raised_at < now() - $1;
                        """);
                    clean.Parameters.Add(new() { Value = TimeSpan.FromDays(storage.AlarmRetentionDays) });
                    await clean.ExecuteNonQueryAsync(ct);
                    await using var sessions = db.CreateCommand("delete from sessions where expires_at < now()");
                    await sessions.ExecuteNonQueryAsync(ct);
                    nextCleanup = DateTime.UtcNow.AddHours(1);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _log.LogDebug(ex, "Database maintenance will be retried."); }
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
