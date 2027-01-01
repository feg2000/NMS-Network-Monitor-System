using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Desktop.Controls;
using NetworkMonitor.Desktop.Views;

namespace NetworkMonitor.Desktop;

public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new MainWindow(DesktopSettings.Load());
        base.OnFrameworkInitializationCompleted();
    }

    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace().StartWithClassicDesktopLifetime(args);
}

public sealed class MainWindow : Window
{
    private readonly DesktopSettings _settings;
    private CancellationTokenSource? _following;

    public MainWindow(DesktopSettings settings)
    {
        _settings = settings;
        Title = "Network Monitor";
        Icon = new(AssetLoader.Open(new("avares://NetworkMonitor.Desktop/icon.ico")));
        (Width, Height, MinWidth, MinHeight) = (1440, 900, 1000, 640);
        Background = Palette.Background;
        FontFamily = new("fonts:Inter#Inter, $Default");
        if (settings.FullScreen) WindowState = WindowState.FullScreen;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        };
        Closed += (_, _) => _following?.Cancel();
        ShowLogin(null);
    }

    private void ShowLogin(string? message)
    {
        _following?.Cancel();
        var client = new NmsClient(_settings.Servers);
        var name = new TextBox { Text = _settings.UserName, Width = 300 };
        var password = new TextBox { PasswordChar = '•', Width = 300 };
        var problem = Ui.Text(message ?? "", 13, Palette.Down);
        Button button = null!;
        var company = Ui.Column();
        async Task SignIn(Func<Task> login)
        {
            button.IsEnabled = company.IsEnabled = false;
            problem.Text = "";
            await AppState.Try(async () =>
            {
                await login();
                var state = new AppState(client, client.Session!.Role) { User = client.Session.Name, CompanyAccount = client.Session.Company, Panes = new(PaneSizes.DefaultFile) };
                state.SetConfig(await client.GetConfigAsync());
                await AppState.Try(state.LoadDashboardsAsync, _ => { });   // monitoring works without them, too
                ShowMain(client, state);
            }, text => problem.Text = text);
            button.IsEnabled = company.IsEnabled = true;
        }
        button = Ui.Button("Sign in", () => _ = SignIn(() => client.LoginAsync(name.Text ?? "", password.Text ?? "")), primary: true);
        button.IsDefault = true;
        var form = Ui.Column(Ui.Text("Network Monitor", 26, bold: true), Ui.Field("Name", name), Ui.Field("Password", password), button, company, problem,
            Ui.Text($"Version {typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]}", 11, Palette.Muted));
        _ = AppState.Try(async () =>
        {
            if ((await client.GetSignInAsync()).Company is { } info) company.Children.Add(CompanyButton(client, info, SignIn, problem));
        }, _ => { });
        form.Width = 300;
        form.HorizontalAlignment = HorizontalAlignment.Center;
        form.VerticalAlignment = VerticalAlignment.Center;
        Content = form;
        name.AttachedToVisualTree += (_, _) => (string.IsNullOrEmpty(name.Text) ? name : password).Focus();
    }

    private Control CompanyButton(NmsClient client, CompanySignInInfo info, Func<Func<Task>, Task> signIn, TextBlock message)
    {
        var place = new ContentControl();
        void Offer() => place.Content = Ui.Button($"Sign in with {info.Name}", () =>
        {
            var stop = new CancellationTokenSource();
            place.Content = Ui.Row(Ui.Text("Continue in your browser.", 13, Palette.Muted), Ui.Button("Cancel", stop.Cancel));
            message.Text = "";
            _ = AppState.Try(async () =>
            {
                try
                {
                    var login = await BrowserSignIn.RunAsync(info, async address =>
                    {
                        if (!await Launcher.LaunchUriAsync(address)) throw new ApiException("The browser could not be opened.");
                    }, stop.Token);
                    Activate();
                    await signIn(() => client.LoginCompanyAsync(login));
                }
                catch (OperationCanceledException) { }
                finally { Offer(); }
            }, text => message.Text = text);
        });
        Offer();
        return place;
    }

    private void ShowMain(NmsClient client, AppState state)
    {
        var shell = new Shell(state, client.Session!.Name, _settings.StartView, async () =>
        {
            ShowLogin(null);
            await Task.CompletedTask;
        });
        Content = shell;
        Title = state.Config.SystemName;

        var popups = new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight, MaxItems = 4 };
        state.NewAlarm += alarm =>
        {
            if (!state.Config.Channels.Any(c => c.Type == ChannelType.Desktop && alarm.Channels.Contains(c.Id))) return;
            popups.Show(new Notification(state.Severity(alarm.Severity)?.Name ?? alarm.Severity, alarm.Message,
                state.Rank(alarm.Severity) >= 3 ? NotificationType.Error : NotificationType.Warning, TimeSpan.FromSeconds(12), () => state.OpenDevice?.Invoke(alarm.Device)));
        };

        CancellationTokenSource? stream = null;
        var stop = _following = new();
        shell.WatchChanged += () => stream?.Cancel();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                stream = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                try
                {
                    await client.FollowAsync(shell.Watch, update => Dispatcher.UIThread.Post(async () =>
                    {
                        if (stop.IsCancellationRequested) return;
                        if (update.ConfigVersion != state.Config.Version)
                            await AppState.Try(async () => state.SetConfig(await client.GetConfigAsync()), _ => { });
                        state.Apply(update);
                        await state.FollowDashboardsAsync();
                    }), stream.Token);
                }
                catch (ApiException ex)
                {
                    Dispatcher.UIThread.Post(() => ShowLogin(ex.Message));
                    return;
                }
                catch (OperationCanceledException) { }
                if (stream.IsCancellationRequested) continue;   // the screen changed, so reconnect at once
                Dispatcher.UIThread.Post(state.SetUnlinked);
                await Task.Delay(500);
            }
        });
    }
}

/// <summary>Navigation, header and the current screen.</summary>
public sealed class Shell : UserControl
{
    private readonly AppState _state;
    private readonly string _user;
    private readonly StackPanel _menu = new() { Spacing = 2, Margin = new(8) }, _pages = new() { Spacing = 2 };
    private readonly DragOrder _order;
    private readonly ContentControl _screen = new() { Margin = new(8), HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly StackPanel _counts = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _title = Ui.Text("", 18, bold: true), _link = Ui.Text("", 12, Palette.Muted), _warning = Ui.Text("", 13, Brushes.White);
    private readonly Border _banner, _side, _serverDot = new() { Width = 9, Height = 9, CornerRadius = new(5), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _serverCount = Ui.Text("", 12, Palette.Muted);
    private readonly Button _servers;
    private readonly PathIcon _linkIcon = new()
    {
        Data = Geometry.Parse("M6 1 H18 V23 H6 Z M8.5 4 V6.5 H15.5 V4 Z M8.5 9 V11.5 H15.5 V9 Z M12 15 A2 2 0 1 0 12.01 15 Z"), Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center,
    };
    private string _view = "";
    private string? _device;
    private string _menuVersion = "";

    public Shell(AppState state, string user, string startView, Func<Task> signOut)
    {
        (_state, _user) = (state, user);
        _order = new(_pages, () => SetPageOrder([.. _pages.Children.Select(c => (string)c.Tag!)]));
        state.OpenDevice = OpenDevice;
        state.OpenEvents = OpenEvents;
        state.OpenAlert = OpenAlert;
        _banner = new() { Background = Palette.Down, Padding = new(12, 6), Child = _warning, IsVisible = false };

        var header = new DockPanel { Background = Palette.Panel, Height = 54 };
        _servers = new() { Content = Ui.Row(_serverDot, _serverCount), Background = Brushes.Transparent, Padding = new(8, 6), VerticalAlignment = VerticalAlignment.Center };
        _servers.Click += (_, _) => ShowServers();
        ToolTip.SetTip(_servers, "Show the servers");
        Avalonia.Automation.AutomationProperties.SetName(_servers, "Servers");
        var right = Ui.Row(_linkIcon, _link, _servers, Ui.Button($"{user} ({state.Role})", () => Show("", new PasswordPage(state, user, () => OpenView(_view)))), Ui.Button("Sign out", () => _ = signOut()));
        right.Margin = new(0, 0, 14, 0);
        _title.Margin = new(16, 0, 24, 0);
        DockPanel.SetDock(right, Dock.Right);
        DockPanel.SetDock(_title, Dock.Left);
        header.Children.AddRange([right, _title, _counts]);

        var side = _side = new Border { Background = Palette.Panel, Child = new ScrollViewer { Content = _menu }, Margin = new(0, 1, 0, 0) };
        var page = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_banner, Dock.Top);
        DockPanel.SetDock(side, Dock.Left);
        page.Children.AddRange([header, _banner, side, _screen]);
        Content = page;

        state.Updated += Refresh;
        state.ConfigChanged += () => Rebuild();
        state.DashboardsChanged += FollowDashboards;
        _view = state.Config.Views.Any(v => v.Id == startView) || Saved(startView) is not null ? startView : FirstView;
        Rebuild();
        Refresh();
    }

    /// <summary>Raised when the screen needs different readings from the server.</summary>
    public event Action? WatchChanged;
    public WatchRequest Watch { get; private set; } = new();
    public Control? Screen => _screen.Content as Control;

    private void Rebuild()
    {
        if (_menuVersion == _state.Config.Version) return;
        _menuVersion = _state.Config.Version;
        BuildMenu();

        // An open settings form is kept, so a colleague's change does not erase what is being typed.
        if (_device is null && _screen.Content is not DashboardPage { IsEditing: true }) OpenView(_view);
    }

    private string FirstView => _state.Config.Views.FirstOrDefault()?.Id ?? "";
    private SavedDashboard? Saved(string id) => _state.Dashboards.FirstOrDefault(d => d.Id.ToString() == id);

    /// <summary>A page that a colleague changed or deleted is shown as it is now, unless someone is working on it here.</summary>
    private void FollowDashboards()
    {
        BuildMenu();
        if (_device is null && _screen.Content is DashboardPage { IsEditing: false } page && Saved(page.Id.ToString())?.Version != page.Version) OpenView(_view);
    }

    private void OpenDashboard(SavedDashboard saved, bool edit)
    {
        (_view, _device) = (saved.Id.ToString(), null);
        BuildMenu();
        _screen.Content = new DashboardPage(_state, saved, edit, view => SetWatch(Watching(view)), id => OpenView(id ?? FirstView));
    }

    private void NewDashboard() => Show(NewPlace, new DashboardForm(_state, null, async wanted =>
    {
        if (wanted is null)
        {
            OpenView(_view);
            return null;
        }
        string? problem = null;
        try
        {
            await _state.Client.SaveDashboardAsync(wanted);
            await _state.LoadDashboardsAsync();
        }
        catch (ApiException ex) { problem = ex.Message; }
        if (problem is null && Saved(wanted.Id.ToString()) is { } saved) OpenDashboard(saved, edit: true);
        return problem;
    }));

    private const string MenuPane = "menu", Line = "|";

    // A window with a panel at its left, and an arrow that shows where the edge of the panel will go.
    private const string SidePanel = "M1 3 H23 V21 H1 Z M3 5 V19 H7.5 V5 Z M9.5 5 V19 H21 V5 Z ",
        ToLeft = "M16.5 7.5 L18 9 L15 12 L18 15 L16.5 16.5 L12 12 Z", ToRight = "M14 7.5 L12.5 9 L15.5 12 L12.5 15 L14 16.5 L18.5 12 Z";
    private bool IsNarrow => _state.Panes[MenuPane] is not null;

    private void BuildMenu()
    {
        _side.Width = IsNarrow ? 58 : 190;
        _menu.Children.Clear();
        _menu.Children.Add(MenuButton(IsNarrow ? "Show the menu" : "Hide the menu", SidePanel + (IsNarrow ? ToRight : ToLeft), false, () =>
        {
            _state.Panes.Set(MenuPane, IsNarrow ? null : 1);
            BuildMenu();
        }, showName: false));
        _pages.Children.Clear();
        _menu.Children.Add(_pages);
        foreach (var id in PageOrder())
        {
            if (id == Line)
            {
                _pages.Children.Add(Separator(id));
                continue;
            }
            var view = _state.Config.Views.FirstOrDefault(v => v.Id == id);
            var button = view is null
                ? MenuButton(Saved(id)!.Name, IconOf(ViewType.Dashboard), id == _view && _device is null, () => OpenView(id), !IsNarrow)
                : MenuButton(view.Name, _state.Config.Icons.GetValueOrDefault(view.Icon) ?? IconOf(view.Type), id == _view && _device is null, () => OpenView(id), !IsNarrow);
            button.Tag = id;
            button.ContextMenu = new() { ItemsSource = new[] { Item("Move up", () => MovePage(id, -1)), Item("Move down", () => MovePage(id, 1)), Item("Standard order", () => SetPageOrder([])) } };
            _order.Attach(button);
            _pages.Children.Add(button);
        }
        _menu.Children.Add(MenuButton("New dashboard", "M10.5 4 H13.5 V10.5 H20 V13.5 H13.5 V20 H10.5 V13.5 H4 V10.5 H10.5 Z", _device == NewPlace, NewDashboard, !IsNarrow));
        if (_state.Role != Role.Admin) return;
        _menu.Children.Add(Separator(null));
        _menu.Children.Add(MenuButton("Accounts", "M12 3 A4.5 4.5 0 1 0 12.01 3 Z M3 21 C3 16 7 14 12 14 C17 14 21 16 21 21 Z", _device == AccountsPlace,
            () => Show(AccountsPlace, new AccountsPage(_state, _user)), !IsNarrow));
    }

    private static Border Separator(string? id) => new() { Height = 1, Background = Palette.Line, Margin = new(8, 6), Tag = id };
    private static MenuItem Item(string name, Action action)
    {
        var item = new MenuItem { Header = name };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Ids of the pages as they are in the menu, with the line between the standard pages and the others.</summary>
    private List<string> PageOrder()
    {
        List<string> views = [.. _state.Config.Views.Select(v => v.Id)], own = [.. _state.Dashboards.Select(d => d.Id.ToString())];
        List<string> order = [.. _state.Panes.Order(MenuPane).Where(id => id == Line || views.Contains(id) || own.Contains(id))];

        // Pages that are new since someone arranged the menu.
        if (!order.Contains(Line)) order.Add(Line);
        foreach (var id in views.Except(order).ToList()) order.Insert(order.IndexOf(Line), id);
        order.AddRange(own.Except(order).ToList());
        return order;
    }

    private void SetPageOrder(List<string> order)
    {
        _state.Panes.SetOrder(MenuPane, order);
        BuildMenu();
    }

    private void MovePage(string id, int by)
    {
        var order = PageOrder();
        var (from, to) = (order.IndexOf(id), order.IndexOf(id) + by);
        if (from < 0 || to < 0 || to >= order.Count) return;
        (order[from], order[to]) = (order[to], order[from]);
        SetPageOrder(order);
    }

    private static string IconOf(ViewType type) => type switch
    {
        ViewType.Map => "M12 2 A7 7 0 0 0 5 9 C5 14 12 22 12 22 C12 22 19 14 19 9 A7 7 0 0 0 12 2 Z M12 6.5 A2.5 2.5 0 1 0 12.01 6.5 Z",
        ViewType.Alarms => "M12 2 C8.5 2 6 4.5 6 8 V14 L4 17 V18 H20 V17 L18 14 V8 C18 4.5 15.5 2 12 2 Z M10 19.5 H14 A2 2 0 0 1 10 19.5 Z",
        ViewType.Devices => "M3 4 H21 V10 H3 Z M6 6 V8 H8 V6 Z M3 14 H21 V20 H3 Z M6 16 V18 H8 V16 Z",
        ViewType.Events => "M3 5 H6 V8 H3 Z M8 5 H21 V8 H8 Z M3 10.5 H6 V13.5 H3 Z M8 10.5 H21 V13.5 H8 Z M3 16 H6 V19 H3 Z M8 16 H21 V19 H8 Z",
        _ => "M3 3 H11 V13 H3 Z M13 3 H21 V9 H13 Z M13 11 H21 V21 H13 Z M3 15 H11 V21 H3 Z",
    };

    private static Button MenuButton(string name, string icon, bool isCurrent, Action action, bool showName)
    {
        Geometry? shape = null;
        try { shape = Geometry.Parse(icon); }
        catch (Exception) { }   // a mistake in the configuration must not hide the menu
        var content = Ui.Row(new PathIcon { Data = shape, Width = 17, Height = 17, Foreground = isCurrent ? Palette.Accent : Palette.Muted });
        content.Spacing = 12;
        if (showName)
        {
            var text = Ui.Text(name, 14);
            (text.MaxWidth, text.TextWrapping, text.TextTrimming) = (126, TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);
            content.Children.Add(text);
        }
        var button = new Button
        {
            Content = content, Padding = new(12, 9), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = isCurrent ? Palette.PanelLight : Brushes.Transparent,
        };
        button.Click += (_, _) => action();
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        if (showName && name.Length < 16) return button;
        ToolTip.SetTip(button, name);
        ToolTip.SetPlacement(button, PlacementMode.Right);
        return button;
    }

    private const string AccountsPlace = "/accounts", NewPlace = "/new-dashboard", ServersPlace = "/servers";

    private void ShowServers() => Show(ServersPlace, new ServersPage(_state));

    /// <summary>Shows a page that is not in the configuration. It stays open when a colleague changes that.</summary>
    private void Show(string place, Control page)
    {
        _device = place;
        BuildMenu();
        SetWatch(new());
        _screen.Content = page;
    }

    public void OpenView(string id)
    {
        if (Saved(id) is { } saved)
        {
            OpenDashboard(saved, edit: false);
            return;
        }
        if ((_state.Config.Views.FirstOrDefault(v => v.Id == id) ?? _state.Config.Views.FirstOrDefault()) is not { } view) return;
        (_view, _device) = (view.Id, null);
        BuildMenu();
        SetWatch(Watching(view));
        _screen.Content = view.Type switch
        {
            ViewType.Map => new SystemMap(_state, view),
            ViewType.Alarms => new AlarmList(_state, view.Match, compact: false),
            ViewType.Events => new EventsPage(_state, null, null),
            ViewType.Devices => new DeviceList(_state, view.Match, AddDevice),
            _ => new Dashboard(_state, view),
        };
    }

    /// <summary>The readings that a page shows.</summary>
    private WatchRequest Watching(ViewDef view) => new()
    {
        Metrics = [.. view.Widgets.SelectMany(w => w.TileMetrics.Append(w.Metric ?? "")).Concat(view.Vehicles.Select(v => v.PositionMetric))
            .Concat(view.Widgets.Any(w => w.Type == WidgetType.Topology)
                ? _state.Config.DeviceTypes.SelectMany(t => t.Metrics).Where(m => m is { Kind: MetricKind.State, Table: true }).Select(m => m.Id) : [])
            .Where(m => m.Length > 0).Distinct()],
    };

    public void OpenDevice(string id)
    {
        if (ServerAlarms.Is(id))   // from an alarm about a server
        {
            ShowServers();
            return;
        }
        _device = id;
        BuildMenu();
        SetWatch(new() { Devices = [id] });
        _screen.Content = new DevicePage(_state, id, () => OpenView(_view));
    }

    private void OpenEvents(string? device)
    {
        if (device is null) return;
        _device = device;
        BuildMenu();
        SetWatch(new());
        _screen.Content = new EventsPage(_state, device, () => OpenDevice(device));
    }

    private void OpenAlert(AlertStart start)
    {
        // The same screen comes back afterwards, so a search or a scroll position is not lost.
        var (screen, device, watch) = (_screen.Content, _device, Watch);
        _device = "";   // keeps the form open when a colleague changes the configuration
        _screen.Content = new AlertPage(_state, start, devices => SetWatch(new() { Devices = devices }), message =>
        {
            _device = device;
            SetWatch(watch);
            _screen.Content = screen;
            if (message is null) return;
            (screen as DevicePage)?.Report(message);
            (screen as EventsPage)?.Report(message);
        });
    }

    private void SetWatch(WatchRequest watch)
    {
        Watch = watch;
        WatchChanged?.Invoke();
    }

    private void AddDevice()
    {
        var name = new TextBox();
        var address = new TextBox { PlaceholderText = "10.20.0.1" };
        var port = new TextBox { Text = "161" };
        var credential = Ui.Choice(_state.Config.CredentialIds, c => c, _state.Config.CredentialIds.FirstOrDefault());
        var site = Ui.Choice(["", .. _state.Config.Sites.Select(s => s.Id)], s => s.Length == 0 ? "None" : _state.SiteName(s), "");
        var problem = Ui.Text("", 13, Palette.Down);
        var form = Ui.Column(Ui.Text("Add device", 20, bold: true),
            Ui.Text("Add the main switch here, then use Discover on its page to find everything connected to it.", 13, Palette.Muted),
            Ui.Field("Name", name), Ui.Field("Address", address), Ui.Field("SNMP port", port), Ui.Field("SNMP credential", credential), Ui.Field("Site", site),
            Ui.Row(Ui.Button("Add device", async () =>
            {
                var id = string.Concat((name.Text ?? "").Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
                if (id.Length == 0 || string.IsNullOrWhiteSpace(address.Text)) { problem.Text = "A name and an address are required."; return; }
                if (!int.TryParse(port.Text, out var number)) { problem.Text = "The port must be a whole number."; return; }
                await AppState.Try(async () =>
                {
                    await _state.Client.AddDeviceAsync(new()
                    {
                        Id = id, Name = name.Text!.Trim(), Address = address.Text.Trim(), Port = number, Type = ConfigValidator.AutoType,
                        Credential = (string?)credential.SelectedItem, Site = site.SelectedItem is string { Length: > 0 } s ? s : null,
                    });
                    _state.SetConfig(await _state.Client.GetConfigAsync());
                    OpenDevice(id);
                }, text => problem.Text = text);
            }, primary: true), Ui.Button("Cancel", () => OpenView(_view))), problem);
        form.Width = 420;
        form.HorizontalAlignment = HorizontalAlignment.Left;
        form.Margin = new(12);
        _screen.Content = new ScrollViewer { Content = form };
    }

    private void Refresh()
    {
        _title.Text = _state.Config.SystemName;
        _counts.Children.Clear();
        foreach (var s in _state.Config.Severities.OrderByDescending(s => s.Rank))
        {
            var count = _state.Alarms.Count(a => a.Severity == s.Id && a.ClearedAt is null && !a.Suppressed);
            _counts.Children.Add(new Border
            {
                BorderBrush = _state.SeverityBrush(s.Id), BorderThickness = new(0, 0, 0, 3), Background = count > 0 ? Palette.PanelLight : Brushes.Transparent,
                Padding = new(10, 4), Height = 34, CornerRadius = new(4), Child = Ui.Text($"{s.Name} {count}", 13, count > 0 ? Palette.Text : Palette.Muted, bold: count > 0),
            });
        }

        var last = _state.Last;
        _link.Text = last is null ? "Connecting" : $"{last.Node}, {last.Time.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)}";
        _linkIcon.Foreground = last is null ? Palette.Unknown : _state.Linked ? Palette.Ok : Palette.Down;
        ToolTip.SetTip(_linkIcon, last is null ? "Connecting" : _state.Linked ? $"Connected to {last.Node}" : $"The link to {last.Node} is lost");
        var (working, expected) = ServersPage.Count(last);
        _serverCount.Text = ServersPage.Summary(last);
        (_serverDot.Background, _serverCount.Foreground) = !_state.Linked ? (Palette.Unknown, Palette.Muted) : working < expected ? (Palette.Series[1], Palette.Series[1]) : (Palette.Ok, Palette.Muted);
        _servers.IsVisible = expected > 0;
        _warning.Text = last is null ? ""
            : !_state.Linked ? "The link to the servers is lost. What you see may be out of date. Reconnecting..."
            : !last.DatabaseOnline ? "The database is unreachable. Monitoring continues, but changes cannot be saved."
            : last.ConfigIssues?.FirstOrDefault(i => i.StartsWith("Error")) is { } issue ? $"The configuration files have an error, so the previous configuration is still in use. {issue}"
            : last.Nodes?.Any(n => !n.SameConfig) == true ? "The servers have different configuration files. Copy the same files to all of them."
            : "";
        _banner.IsVisible = _warning.Text.Length > 0;
        (_screen.Content as ILive)?.Refresh();
    }
}
