using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Desktop;
using NetworkMonitor.Desktop.Controls;
using NetworkMonitor.Desktop.Views;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Drives the real screens with a mouse and keyboard, but without a display or server.</summary>
public class DesktopTests
{
    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    private sealed class FakeClient(UiConfig config) : INmsClient
    {
        public AlarmRuleDef? Saved { get; private set; }
        public Task<UiConfig> GetConfigAsync() => Task.FromResult(config);
        public Task<List<HistorySeriesView>> GetHistoryAsync(string metric, IEnumerable<string> devices, double minutes) => Task.FromResult<List<HistorySeriesView>>([]);
        public Task AcknowledgeAsync(Guid alarm) => Task.CompletedTask;
        public Task<DeviceSettings> GetSettingsAsync(string device) => Task.FromResult(new DeviceSettings(new() { Name = device, Type = "vehicle", Enabled = true }, true));
        public Task SaveSettingsAsync(string device, DeviceOverride values) => Task.CompletedTask;
        public Task AddDeviceAsync(DeviceDef device) => Task.CompletedTask;
        public Task RemoveDeviceAsync(string device) => Task.CompletedTask;
        public Task ApproveDeviceAsync(string device) => Task.CompletedTask;
        public Task SaveRuleAsync(AlarmRuleDef rule) { Saved = rule; return Task.CompletedTask; }
        public string? DeletedRule { get; private set; }
        public Action<AlertStart>? Open { get; set; }
        public Task DeleteRuleAsync(string rule) { DeletedRule = rule; return Task.CompletedTask; }
        public Task<AlertTestResult> TestRuleAsync(AlarmRuleDef rule, double days) => Task.FromResult(new AlertTestResult(1, DateTimeOffset.UtcNow, 1, false, []));
        public TrapRuleDef? SavedTrap { get; private set; }
        public Task SaveTrapRuleAsync(TrapRuleDef rule) { SavedTrap = rule; return Task.CompletedTask; }
        public Task DeleteTrapRuleAsync(string rule) => Task.CompletedTask;
        public PatternRuleDef? SavedPattern { get; private set; }
        public Task<AlertTestResult> TestPatternAsync(PatternRuleDef rule, double days) => Task.FromResult(new AlertTestResult(1, DateTimeOffset.UtcNow, 2, false, []));
        public Task SavePatternAsync(PatternRuleDef rule) { SavedPattern = rule; return Task.CompletedTask; }
        public Task DeletePatternAsync(string rule) => Task.CompletedTask;
        public Task<EventPage> GetEventsAsync(EventQuery query) => Task.FromResult(new EventPage(
        [
            new() { Time = DateTimeOffset.UtcNow, Device = "v1", Kind = EventKind.State, Source = "doors", Value = 1, Text = "Doors: Closed \u2192 Open" },
            new() { Time = DateTimeOffset.UtcNow, Device = "v1", Kind = EventKind.Trap, Source = "1.3.6.1.4.1.9.1", Text = "Fan failed", Count = 7, LastTime = DateTimeOffset.UtcNow },
            new() { Time = DateTimeOffset.UtcNow, Device = "v1", Kind = EventKind.Log, Source = "su", Value = 2, Text = "su: failed for root", Detail = [] },
        ], false));
        public Task StartDiscoveryAsync(string device) => Task.CompletedTask;
        public Task<DiscoveryStatus> GetDiscoveryAsync() => Task.FromResult(new DiscoveryStatus());
        public Task AddDiscoveredAsync(List<string> keys) => Task.CompletedTask;
        public List<UserInfo> Users { get; } = [new("tester", Role.Admin, false)];
        public Task<List<UserInfo>> GetUsersAsync() => Task.FromResult(Users.ToList());
        public Task SaveUserAsync(string name, UserRequest user) { Users.RemoveAll(u => u.Name == name); Users.Add(new(name, user.Role, user.Disabled)); return Task.CompletedTask; }
        public Task DeleteUserAsync(string name) { Users.RemoveAll(u => u.Name == name); return Task.CompletedTask; }
        public Task ChangePasswordAsync(PasswordChange change) => Task.CompletedTask;
    }

    private static async Task Run(Action<Window, Shell, FakeClient> test, Role role = Role.Engineer)
    {
        var config = new UiConfig
        {
            Version = "1", SystemName = "Test",
            Severities = [new() { Id = "minor", Name = "Minor", Rank = 1 }],
            DeviceTypes =
            [
                new()
                {
                    Id = "vehicle", Name = "Vehicle",
                    Metrics = [new() { Id = "speed", Name = "Speed", Unit = "km/h" }, new() { Id = "doors", Name = "Doors", Kind = MetricKind.State, States = new() { [1] = new() { Name = "Open" } } }],
                },
            ],
            Links =
            [
                new() { From = "v1", FromPort = "ge1", To = "v2", ToPort = "ge7" },
                new() { From = "v1", FromPort = "ge2", To = "v2", ToPort = "ge8" },   // a second path
            ],
            Views =
            [
                new() { Id = "overview", Widgets = [new() { Type = WidgetType.DeviceOverview, ColumnSpan = 4, TileMetrics = ["speed"] }] },
                new() { Id = "events", Type = ViewType.Events },
                new() { Id = "network", Columns = 1, Widgets = [new() { Type = WidgetType.Topology, RowSpan = 3 }] },
            ],
        };
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));

        // Waiting on another thread matters: resuming in the UI thread would make the session wait for itself when it closes.
        await Task.Run(() => session.Dispatch(() =>
        {
            var client = new FakeClient(config);
            var state = new AppState(client, role);
            state.SetConfig(config);
            var shell = new Shell(state, "tester", "", () => Task.CompletedTask);
            client.Open = state.OpenAlert;
            var window = new Window { Width = 1200, Height = 1000, Content = shell };
            window.Show();
            DeviceStatus Vehicle(string id) => new()
            {
                Id = id, Name = "Vehicle " + id, Type = "vehicle", Connected = true, Enabled = true,
                Values = [new("speed", "", 30, DateTimeOffset.UtcNow), new("doors", "", 0, DateTimeOffset.UtcNow)],
            };
            state.Apply(new() { Node = "n", ConfigVersion = "1", Full = true, DatabaseOnline = true, Time = DateTimeOffset.UtcNow, Devices = [Vehicle("v1"), Vehicle("v2")], Alarms = [] });
            Draw(window);
            test(window, shell, client);
            window.Close();
        }, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
    }

    private static void Draw(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame();
    }

    private static void Click(Window window, Visual target, Point at)
    {
        var p = target.TranslatePoint(at, window)!.Value;
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Draw(window);
    }

    private static void Press(Window window, string text)
    {
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text);
        button.BringIntoView();
        Draw(window);
        Click(window, button, new(button.Bounds.Width / 2, button.Bounds.Height / 2));
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("network")]
    public Task ClickingADeviceIconOpensItsSettings(string view) => Run((window, shell, _) =>
    {
        shell.OpenView(view);
        Draw(window);
        var drawing = window.GetVisualDescendants().OfType<DeviceDrawing>().Single();
        Click(window, drawing, drawing.CenterOf("v2")!.Value);
        Assert.Equal("v2", Assert.IsType<DevicePage>(shell.Screen).DeviceId);
    });

    private static T Last<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Last(c => AutomationProperties.GetName(c) == name && c.IsEffectivelyVisible);

    private static void Choose(Window window, string list, string text)
    {
        var box = Last<ComboBox>(window, list);
        box.SelectedItem = box.Items.First(i => i!.ToString()!.Contains(text));
        Draw(window);
    }

    private static void CreateFromEvent(Window window, Shell shell, int line)
    {
        shell.OpenView("events");
        Draw(window);
        var button = window.GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == "Create alert").ElementAt(line);
        Click(window, button, new(button.Bounds.Width / 2, button.Bounds.Height / 2));
        Assert.IsType<AlertPage>(shell.Screen);
    }

    [Fact]
    public Task AnAlertCanBeCreatedFromAStateChangeOrATrap() => Run((window, shell, client) =>
    {
        CreateFromEvent(window, shell, 0);
        Last<TextBox>(window, "Name").Text = "Doors opened too often";
        Last<TextBox>(window, "Times").Text = "5";
        Press(window, "Save alert");
        Assert.Null(client.Saved);   // the minutes are missing
        Last<TextBox>(window, "Within minutes").Text = "60";
        Press(window, "Save alert");
        var condition = Assert.Single(client.Saved!.Conditions);
        Assert.Equal(("doors", Comparison.Equal, 1.0, 5, 60.0), (condition.Metric, condition.When, condition.Value, condition.Times, condition.WithinMinutes));
        Assert.IsType<EventsPage>(shell.Screen);

        CreateFromEvent(window, shell, 1);
        Press(window, "Save alert");
        Assert.Equal(("Fan failed", "1.3.6.1.4.1.9.1", "v1"), (client.SavedTrap!.Name, client.SavedTrap.Oid, Assert.Single(client.SavedTrap.Match.Devices)));

        CreateFromEvent(window, shell, 2);
        Last<TextBox>(window, "Value").Text = "ab";
        Press(window, "Save alert");
        Assert.Null(client.SavedTrap.LogText);   // too short
        Last<TextBox>(window, "Value").Text = "failed for";
        Press(window, "Add condition");
        Choose(window, "Condition", "Speed");
        Last<TextBox>(window, "Value").Text = "5";
        window.GetVisualDescendants().OfType<Button>().Last(b => b.Content as string == "Remove").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Draw(window);
        Press(window, "Save alert");
        Assert.Equal(("failed for", "", "su: failed for root"), (client.SavedTrap.LogText, client.SavedTrap.Oid, client.SavedTrap.Name));
    });

    [Fact]
    public Task ConditionsOnOneDeviceHaveToBeTrueTogetherAndOnSeveralWithinSomeMinutes() => Run((window, shell, client) =>
    {
        CreateFromEvent(window, shell, 0);
        Last<TextBox>(window, "Name").Text = "Moving with open doors";
        Press(window, "Add condition");
        Choose(window, "Condition", "Speed");
        Press(window, "Save alert");
        Assert.Null(client.Saved);   // the speed is missing
        Last<TextBox>(window, "Value").Text = "5";
        Press(window, "Save alert");
        Assert.Equal((Combine.All, "v1"), (client.Saved!.Combine, Assert.Single(client.Saved.Match.Devices)));
        Assert.Equal([("doors", Comparison.Equal, 1.0), ("speed", Comparison.Above, 5.0)], client.Saved.Conditions.Select(c => (c.Metric, c.When, c.Value)));

        CreateFromEvent(window, shell, 0);
        Last<TextBox>(window, "Name").Text = "Doors, fan and speed";
        Press(window, "Add condition");
        Choose(window, "Condition", "Fan failed");
        Press(window, "Add condition");
        Last<AutoCompleteBox>(window, "Device").SelectedItem = "Vehicle v2";
        Draw(window);
        Assert.Equal(["v1", "v2"], shell.Watch.Devices);
        Choose(window, "Condition", "Speed");
        Last<TextBox>(window, "Value").Text = "50";
        Last<TextBox>(window, "Within this many minutes").Text = "3";
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Only Vehicle v1 and Vehicle v2");
        Press(window, "Save alert");
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.Contains("\"Doors, fan and speed\" is saved") == true);
        Assert.Equal(3, client.SavedPattern!.WithinMinutes);
        Assert.Equal([("v1", "doors", null, 1.0), ("v1", null, "1.3.6.1.4.1.9.1", 0.0), ("v2", "speed", null, 50.0)], client.SavedPattern.Steps.Select(x => (x.Device, x.Metric, x.Oid, x.Value)));
    });

    [Fact]
    public Task AnAlertThatNeedsAnotherKindOfRuleReplacesTheOldOne() => Run((window, shell, client) =>
    {
        var rule = new AlarmRuleDef { Id = "user-1", Name = "Too fast", Severity = "minor", Match = new() { Devices = ["v1"] }, Conditions = [new() { Metric = "speed", Value = 80 }] };
        client.Open!(new("v1") { Rule = rule });
        Draw(window);
        Press(window, "Add condition");
        Choose(window, "Condition", "Fan failed");
        Press(window, "Save alert");
        Assert.Equal(("Too fast", 2), (client.SavedPattern!.Name, client.SavedPattern.Steps.Count));
        Assert.Equal("user-1", client.DeletedRule);

        client.Open(new("v1") { Pattern = client.SavedPattern });
        Draw(window);
        window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Only in this order").IsChecked = true;
        var id = client.SavedPattern.Id;
        Press(window, "Save alert");
        Assert.Equal((id, true), (client.SavedPattern.Id, client.SavedPattern.InOrder));
        Assert.Equal([("speed", Comparison.Above, 80.0), (null, Comparison.Equal, 0.0)], client.SavedPattern.Steps.Select(x => (x.Metric, x.When, x.Value)));
    });

    [Fact]
    public void ExportedTextCannotRunAsAFormula()
    {
        var csv = EventsPage.ToCsv([new() { Text = "=cmd|' /C calc'!A0", Device = "d" }, new() { Text = "say \"hi\", now" }], d => d);
        Assert.Contains("\"'=cmd", csv);
        Assert.Contains("\"say \"\"hi\"\", now\"", csv);
    }

    [Fact]
    public void ADownSwitchTurnsAllItsLinksRedButADownPortOnlyItsOwn()
    {
        var ports = new MetricDef
        {
            Id = "ports", Kind = MetricKind.State, Table = true,
            States = new() { [1] = new() { Name = "Up", Health = Health.Ok }, [2] = new() { Name = "Down", Health = Health.Critical } },
        };
        var config = new UiConfig { Version = "1", SystemName = "", DeviceTypes = [new() { Id = "switch", Metrics = [ports] }] };
        LinkDef toRadio = new() { From = "sw", FromPort = "ge1", To = "radio" }, toCamera = new() { From = "sw", FromPort = "ge2", To = "camera" },
            elsewhere = new() { From = "radio", To = "camera" };

        Health[] Links(bool switchUp, double port1)
        {
            var state = new AppState(new FakeClient(config), Role.Viewer);
            state.SetConfig(config);
            state.Apply(new()
            {
                Node = "n", ConfigVersion = "1", Full = true,
                Devices =
                [
                    new() { Id = "sw", Name = "sw", Type = "switch", Enabled = true, Connected = switchUp,
                        Values = [new("ports", "ge1", port1, default), new("ports", "ge2", 1, default)] },
                    new() { Id = "radio", Name = "radio", Enabled = true, Connected = true },
                    new() { Id = "camera", Name = "camera", Type = ConfigValidator.UnmanagedType, Enabled = true },
                ],
            });
            return [state.LinkHealth(toRadio), state.LinkHealth(toCamera), state.LinkHealth(elsewhere)];
        }

        Assert.Equal([Health.Ok, Health.Ok, Health.Unknown], Links(switchUp: true, port1: 1));
        Assert.Equal([Health.Critical, Health.Ok, Health.Unknown], Links(switchUp: true, port1: 2));
        Assert.Equal([Health.Critical, Health.Critical, Health.Unknown], Links(switchUp: false, port1: 1));
    }

    [Fact]
    public Task EveryLinkShowsThePortsAtBothEnds() => Run((window, shell, _) =>
    {
        shell.OpenView("network");
        Draw(window);
        var diagram = window.GetVisualDescendants().OfType<TopologyDiagram>().Single();
        Assert.Equal(["ge1", "ge2", "ge7", "ge8"], diagram.PortLabels.Select(p => p.Port).Order());
        double Distance(string port, string device) => Point.Distance(diagram.PortLabels.Single(p => p.Port == port).At, diagram.CenterOf(device)!.Value);
        Assert.All(["ge1", "ge2"], port => Assert.True(Distance(port, "v1") < Distance(port, "v2")));
        Assert.All(["ge7", "ge8"], port => Assert.True(Distance(port, "v2") < Distance(port, "v1")));
    });

    [Fact]
    public Task AnAdministratorAddsBlocksAndDeletesAnAccount() => Run((window, _, client) =>
    {
        Press(window, "Accounts");
        Press(window, "Add account");
        Last<TextBox>(window, "Name").Text = "TESTER";
        Last<TextBox>(window, "Password").Text = "a-long-password";
        Press(window, "Save account");
        Assert.Single(client.Users);   // the name is taken

        Last<TextBox>(window, "Name").Text = "maria";
        Last<ComboBox>(window, "Role").SelectedIndex = 1;
        Press(window, "Save account");
        Assert.Contains(new("maria", Role.Operator, false), client.Users);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("a-long-password") == true);

        void Edit() => window.GetVisualDescendants().OfType<Button>().Last(b => b.Content as string == "Edit").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Edit();
        Draw(window);
        window.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
        Press(window, "Save account");
        Assert.Contains(new("maria", Role.Operator, true), client.Users);

        Edit();
        Draw(window);
        Press(window, "Delete");
        Assert.Equal(2, client.Users.Count);   // only after a second click
        Press(window, "Click again to delete");
        Assert.Single(client.Users);
    }, Role.Admin);

    [Fact]
    public Task OnlyAdministratorsSeeTheAccounts() => Run((window, _, _) =>
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Accounts"));

    private static (AppState State, TopologyDiagram Diagram, Window Window) Diagram(IEnumerable<string> devices, params (string From, string To)[] links)
    {
        var config = new UiConfig { Version = "1", SystemName = "", Links = [.. links.Select(l => new LinkDef { From = l.From, FromPort = "a", To = l.To, ToPort = "b" })] };
        var state = new AppState(new FakeClient(config), Role.Engineer);
        state.SetConfig(config);
        state.Apply(new() { Node = "n", ConfigVersion = "1", Full = true, Devices = [.. devices.Select(d => new DeviceStatus { Id = d, Name = d, Enabled = true, Connected = true })], Alarms = [] });
        var diagram = new TopologyDiagram(state, new WidgetDef());
        var window = new Window { Width = 1000, Height = 700, Content = diagram };
        window.Show();
        Draw(window);
        return (state, diagram, window);
    }

    [Fact]
    public Task ASecondPathDoesNotPassBehindDevicesItIsNotConnectedTo() => Run((_, _, _) =>
    {
        // A ring of switches whose closing links have other devices between their ends.
        var (state, diagram, window) = Diagram(["root", "a", "b", "c", "d", "a1", "b1"],
            ("root", "a"), ("root", "b"), ("root", "c"), ("root", "d"), ("a", "a1"), ("b", "b1"), ("a", "d"), ("a1", "c"), ("b1", "d"));
        foreach (var link in state.Config.Links.TakeLast(3))
            foreach (var other in state.Devices.Keys.Where(d => d != link.From && d != link.To))
                for (var t = 0.0; t <= 1; t += 0.02)
                    Assert.True(Point.Distance(diagram.PointOn(link, t), diagram.CenterOf(other)!.Value) > 25, $"{link.From}-{link.To} passes {other}");
        window.Close();
    });

    [Fact]
    public Task ANewInstallationShowsItsFirstDeviceToClick() => Run((_, _, _) =>
    {
        var (state, diagram, window) = Diagram(["main"]);
        string? opened = null;
        state.OpenDevice = id => opened = id;
        Click(window, diagram, diagram.CenterOf("main")!.Value);
        Assert.Equal("main", opened);
        window.Close();
    });

    [Fact]
    public Task AnAlertWithTwoConditionsCanBeCreated() => Run((window, shell, client) =>
    {
        shell.OpenDevice("v1");
        Draw(window);
        Press(window, "New alert");
        Press(window, "Save alert");
        Assert.Null(client.Saved);   // it has no name or conditions yet

        Last<TextBox>(window, "Name").Text = "Stopped with doors open";
        Choose(window, "Condition", "Speed");
        Last<ComboBox>(window, "Comparison").SelectedIndex = 1;
        Last<TextBox>(window, "Value").Text = "1";
        Press(window, "Add condition");
        Choose(window, "Condition", "Doors");
        Choose(window, "State", "Open");
        Last<TextBox>(window, "For at least this many seconds").Text = "30";
        Press(window, "Save alert");

        var rule = Assert.IsType<AlarmRuleDef>(client.Saved);
        Assert.Equal([("speed", Comparison.Below, 1.0), ("doors", Comparison.Equal, 1.0)], rule.Conditions.Select(c => (c.Metric, c.When, c.Value)));
        Assert.Equal((30.0, "minor", "v1"), (rule.ForSeconds, rule.Severity, Assert.Single(rule.Match.Devices)));
        Assert.IsType<DevicePage>(shell.Screen);
    });
}
