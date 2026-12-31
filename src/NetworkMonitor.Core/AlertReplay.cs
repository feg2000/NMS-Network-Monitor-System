using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>Runs an alert rule over past readings with the same engine that is used live.</summary>
public static class AlertReplay
{
    public static List<Alarm> Run(AlarmRuleDef rule, DeviceDef device, string? type, Func<string, MetricDef?> metric,
        IReadOnlyList<MetricValue> readings, DateTimeOffset until)
    {
        var engine = new AlarmEngine();
        var alarms = new Dictionary<Guid, Alarm>();
        engine.Changed += (alarm, _) => alarms[alarm.Id] = alarm;
        engine.Configure(new()
        {
            System = new() { Alarms = new() { KeepClearedUntilAcknowledged = false } }, Devices = [device], AlarmRules = [rule],
        }, DateTimeOffset.MinValue);

        // Only changes are stored, so between two readings the rule is also checked when its delay or counting time ends.
        var waits = new List<TimeSpan>();
        if (rule.ForSeconds > 0) waits.Add(TimeSpan.FromSeconds(rule.ForSeconds));
        waits.AddRange(rule.AllConditions().Where(c => c.Counts()).Select(c => TimeSpan.FromMinutes(c.WithinMinutes!.Value) + TimeSpan.FromSeconds(1)));

        var checks = new PriorityQueue<DateTimeOffset, DateTimeOffset>();
        var rows = new Dictionary<string, Dictionary<string, MetricValue>>();
        for (var i = 0; i < readings.Count;)
        {
            var time = readings[i].Time;
            for (; i < readings.Count && readings[i].Time == time; i++)
            {
                if (!rows.TryGetValue(readings[i].Metric, out var values)) rows[readings[i].Metric] = values = [];
                values[readings[i].Instance] = readings[i];
            }
            List<MetricReading> current = [.. rows.Select(r => new MetricReading(r.Key, metric(r.Key), [.. r.Value.Values]))];
            engine.Observe(device, type, current, time);
            var next = i < readings.Count ? readings[i].Time : until;
            foreach (var wait in waits) checks.Enqueue(time + wait, time + wait);
            while (checks.TryPeek(out var at, out _) && at < next)
            {
                checks.Dequeue();
                engine.Observe(device, type, current, at);
            }
        }
        return [.. alarms.Values.OrderByDescending(a => a.RaisedAt)];
    }
}
