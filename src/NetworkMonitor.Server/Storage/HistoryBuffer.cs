using System.Threading.Channels;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Storage;

/// <summary>Decides which readings are worth storing. Not thread-safe per series, which one poller owns.</summary>
public sealed class HistoryFilter
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SeriesKey, (double Value, DateTimeOffset Time)> _stored = [];

    public bool ShouldStore(SeriesKey series, MetricDef metric, double value, DateTimeOffset time)
    {
        if (!metric.History || !double.IsFinite(value)) return false;
        if (_stored.TryGetValue(series, out var last)
            && Math.Abs(value - last.Value) <= metric.Deadband
            && (time - last.Time).TotalSeconds < metric.StoreAtLeastEverySeconds) return false;
        _stored[series] = (value, time);
        return true;
    }

    public void Forget(IReadOnlySet<string> devices)
    {
        foreach (var key in _stored.Keys.Where(k => devices.Contains(k.Device))) _stored.TryRemove(key, out _);
    }
}

/// <summary>Holds readings until they are stored. During a database outage the oldest are dropped once it is full.</summary>
public sealed class HistoryBuffer(HistoryStore store, int capacity, ILogger<HistoryBuffer> log)
{
    private const int BatchSize = 50_000;
    private readonly Channel<Reading> _queue = Channel.CreateBounded<Reading>(
        new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly List<Reading> _batch = [];
    private long _written;

    public int Waiting => _queue.Reader.Count + _batch.Count;
    public long Written => Interlocked.Read(ref _written);

    public void Add(Reading reading) => _queue.Writer.TryWrite(reading);

    public async Task RunAsync(CancellationToken ct)
    {
        var failing = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FlushAsync(ct);
                if (failing) log.LogInformation("Storing readings again.");
                failing = false;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (!failing) log.LogWarning(ex, "Cannot store readings; keeping them in memory until the database is back.");
                failing = true;
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Writes everything that is waiting. A failed batch is kept and retried first.</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        while (true)
        {
            while (_batch.Count < BatchSize && _queue.Reader.TryRead(out var reading)) _batch.Add(reading);
            if (_batch.Count == 0) return;
            await store.WriteAsync(_batch, ct);
            Interlocked.Add(ref _written, _batch.Count);
            _batch.Clear();
        }
    }
}
