using System.Net;
using System.Text.Json;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Snmp;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

public sealed record PollResult(DeviceDef Device, DeviceStatus Status, IReadOnlyList<MetricReading> Readings);

/// <summary>Polls one device until cancelled.</summary>
public sealed class DeviceWorker(DeviceDef device, ActiveConfig config, HttpClient http, SemaphoreSlim gate,
    Action<PollResult> publish, ILogger log, DeviceStatus? last = null)
{
    private static readonly TimeSpan IdentifyEvery = TimeSpan.FromMinutes(5);
    private readonly CounterRates _rates = new();
    private readonly Dictionary<string, Dictionary<string, string>> _rowNames = [];
    private DeviceIdentity? _identity;
    private DeviceTypeDef? _detected;
    private DateTimeOffset _identifiedAt;
    private DateTimeOffset? _lastSeen;
    private IReadOnlyList<MetricReading> _readings = [];
    private List<MetricValue> _lastValues = [];
    private SnmpSession? _snmp;
    private int _failures;
    private bool? _connected;

    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Polls soon instead of at the next regular time.</summary>
    public void PollNow()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Changes when anything that affects polling this device changes.</summary>
    public static string Fingerprint(DeviceDef device, ActiveConfig config) => JsonSerializer.Serialize(new
    {
        device,
        types = config.Config.DeviceTypes.Where(t => device.Type == ConfigValidator.AutoType || t.Id == device.Type),
        identify = config.Config.DeviceTypes.Select(t => new { t.Id, t.Icon, t.Identify }),
        credential = config.Config.Credentials.FirstOrDefault(c => c.Id == device.Credential),
        config.System.Polling,
    }, NmsJson.Options);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (!device.Enabled || device.Type == ConfigValidator.UnmanagedType)
            {
                Publish(null);
                return;
            }
            GoOn();

            // Spread the first polls, so thousands of devices are not all asked in the same instant.
            await Task.Delay(TimeSpan.FromSeconds(Interval * Random.Shared.NextDouble()), ct);
            var next = DateTimeOffset.UtcNow;
            while (true)
            {
                await gate.WaitAsync(ct);
                try { await PollAsync(ct); }
                finally { gate.Release(); }

                // A fixed schedule, so small delays do not add up. After a long delay, missed polls are skipped.
                next = next.AddSeconds(Interval);
                var now = DateTimeOffset.UtcNow;
                if (next <= now) next = now;
                else if (await _wake.WaitAsync(next - now, ct))
                {
                    // Gives the device time to update its tables, and limits how often a flood of traps can cause a poll.
                    await Task.Delay(TimeSpan.FromSeconds(0.7), ct);
                    next = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { log.LogError(ex, "Polling {Device} stopped unexpectedly.", device.Id); }
    }

    /// <summary>
    /// After a takeover or a new setting, the device keeps its last known status until the first poll. Otherwise all
    /// screens would show it as unknown for a moment.
    /// </summary>
    private void GoOn()
    {
        if (last is { Connected: not null } && last.Address == device.Address)
        {
            (_connected, _lastSeen, _identity, _lastValues) = (last.Connected, last.LastSeen, last.Identity, last.Values);
            _detected = last.DetectedType is null ? null : config.Types.GetValueOrDefault(last.DetectedType);
        }
        Publish(_connected is null ? null : last!.LastError, polled: false);
    }

    private DeviceTypeDef? Type => device.Type == ConfigValidator.AutoType ? _detected : config.Types.GetValueOrDefault(device.Type);
    private double Interval => device.IntervalSeconds ?? Type?.IntervalSeconds ?? config.System.Polling.IntervalSeconds;

    private async Task PollAsync(CancellationToken ct)
    {
        try
        {
            _readings = Type?.Protocol switch
            {
                Protocol.OpenMetrics => await ReadOpenMetrics(Type, ct),
                Protocol.Ping => await ReadPing(Type, ct),
                _ => await ReadSnmp(ct),
            };
            _failures = 0;
            _connected = true;
            _lastValues = [.. _readings.SelectMany(r => r.Values)];
            _lastSeen = DateTimeOffset.UtcNow;
            Publish(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is SnmpFailure or HttpRequestException or OperationCanceledException or FormatException
            or InvalidOperationException or System.Net.Sockets.SocketException or IOException)
        {
            _failures++;
            _snmp = null;
            if (_failures >= config.System.Polling.FailuresBeforeDown)
            {
                _connected = false;
                _identifiedAt = default;   // it may come back as different equipment
            }
            Publish(ex is OperationCanceledException ? "No response." : ex.Message);
        }
    }

    private void Publish(string? error, bool polled = true)
    {
        var detected = _detected;
        var type = Type;
        List<MetricReading> readings = polled && _connected is { } up
            ? [new(ConfigValidator.ReachableMetric, null, [new(ConfigValidator.ReachableMetric, "", up ? 1 : 0, DateTimeOffset.UtcNow)])]
            : [];
        if (error is null && polled) readings.AddRange(_readings);

        publish(new(device, new()
        {
            Id = device.Id,
            Name = device.Name.Length > 0 ? device.Name : device.Id,
            Type = type?.Id ?? (device.Type == ConfigValidator.UnmanagedType ? device.Type : null),
            DetectedType = detected?.Id,
            Icon = detected?.Icon ?? device.Attributes.GetValueOrDefault(DiscoveryAttributes.Icon) ?? type?.Icon ?? "device",
            Site = device.Site,
            Address = device.Address,
            Port = device.Port ?? type?.Port ?? 161,
            Parent = device.Parent,
            Enabled = device.Enabled,
            Connected = _connected,
            LastSeen = _lastSeen,
            LastError = error,
            Identity = _identity,
            SettingsUrl = (device.SettingsUrl ?? (detected ?? type)?.SettingsUrl)?.Replace("{address}", device.Address),
            Tags = device.Tags,
            Attributes = device.Attributes,
            Values = _lastValues,
        }, readings));
    }

    private async Task<IPAddress> FindAddress(CancellationToken ct) => IPAddress.TryParse(device.Address, out var ip)
        ? ip
        : (await Dns.GetHostAddressesAsync(device.Address, System.Net.Sockets.AddressFamily.InterNetwork, ct)).FirstOrDefault()
            ?? throw new SnmpFailure($"'{device.Address}' has no address in DNS.");

    private async Task<IReadOnlyList<MetricReading>> ReadPing(DeviceTypeDef type, CancellationToken ct)
    {
        var polling = config.System.Polling;
        var time = await Pinger.TryAsync(await FindAddress(ct), TimeSpan.FromSeconds(polling.TimeoutSeconds), polling.Retries, ct)
            ?? throw new SnmpFailure("No answer to ping.");
        var now = DateTimeOffset.UtcNow;
        return [.. type.Metrics.Select(m => Reading(m, [("", time)], now))];
    }

    private async Task<IReadOnlyList<MetricReading>> ReadSnmp(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var polling = config.System.Polling;
        if (_snmp is null)
        {
            _snmp = new(new(await FindAddress(ct), device.Port ?? Type?.Port ?? 161), config.Access(device.Credential!),
                TimeSpan.FromSeconds(polling.TimeoutSeconds), polling.Retries);
        }
        if (now - _identifiedAt > IdentifyEvery)
        {
            _identity = await _snmp.IdentifyAsync(ct);
            _detected = DeviceRules.Identify(config.Config.DeviceTypes, _identity);
            _identifiedAt = now;
            _rowNames.Clear();
        }

        if (Type is not { Protocol: Protocol.Snmp } type)
        {
            await _snmp.GetAsync([SnmpSession.SysObjectId], ct);
            return [];
        }

        // Asking for at least one object keeps this a real reachability check for every type.
        var scalars = type.Metrics.Where(m => !m.Table).ToList();
        var values = (await _snmp.GetAsync([.. scalars.Select(m => m.Oid!).DefaultIfEmpty(SnmpSession.SysObjectId).Distinct()], ct))
            .ToLookup(v => SnmpSession.Text(v.Id));
        var readings = scalars.Select(m => Reading(m, values[m.Oid!].Select(v => ("", SnmpSession.Number(v))), now)).ToList();

        foreach (var metric in type.Metrics.Where(m => m.Table))
        {
            var names = metric.InstanceNameOid is null ? null : await RowNames(metric.InstanceNameOid, ct);
            var rows = await _snmp.WalkAsync(metric.Oid!, ct);
            readings.Add(Reading(metric, rows.Select(v =>
            {
                var index = SnmpSession.Text(v.Id)[(metric.Oid!.Length + 1)..];
                return (names?.GetValueOrDefault(index) ?? index, SnmpSession.Number(v));
            }), now));
        }
        return readings;
    }

    private async Task<Dictionary<string, string>> RowNames(string oid, CancellationToken ct)
    {
        if (_rowNames.TryGetValue(oid, out var names)) return names;
        names = (await _snmp!.WalkAsync(oid, ct)).Select(SnmpSession.Row)
            .Where(r => r.Text.Length > 0).ToDictionary(r => r.Oid[(oid.Length + 1)..], r => r.Text);
        return _rowNames[oid] = names;
    }

    private async Task<IReadOnlyList<MetricReading>> ReadOpenMetrics(DeviceTypeDef type, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(config.System.Polling.TimeoutSeconds));
        var url = $"http://{device.Address}:{device.Port ?? type.Port}{type.Path}";
        var samples = OpenMetricsText.Parse(await http.GetStringAsync(url, limit.Token));
        var now = DateTimeOffset.UtcNow;
        return [.. type.Metrics.Select(m => Reading(m, samples
            .Where(s => s.Name == m.Sample && m.Labels.All(l => s.Labels.GetValueOrDefault(l.Key) == l.Value))
            .Select(s => (m.InstanceLabel is null ? "" : s.Labels.GetValueOrDefault(m.InstanceLabel, ""), (double?)s.Value)), now))];
    }

    private MetricReading Reading(MetricDef metric, IEnumerable<(string Instance, double? Raw)> rows, DateTimeOffset now)
    {
        var values = new Dictionary<string, MetricValue>();
        foreach (var (instance, raw) in rows)
        {
            var value = metric.Kind == MetricKind.Counter && raw is { } total ? _rates.Next($"{metric.Id}|{instance}", total, now) : raw;
            if (value is { } v && double.IsFinite(v))
                values[instance] = new(metric.Id, instance, v * metric.Scale + metric.Offset, now);
        }
        return new(metric.Id, metric, [.. values.Values]);
    }
}
