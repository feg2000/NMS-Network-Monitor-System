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
        public Task AllowNetworkAsync(string network) { config = config with { AllowedNetworks = [.. config.AllowedNetworks, network], RemovableNetworks = [.. config.RemovableNetworks, network] }; return Task.CompletedTask; }
        public Task RemoveNetworkAsync(string network) { config = config with { AllowedNetworks = [.. config.AllowedNetworks.Where(n => n != network)], RemovableNetworks = [] }; return Task.CompletedTask; }
        public List<string> Discovered { get; } = [];
        public DiscoveryStatus Found { get; set; } = new();
        public Task<List<HistorySeriesView>> GetHistoryAsync(string metric, IEnumerable<string> devices, double minutes) => Task.FromResult<List<HistorySeriesView>>([]);
        public Task AcknowledgeAsync(Guid alarm) => Task.CompletedTask;
        public List<Guid> Acknowledged { get; } = [];
        public Task AcknowledgeAsync(List<Guid> alarms) { Acknowledged.AddRange(alarms); return Task.CompletedTask; }
        public Task<DeviceSettings> GetSettingsAsync(string device) => Task.FromResult(new DeviceSettings(new() { Name = device, Type = "vehicle", Enabled = true }, true));
        public Task SaveSettingsAsync(string device, DeviceOverride values) => Task.CompletedTask;
        public Task AddDeviceAsync(DeviceDef device) => Task.CompletedTask;
        public Task RemoveDeviceAsync(string device) => Task.CompletedTask;
        public Task ApproveDeviceAsync(string device) => Task.CompletedTask;
        public Task SaveRuleAsync(AlarmRuleDef rule) { Saved = rule; return Task.CompletedTask; }
        public string? DeletedRule { get; private set; }
        public Action<AlertStart>? Open { get; set; }
        public Func<Task>? Reload { get; set; }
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
        public Task StartDiscoveryAsync(string device) { Discovered.Add(device); return Task.CompletedTask; }
        public Task<DiscoveryStatus> GetDiscoveryAsync() => Task.FromResult(Found);
        public Task AddDiscoveredAsync(List<string> keys) => Task.CompletedTask;
        public List<UserInfo> Users { get; } = [new("tester", Role.Admin, false)];
        public Task<List<UserInfo>> GetUsersAsync() => Task.FromResult(Users.ToList());
        public Task SaveUserAsync(string name, UserRequest user) { Users.RemoveAll(u => u.Name == name); Users.Add(new(name, user.Role, user.Disabled)); return Task.CompletedTask; }
        public Task DeleteUserAsync(string name) { Users.RemoveAll(u => u.Name == name); return Task.CompletedTask; }
        public Task ChangePasswordAsync(PasswordChange change) => Task.CompletedTask;
        public List<SavedDashboard> Dashboards { get; } = [];
        public Task<List<SavedDashboard>> GetDashboardsAsync() => Task.FromResult(Dashboards.ToList());
        public Task SaveDashboardAsync(SavedDashboard d)
        {
            var old = Dashboards.FirstOrDefault(x => x.Id == d.Id);
            if ((old?.Version ?? 0) != d.Version) throw new ApiException("Someone else changed it.");
            Dashboards.RemoveAll(x => x.Id == d.Id);
            Dashboards.Add(d with { Version = d.Version + 1 });
            return Task.CompletedTask;
        }
        public List<string> RemovedServers { get; } = [];
        public Task RemoveServerAsync(string server) { RemovedServers.Add(server); return Task.CompletedTask; }
        public Action<List<NodeStatus>, List<Alarm>>? Servers { get; set; }
        public Task DeleteDashboardAsync(Guid dashboard) { Dashboards.RemoveAll(d => d.Id == dashboard); return Task.CompletedTask; }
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
                    Metrics = [new() { Id = "speed", Name = "Speed", Unit = "km/h" }, new() { Id = "doors", Name = "Doors", Kind = MetricKind.State, States = new() { [1] = new() { Name = "Open" } } }, new() { Id = "traffic", Name = "Traffic", Table = true }],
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
                new() { Id = "events", Name = "events", Type = ViewType.Events },
                new() { Id = "network", Name = "network", Columns = 1, Widgets = [new() { Type = WidgetType.Topology, RowSpan = 3 }] },
            ],
        };
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));

        // Waiting on another thread matters: resuming in the UI thread would make the session wait for itself when it closes.
        await Task.Run(() => session.Dispatch(() =>
        {
            var client = new FakeClient(config);
            var state = new AppState(client, role) { User = "tester" };
            state.SetConfig(config);
            var shell = new Shell(state, "tester", "", () => Task.CompletedTask);
            client.Open = state.OpenAlert;
            client.Reload = () => state.LoadDashboardsAsync();
            client.Servers = (nodes, alarms) => state.Apply(new() { Node = "nms-a", ConfigVersion = "1", DatabaseOnline = true, Time = DateTimeOffset.UtcNow, Nodes = nodes, Alarms = alarms });
            var window = new Window { Width = 1200, Height = 1000, Content = shell };
            window.Show();
            DeviceStatus Vehicle(string id) => new()
            {
                Id = id, Name = "Vehicle " + id, Type = "vehicle", Connected = true, Enabled = true,
                Values = [new("speed", "", 30, DateTimeOffset.UtcNow), new("doors", "", 0, DateTimeOffset.UtcNow), new("traffic", "ge1", 5, DateTimeOffset.UtcNow), new("traffic", "ge2", 6, DateTimeOffset.UtcNow)],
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
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text || AutomationProperties.GetName(b) == text);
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

    private static void WithDevicePage(Role role, Action<Window, FakeClient> test)
    {
        var client = new FakeClient(new() { Version = "1", SystemName = "", AllowedNetworks = ["10.0.0.0/8"] });
        var state = new AppState(client, role);
        state.SetConfig(client.GetConfigAsync().Result);
        state.Apply(new() { Node = "n", ConfigVersion = "1", Full = true, Devices = [new() { Id = "sw", Name = "sw", Address = "192.168.7.10", Enabled = true }], Alarms = [] });
        var window = new Window { Width = 1200, Height = 1400, Content = new DevicePage(state, "sw", () => { }) };
        window.Show();
        Draw(window);
        test(window, client);
        window.Close();
    }

    private static bool Shows(Window window, string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text) == true);

    private static void WaitFor(Window window, Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            Thread.Sleep(50);
            Draw(window);
        }
        Assert.True(condition());
    }

    [Fact]
    public Task AnAdministratorIsAskedToAllowTheNetworkOfADeviceAndOfThoseBehindIt() => Run((_, _, _) => WithDevicePage(Role.Admin, (window, client) =>
    {
        Press(window, "Discover");
        Assert.Empty(client.Discovered);
        Last<TextBox>(window, "Network to allow").Text = "192.168.8.0/24";
        Press(window, "Allow and discover");
        Assert.Empty(client.Discovered);   // the device is not in this network

        client.Found = new() { Message = "Found 2 devices", Devices = [new("a", "near", "192.168.7.11", null, "device", true, null, null), new("b", "far", "172.20.1.5", null, "device", false, null, null)] };
        Last<TextBox>(window, "Network to allow").Text = NetworkMonitor.Core.Discovery.NetworkRanges.Suggest("192.168.7.10");
        Press(window, "Allow and discover");
        WaitFor(window, () => window.GetVisualDescendants().OfType<CheckBox>().Any(c => c.Content as string == "172.20.1.0/24 (1 device)"));
        Press(window, "Allow selected networks and discover again");
        WaitFor(window, () => client.Discovered.Count == 2);
        Assert.Equal(["10.0.0.0/8", "192.168.7.0/24", "172.20.1.0/24"], client.GetConfigAsync().Result.AllowedNetworks);
    }));

    [Fact]
    public Task AnEngineerIsToldToAskAnAdministrator() => Run((_, _, _) => WithDevicePage(Role.Engineer, (window, client) =>
    {
        Press(window, "Discover");
        Assert.True(Shows(window, "An administrator can allow it here."));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Allow and discover");
        Assert.Empty(client.Discovered);
    }));

    [Fact]
    public Task OnlyAdministratorsSeeTheAccounts() => Run((window, _, _) =>
        
    {
        var names = window.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToList();
        Assert.Contains("events", names);
        Assert.DoesNotContain("Accounts", names);
    });

    [Fact]
    public Task TheMenuCanBeReducedToIcons() => Run((window, shell, _) =>
    {
        double Left() => shell.Screen!.TranslatePoint(default, window)!.Value.X;
        bool Shown(string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
        var before = Left();
        Assert.True(Shown("events"));
        Press(window, "Hide the menu");
        Assert.True(Left() < before - 100);
        Assert.False(Shown("events"));
        Press(window, "events");
        Assert.IsType<EventsPage>(shell.Screen);
        Press(window, "Show the menu");
        Assert.Equal(before, Left());
        Assert.True(Shown("events"));
    });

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
        Assert.All(state.Devices.Keys, d =>
        {
            var at = diagram.CenterOf(d)!.Value;
            Assert.DoesNotContain(diagram.PortLabels.TakeLast(6), p => Math.Abs(p.At.X - at.X) < 30 && p.At.Y - at.Y is > 20 and < 45);
        });
        window.Close();
    });

    [Fact]
    public Task RecoveredAlarmsAreKeptApartAndCanBeAcknowledgedTogether() => Run((_, _, _) =>
    {
        var client = new FakeClient(new() { Version = "1", SystemName = "", Severities = [new() { Id = "critical", Name = "Critical", Rank = 4, Color = "#D32F2F" }] });
        var state = new AppState(client, Role.Operator);
        state.SetConfig(client.GetConfigAsync().Result);
        var now = DateTimeOffset.UtcNow;
        Alarm New(string text, int minutes, int? length = null, int times = 1) => new()
        {
            Key = text, Rule = "r", Device = "d", Severity = "critical", Message = text, RaisedAt = now.AddMinutes(-minutes), ClearedAt = length is { } s ? now.AddMinutes(-minutes).AddSeconds(s) : null,
            Times = times, FirstAt = times > 1 ? now.AddMinutes(-minutes * times) : null,
        };
        Alarm active = New("still broken", 50), once = New("short problem", 20, 45), often = New("keeps coming back", 10, 130, 6);
        state.Apply(new() { Node = "n", ConfigVersion = "1", Full = true, Devices = [], Alarms = [once, active, often] });
        var window = new Window { Width = 1200, Height = 800, Content = new AlarmList(state, new(), compact: false) };
        window.Show();
        Draw(window);

        double Y(string text) => window.GetVisualDescendants().OfType<TextBlock>().First(t => (t.Inlines is { Count: > 0 } runs ? string.Concat(runs.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text)?.Contains(text) == true).TranslatePoint(default, window)!.Value.Y;
        Assert.True(Y("Active alarms") < Y("still broken") && Y("still broken") < Y("These ended by themselves") && Y("These ended by themselves") < Y("short problem"));
        Assert.Equal(Y("after 45 s"), Y("short problem") + 20, 15.0);
        Assert.Equal(Y("Happened 6 times since"), Y("keeps coming back") + 20, 15.0);
        Press(window, "Acknowledge all 2");
        Assert.Equal(new[] { once.Id, often.Id }.Order(), client.Acknowledged.Order());
        window.Close();
    });

    [Fact]
    public Task ThePartsOfAPageCanBeResizedAndStayThatWay() => Run((_, _, _) =>
    {
        var file = Path.Combine(Path.GetTempPath(), $"nms-panes-{Guid.NewGuid():N}", "panes.json");
        var config = new UiConfig { Version = "1", SystemName = "" };
        var view = new ViewDef { Id = "overview", Columns = 4, Widgets = [new() { Type = WidgetType.Topology, ColumnSpan = 4, RowSpan = 4 }, new() { Type = WidgetType.AlarmList, ColumnSpan = 4 }] };
        Window Open()
        {
            var state = new AppState(new FakeClient(config), Role.Operator) { Panes = new(file) };   // as after a restart
            state.SetConfig(config);
            state.Apply(new() { Node = "n", ConfigVersion = "1", Full = true, Devices = [], Alarms = [] });
            var opened = new Window { Width = 1000, Height = 1000, Content = new Dashboard(state, view) };
            opened.Show();
            Draw(opened);
            return opened;
        }
        double Height<T>(Window w) where T : Control => w.GetVisualDescendants().OfType<T>().Single().Bounds.Height;
        Control Handle(Window w) => w.GetVisualDescendants().OfType<Control>().Single(c => AutomationProperties.GetName(c) == "Resize");
        void Drag(Window w, double by)
        {
            var from = Handle(w).TranslatePoint(new(300, 5), w)!.Value;
            w.MouseMove(from);
            w.MouseDown(from, MouseButton.Left);
            w.MouseMove(from + new Point(0, by / 2));
            w.MouseMove(from + new Point(0, by));
            w.MouseUp(from + new Point(0, by), MouseButton.Left);
            Draw(w);
        }

        var window = Open();
        var (diagram, alarms) = (Height<TopologyDiagram>(window), Height<AlarmList>(window));
        Assert.True(window.GetVisualDescendants().OfType<ScrollViewer>().First().Extent.Height <= 1000);   // the alarms fill the rest, without scrolling
        Drag(window, -250);
        Assert.Equal((diagram - 250, alarms + 250), (Height<TopologyDiagram>(window), Height<AlarmList>(window)));
        Drag(window, -900);
        Assert.InRange(Height<TopologyDiagram>(window), 50, PaneStack.Least);   // never gone
        Drag(window, 200);
        var wanted = Height<TopologyDiagram>(window);
        window.Close();

        window = Open();
        Assert.Equal(wanted, Height<TopologyDiagram>(window));
        var at = Handle(window).TranslatePoint(new(300, 5), window)!.Value;
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
        }
        Draw(window);
        Assert.Equal(diagram, Height<TopologyDiagram>(window));
        window.Close();
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
    });

    private static bool Shown(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text) == true);

    [Fact]
    public Task AnyoneCanMakeTheirOwnDashboardAndChangeIt() => Run((window, shell, client) =>
    {
        WidgetDef[] Panes() => [.. Assert.Single(client.Dashboards).View.Widgets];
        Press(window, "New dashboard");
        Assert.True(Shown(window, "Only you will see it."));
        Press(window, "Create");
        Assert.Empty(client.Dashboards);   // it has no name yet
        Last<TextBox>(window, "Name").Text = "Server room";
        Press(window, "Create");
        Assert.Equal(("Server room", false), (client.Dashboards[0].Name, client.Dashboards[0].Shared));

        // A chart of one port on one device. The ports to choose from come from its readings.
        Press(window, "Add the first pane");
        Press(window, "Add to the page");
        Assert.Empty(Panes());   // no reading yet
        Assert.DoesNotContain(Last<ComboBox>(window, "Reading").Items, r => r!.ToString()!.Contains("Doors"));   // a state is no line
        Choose(window, "Reading", "Traffic");
        Assert.Equal(["traffic"], shell.Watch.Metrics);
        Choose(window, "Of", "Chosen devices");
        Press(window, "Add to the page");
        Assert.Empty(Panes());   // no device yet
        Last<AutoCompleteBox>(window, "Add a device").SelectedItem = "Vehicle v2";
        Draw(window);
        window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "ge2" && c.IsEffectivelyVisible).IsChecked = true;
        Draw(window);
        Press(window, "Add to the page");
        var chart = Assert.Single(Panes());
        Assert.Equal((WidgetType.Chart, "traffic", "v2", "ge2", "Traffic, Vehicle v2", 2), (chart.Type, chart.Metric, Assert.Single(chart.Match.Devices), Assert.Single(chart.Instances), chart.Title, chart.ColumnSpan));

        Press(window, "Add pane");
        Choose(window, "Show", "Log messages");
        Choose(window, "Level", "Errors");
        Press(window, "Add to the page");
        Assert.Equal([(WidgetType.Chart, null), (WidgetType.Logs, "error")], Panes().Select(w => (w.Type, w.LogLevel)));
        Assert.True(Shown(window, "su: failed for root"));

        // Every step can be undone, and "Done" is the page as everyone sees it.
        Press(window, "Move later");
        Assert.Equal([WidgetType.Logs, WidgetType.Chart], Panes().Select(w => w.Type));
        Press(window, "Remove pane");
        Assert.Equal(WidgetType.Chart, Assert.Single(Panes()).Type);
        Press(window, "Undo");
        Press(window, "Undo");
        Assert.Equal([WidgetType.Chart, WidgetType.Logs], Panes().Select(w => w.Type));
        Press(window, "Edit pane");
        Assert.Equal("Traffic, Vehicle v2", Last<TextBox>(window, "Title").Text);
        Last<TextBox>(window, "Title").Text = "Uplink";
        Press(window, "Save pane");
        Assert.Equal(("Uplink", "ge2"), (Panes()[0].Title, Assert.Single(Panes()[0].Instances)));
        Press(window, "Done");
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "Remove pane");

        Press(window, "Edit");
        Press(window, "Name and sharing");
        Press(window, "Delete dashboard");
        Assert.Single(client.Dashboards);
        Press(window, "Yes, delete");
        Assert.Empty(client.Dashboards);
        Assert.IsType<Dashboard>(shell.Screen);
    }, Role.Viewer);

    [Fact]
    public Task AMissingServerIsShownUntilAnAdministratorRemovesIt() => Run((window, shell, client) =>
    {
        var now = DateTimeOffset.UtcNow;
        NodeStatus Server(string id, ServerState state, double hours = 0) => new(id, state == ServerState.Working, 0, true, state, 5, $"https://{id}", "0.11.0.0", now.AddHours(-hours));
        client.Servers!([Server("nms-a", ServerState.Working), Server("nms-b", ServerState.Working), Server("nms-old", ServerState.Stopped, 24 * 30)], []);
        Draw(window);
        Assert.True(Shown(window, "2 of 2 servers"));   // one that was given up long ago is not missed

        List<NodeStatus> nodes = [Server("nms-a", ServerState.Working), Server("nms-b", ServerState.Failed, 1)];
        client.Servers([.. nodes], [new() { Key = "k", Rule = "server-failed", Device = "server:nms-b", Severity = "minor", Message = "Server nms-b is not responding", RaisedAt = now }]);
        Draw(window);
        Assert.True(Shown(window, "1 of 2 servers"));
        shell.OpenDevice("server:nms-b");   // as from its alarm
        Draw(window);
        Assert.IsType<ServersPage>(shell.Screen);
        Assert.True(Shown(window, "Not responding since") && Shown(window, "If it fails too, nothing is monitored any more."));
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Remove");   // not for the one that works

        Press(window, "Remove");
        nodes[1] = nodes[1] with { LastSeen = now.AddHours(-2) };
        client.Servers([.. nodes], []);   // new data must not take the question away
        Draw(window);
        Assert.Empty(client.RemovedServers);
        Press(window, "Yes, remove");
        Assert.Equal("nms-b", Assert.Single(client.RemovedServers));
    }, Role.Admin);

    [Fact]
    public Task TheMenuCanBeArrangedByDragging() => Run((window, shell, client) =>
    {
        Button Item(string name) => window.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == name);
        string Order() => string.Join(" ", window.GetVisualDescendants().OfType<Button>().Select(b => AutomationProperties.GetName(b)).Where(n => n is "events" or "network" or "Mine" or "Team" or "Later" or "New dashboard"));
        void Drag(string name, string to, double beyond)
        {
            var (from, target) = (Item(name).TranslatePoint(new(20, 15), window)!.Value, Item(to).TranslatePoint(new(20, 15), window)!.Value + new Point(0, beyond));
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            for (var i = 1; i <= 5; i++) window.MouseMove(from + (target - from) * (i / 5.0));
            window.MouseUp(target, MouseButton.Left);
            Draw(window);
        }
        void Add(string name) => client.Dashboards.Add(new(Guid.NewGuid(), name, "tester", false, 1, new()));
        Add("Mine");
        Add("Team");
        _ = client.Reload!();
        Draw(window);
        Assert.Equal("events network Mine Team New dashboard", Order());

        var screen = shell.Screen;
        Drag("Team", "events", -12);
        Assert.Equal("Team events network Mine New dashboard", Order());
        Assert.Same(screen, shell.Screen);   // dragging opens nothing
        Drag("events", "Mine", 12);
        Assert.Equal("Team network Mine events New dashboard", Order());
        Drag("network", "network", 4);
        Assert.NotSame(screen, shell.Screen);   // an unsteady click is still a click
        Assert.Equal("Team network Mine events New dashboard", Order());

        Add("Later");
        _ = client.Reload!();
        Draw(window);
        Assert.Equal("Team network Mine events Later New dashboard", Order());
        foreach (var (choice, expected) in new[] { ("Move up", "Team network Mine Later events New dashboard"), ("Standard order", "events network Mine Team Later New dashboard") })
        {
            ((MenuItem[])Item("Later").ContextMenu!.ItemsSource!).Single(i => i.Header as string == choice).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Draw(window);
            Assert.Equal(expected, Order());
        }
    });

    [Fact]
    public Task AChangeOfAColleagueIsShownAndNeverOverwritten() => Run((window, shell, client) =>
    {
        // Settings that the form does not offer have to survive a change, here the devices by tag.
        var shared = new SavedDashboard(Guid.NewGuid(), "Team", "erik", true, 1, new() { Widgets = [new() { Title = "Tagged", Type = WidgetType.AlarmList, Match = new() { Tags = ["x"] }, ColumnSpan = 2, RowSpan = 7 }] });
        client.Dashboards.Add(shared);
        _ = client.Reload!();
        Draw(window);
        Press(window, "Team");
        Assert.True(Shown(window, "Shared by erik"));
        Press(window, "Edit");
        Press(window, "Edit pane");
        Last<TextBox>(window, "Title").Text = "Changed";
        Press(window, "Save pane");
        var pane = Assert.Single(client.Dashboards[0].View.Widgets);
        Assert.Equal(("Changed", "x", 7), (pane.Title, Assert.Single(pane.Match.Tags), pane.RowSpan));

        client.Dashboards[0] = client.Dashboards[0] with { Name = "Team of Anna", Version = 3 };
        Press(window, "Remove pane");
        Assert.Single(client.Dashboards[0].View.Widgets);
        Assert.True(Shown(window, "Someone else changed it.") && Shown(window, "Team of Anna"));
        Press(window, "Remove pane");   // now it is this version that is changed
        Assert.Empty(client.Dashboards[0].View.Widgets);
        Press(window, "Done");

        client.Dashboards.Clear();
        _ = client.Reload!();
        Draw(window);
        Assert.IsType<Dashboard>(shell.Screen);
    });

    [Fact]
    public Task SeparateNetworksAreDrawnBesideEachOther() => Run((_, _, _) =>
    {
        var (_, diagram, window) = Diagram(["a", "a1", "a2", "b", "b1"], ("a", "a1"), ("a", "a2"), ("b", "b1"));
        double X(string d) => diagram.CenterOf(d)!.Value.X;
        Assert.True(new[] { "a", "a1", "a2" }.Max(X) + 50 < new[] { "b", "b1" }.Min(X));
        Assert.Equal(diagram.CenterOf("a")!.Value.Y, diagram.CenterOf("b")!.Value.Y, 1.0);
        window.Close();
    });

    [Fact]
    public Task PortLabelsDoNotCoverEachOther() => Run((_, _, _) =>
    {
        // The demo office: the second path leaves floor-1 right beside the cable to its access point.
        var (_, diagram, window) = Diagram(["main", "f1", "f2", "printer", "camera", "ap1", "ap2", "server", "ups", "router"],
            ("main", "f1"), ("main", "f2"), ("f1", "f2"), ("main", "server"), ("main", "ups"), ("main", "router"), ("f1", "printer"), ("f1", "camera"), ("f1", "ap1"), ("f2", "ap2"));
        var labels = diagram.PortLabels.Select(p => p.At).ToList();
        for (var i = 0; i < labels.Count; i++)
            for (var j = 0; j < i; j++)
                Assert.False(Math.Abs(labels[i].X - labels[j].X) < 18 && Math.Abs(labels[i].Y - labels[j].Y) < 14, $"{labels[i]} covers {labels[j]}");
        window.Close();
    });

    [Fact]
    public Task ADeviceWithoutAKnownCableStaysInTheDiagram() => Run((_, _, _) =>
    {
        var (state, diagram, window) = Diagram(["root", "a", "b", "my-pc", "printer"], ("root", "a"), ("root", "b"));
        var lowest = new[] { "root", "a", "b" }.Max(d => diagram.CenterOf(d)!.Value.Y);
        Assert.All(["my-pc", "printer"], d => Assert.True(diagram.CenterOf(d)!.Value.Y > lowest + 50));
        Assert.Equal(5, state.Devices.Keys.Select(d => diagram.CenterOf(d)!.Value).Distinct().Count());
        string? opened = null;
        state.OpenDevice = id => opened = id;
        Click(window, diagram, diagram.CenterOf("my-pc")!.Value);
        Assert.Equal("my-pc", opened);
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
