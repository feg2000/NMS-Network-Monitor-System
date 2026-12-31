using Microsoft.Extensions.Logging.Abstractions;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;
using Xunit;

namespace NetworkMonitor.Tests;

public class PatternTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The battery gets low, and the switch sends a restart trap.</summary>
    private static PatternRuleDef Rule(bool inOrder = false, bool ongoing = false) => new()
    {
        Id = "p", Name = "Power problem", Severity = "x", WithinMinutes = 5, InOrder = inOrder, CountOngoing = ongoing,
        Steps = [new() { Device = "ups", Metric = "battery", Value = 3 }, new() { Device = "switch", Oid = "1.3.1" }],
    };

    private static (string, MetricValue) Battery(double minute, int state) => ("ups", new("battery", "", state, T0.AddMinutes(minute)));
    private static TrapSeen Restart(double minute) => new(Guid.NewGuid(), "switch", "1.3.1", T0.AddMinutes(minute));

    private static string Times(PatternRuleDef rule, (string, MetricValue)[] readings, params TrapSeen[] traps) =>
        string.Join(' ', PatternEvaluator.Replay(rule, readings, traps, T0.AddHours(3)).Select(f => $"{(f.From - T0).TotalMinutes:0}-{(f.To - T0)?.TotalMinutes:0}"));

    [Fact]
    public void AllStepsHaveToHappenCloseTogether()
    {
        Assert.Equal("12-15", Times(Rule(), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(12)));
        Assert.Equal("10-13", Times(Rule(), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(8)));
        Assert.Equal("", Times(Rule(), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(20)));
        Assert.Equal("", Times(Rule(), [Battery(0, 2)], Restart(12)));
        Assert.Equal("62-65 12-15", Times(Rule(), [Battery(0, 2), Battery(10, 3), Battery(11, 2), Battery(60, 3), Battery(61, 2)], Restart(12), Restart(62)));
    }

    [Fact]
    public void TheOrderMattersOnlyIfAskedFor()
    {
        Assert.Equal("12-15", Times(Rule(inOrder: true), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(12)));
        Assert.Equal("", Times(Rule(inOrder: true), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(8)));

        // Wrong order first, then right.
        Assert.Equal("12-15", Times(Rule(inOrder: true), [Battery(0, 2), Battery(10, 3), Battery(11, 2)], Restart(8), Restart(12)));
    }

    [Fact]
    public void SomethingStillTrueCountsIfAskedFor()
    {
        (string, MetricValue)[] low = [Battery(0, 2), Battery(10, 3), Battery(90, 2)];
        Assert.Equal("", Times(Rule(), low, Restart(60)));
        Assert.Equal("60-65", Times(Rule(ongoing: true), low, Restart(60)));
        Assert.Equal("60-65", Times(Rule(inOrder: true, ongoing: true), low, Restart(60)));
    }

    [Fact]
    public void ADeviceThatStopsAnsweringDoesNotLeaveAnOldReadingBehind()
    {
        var evaluator = new PatternEvaluator(Rule(ongoing: true));
        evaluator.Reading("ups", new("battery", "", 2, T0));
        evaluator.Reading("ups", new("battery", "", 3, T0.AddMinutes(1)));
        evaluator.Lost("ups");
        evaluator.Trap("switch", "1.3.1", T0.AddMinutes(30));
        Assert.False(evaluator.IsMet(T0.AddMinutes(30)));
    }

    [Fact]
    public void TheMessageNamesDevicesAndSteps()
    {
        var config = new NmsConfig
        {
            Devices = [new() { Id = "ups", Name = "Station 2 UPS" }, new() { Id = "switch", Name = "Station 2 switch" }],
            DeviceTypes = [new() { Metrics = [new() { Id = "battery", Name = "Battery", Kind = MetricKind.State, States = new() { [3] = new() { Name = "Low" } } }] }],
        };
        var rule = Rule(inOrder: true);
        rule.Steps[1].Label = "Restarted";
        Assert.Equal("Power problem (Station 2 UPS: Battery Low, then Station 2 switch: Restarted)", PatternEvaluator.Message(rule, config));
    }

    [Fact]
    public async Task ACombinedAlertCanBeTestedOnStoredEvents()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await postgres.CreateDatabase();
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        await new HistoryStore(db).WriteAsync([.. new[] { 2, 3, 2 }.Select((state, i) => new Reading(new("ups", "battery", ""), start.AddMinutes(i * 10), state))], ct);
        var log = new EventLog(db, NullLogger<EventLog>.Instance);
        log.AddTrap(new(), "switch", "1.3.1", new Dictionary<string, string>(), start.AddMinutes(12));
        await log.FlushAsync(ct);

        var current = new ActiveConfig(new() { System = new(), Devices = [new() { Id = "ups" }, new() { Id = "switch" }] }, new(), "", "");
        var result = await new AlertTester(db).RunAsync(Rule(), 14, current, ct);
        Assert.Equal((1, 2), (result.Count, result.Devices));
        Assert.Equal(12, (result.Firings[0].From - start).TotalMinutes, 0.1);
    }
}
