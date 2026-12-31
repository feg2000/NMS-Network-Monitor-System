using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>Follows the steps of one combined alert. Not thread-safe.</summary>
public sealed class PatternEvaluator(PatternRuleDef rule)
{
    private sealed class Step
    {
        /// <summary>Last known truth of each row; empty while the device does not answer.</summary>
        public readonly Dictionary<string, bool> Rows = [];
        public DateTimeOffset? Since;
        public readonly List<DateTimeOffset> Began = [];
    }

    private readonly Step[] _steps = [.. rule.Steps.Select(_ => new Step())];
    private TimeSpan Window => TimeSpan.FromMinutes(rule.WithinMinutes);

    public void Reading(string device, MetricValue v)
    {
        for (var i = 0; i < _steps.Length; i++)
        {
            var (definition, step) = (rule.Steps[i], _steps[i]);
            if (definition.Device != device || definition.Metric != v.Metric) continue;
            if (definition.Instance is not null && !PortNames.Same(definition.Instance, v.Instance)) continue;

            var before = step.Rows.Values.Any(t => t);
            var known = step.Rows.ContainsKey(v.Instance);
            step.Rows[v.Instance] = AlarmEngine.IsTrue(definition.When, v.Value, definition.Value);
            var now = step.Rows.Values.Any(t => t);

            // If it is already true when first seen, it is ongoing, but when it began is unknown.
            if (now && !before)
            {
                step.Since = v.Time;
                if (known) step.Began.Add(v.Time);
            }
            else if (!now) step.Since = null;
        }
    }

    /// <summary>The device stopped answering, so what its other readings are now is unknown.</summary>
    public void Lost(string device)
    {
        for (var i = 0; i < _steps.Length; i++)
            if (rule.Steps[i] is { Metric: not null } d && d.Device == device && d.Metric != ConfigValidator.ReachableMetric)
            {
                _steps[i].Rows.Clear();
                _steps[i].Since = null;
            }
    }

    /// <param name="oid">For a log message, LogText.Key of the text that a step looks for.</param>
    public void Trap(string device, string oid, DateTimeOffset time)
    {
        for (var i = 0; i < _steps.Length; i++)
            if (rule.Steps[i] is var s && s.Device == device && (s.LogText is null ? s.Oid : LogText.Key(s.LogText)) == oid) _steps[i].Began.Add(time);
    }

    /// <summary>True if every step began within the time before now, or is still true if that counts.</summary>
    public bool IsMet(DateTimeOffset now)
    {
        var after = DateTimeOffset.MinValue;
        foreach (var step in _steps)
        {
            step.Began.RemoveAll(t => now - t > Window);
            IEnumerable<DateTimeOffset> times = step.Began;
            if (rule.CountOngoing && step.Since is { } since) times = times.Append(since);

            // For an order, the earliest suitable time leaves the most room for the steps that follow.
            var suitable = times.Where(t => !rule.InOrder || t >= after).Order().Take(1).ToList();
            if (suitable.Count == 0) return false;
            if (rule.InOrder) after = suitable[0];
        }
        return true;
    }

    public static string Describe(PatternRuleDef rule, NmsConfig config)
    {
        var devices = config.Devices.ToDictionary(d => d.Id);
        return string.Join(rule.InOrder ? ", then " : ", ", rule.Steps.Select(s =>
        {
            var device = devices.GetValueOrDefault(s.Device) is { Name.Length: > 0 } d ? d.Name : s.Device;
            return $"{device}: {(string.IsNullOrWhiteSpace(s.Label) ? DescribeStep(s, config.DeviceTypes) : s.Label)}";
        }));
    }

    public static string DescribeStep(PatternStepDef s, IEnumerable<DeviceTypeDef> types)
    {
        if (s.LogText is not null) return $"Log message \"{s.LogText}\"";
        if (s.Oid is not null) return TrapText.Describe(new(), s.Oid, new Dictionary<string, string>());
        if (s.Metric == ConfigValidator.ReachableMetric) return s.Value == 0 ? "Disconnected" : "Connected";
        var metric = types.SelectMany(t => t.Metrics).FirstOrDefault(m => m.Id == s.Metric);
        var words = s.When switch { Comparison.Above => "above ", Comparison.Below => "below ", Comparison.NotEqual => "not ", _ => "" };
        return $"{metric?.Name ?? s.Metric} {s.Instance}".Trim() + $" {words}{DeviceRules.Format(metric, s.Value)}";
    }

    public static string Message(PatternRuleDef rule, NmsConfig config) =>
        rule.Message.Replace("{rule}", rule.Name).Replace("{steps}", Describe(rule, config));

    /// <summary>Finds the periods in which past events would have met the rule.</summary>
    public static List<(DateTimeOffset From, DateTimeOffset? To)> Replay(PatternRuleDef rule,
        IEnumerable<(string Device, MetricValue Value)> readings, IEnumerable<TrapSeen> traps, DateTimeOffset until)
    {
        var evaluator = new PatternEvaluator(rule);
        var found = new List<(DateTimeOffset, DateTimeOffset?)>();
        DateTimeOffset? since = null;

        // Something that began stops counting when the time is over, so that moment is checked as well.
        var changes = new PriorityQueue<Action?, (DateTimeOffset, int)>();
        var number = 0;
        foreach (var (device, v) in readings) changes.Enqueue(() => evaluator.Reading(device, v), (v.Time, number++));
        foreach (var t in traps) changes.Enqueue(() => evaluator.Trap(t.Device, t.Oid, t.Time), (t.Time, number++));
        while (changes.TryDequeue(out var change, out var at) && at.Item1 <= until)
        {
            if (change is not null)
            {
                change();
                changes.Enqueue(null, (at.Item1 + evaluator.Window + TimeSpan.FromSeconds(1), number++));
            }
            var met = evaluator.IsMet(at.Item1);
            if (met && since is null) since = at.Item1;
            else if (!met && since is not null)
            {
                found.Add((since.Value, at.Item1));
                since = null;
            }
        }
        if (since is not null) found.Add((since.Value, null));
        found.Reverse();
        return found;
    }
}
