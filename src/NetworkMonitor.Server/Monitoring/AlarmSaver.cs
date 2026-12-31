using System.Threading.Channels;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>Saves alarm changes in order, and keeps retrying while the database is unreachable.</summary>
public sealed class AlarmSaver(AlarmStore store, ConfigStore config, ILogger<AlarmSaver> log)
{
    private readonly Channel<AlarmChange> _queue = Channel.CreateUnbounded<AlarmChange>(new() { SingleReader = true });
    private int _waiting;

    public int Waiting => Volatile.Read(ref _waiting);

    public void Add(AlarmChange change)
    {
        Interlocked.Increment(ref _waiting);
        _queue.Writer.TryWrite(change);
    }

    /// <summary>Waits for queued changes to be saved, for example before handing devices over.</summary>
    public async Task SettleAsync(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (Waiting > 0 && DateTime.UtcNow < until) await Task.Delay(20);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var change in _queue.Reader.ReadAllAsync(ct))
        {
            var failing = false;
            while (true)
            {
                try
                {
                    var current = config.Current;
                    var channels = change.Event == AlarmEvent.Acknowledged ? [] : current.ExternalChannels(change.Alarm.Channels);
                    var delay = TimeSpan.FromSeconds(current.System.Alarms.NotifyDelaySeconds);
                    if (!await store.SaveAsync(change, channels, delay, ct))
                        log.LogWarning("Did not save an alarm for {Device}: another server is now responsible for it.", change.Alarm.Device);
                    if (failing) log.LogInformation("Saving alarms again.");
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (!failing) log.LogWarning(ex, "Cannot save alarms; retrying until the database is back.");
                    failing = true;
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            }
            Interlocked.Decrement(ref _waiting);
        }
    }
}
