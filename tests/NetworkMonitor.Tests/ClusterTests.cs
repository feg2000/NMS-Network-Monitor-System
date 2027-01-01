using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Simulator;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Two real server processes, a real database and the simulated airport.</summary>
public sealed class ClusterTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Password = "test-admin-password";
    private const int SnmpPort = 22161;
    private static readonly string[] Urls = ["http://127.0.0.1:25080", "http://127.0.0.1:25081"];

    private readonly string _config = Path.Combine(Path.GetTempPath(), "nms-config-" + Guid.NewGuid().ToString("N"));
    private readonly Process?[] _servers = new Process?[2];
    private readonly HttpClient[] _clients = [new() { BaseAddress = new(Urls[0]) }, new() { BaseAddress = new(Urls[1]) }];
    private readonly List<string>[] _logs = [[], []];
    private SimulatedNetwork _network = null!;
    private string _database = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props"))) root = Path.GetDirectoryName(root)!;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "samples", "airport"), "*.yaml", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_config, Path.GetRelativePath(Path.Combine(root, "samples", "airport"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, (await File.ReadAllTextAsync(file, Ct)).Replace("port: 1161", $"port: {SnmpPort}")
                .Replace("port: 9100", "port: 29100")   // a running demo would answer on the normal port
                .Replace("leaseSeconds: 10", "leaseSeconds: 4").Replace("heartbeatSeconds: 2", "heartbeatSeconds: 1")
                .Replace("intervalSeconds: 5", "intervalSeconds: 1").Replace("timeoutSeconds: 2", "timeoutSeconds: 0.5").Replace("portUpDelaySeconds: 20", "portUpDelaySeconds: 1"), Ct);
        }

        var scenario = Scenario.Load(Path.Combine(AppContext.BaseDirectory, "network.yaml"));
        scenario.SnmpPort = SnmpPort;
        scenario.TrapTargets = ["127.0.0.1:25162"];
        scenario.LogTargets = ["127.0.0.1:25514", "127.0.0.1:25515"];
        foreach (var (id, address, port) in new[] { ("laptop-01", "127.0.5.3", "7"), ("reader-01", "127.0.5.4", "8") })
        {
            scenario.Devices.Add(new() { Id = id, Address = address, Lldp = false, Unplugged = true, AddressKnown = id != "reader-01" });
            scenario.Links.Add(["sw-03", port, id, "1"]);
        }
        _network = new(scenario);

        await using var db = await postgres.CreateDatabase();
        _database = db.ConnectionString;
        Start(0);
        Start(1);
        for (var i = 0; i < 2; i++)
        {
            var client = _clients[i];
            await Eventually(async () => (await client.GetAsync("health/ready", Ct)).IsSuccessStatusCode, "server ready", 60);
            await SignIn(client, "admin", Password);
        }
    }

    private void Start(int i)
    {
        var info = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "NetworkMonitor.Server.dll")])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            Environment =
            {
                ["NMS_NODE_ID"] = $"node-{i}", ["NMS_URL"] = Urls[i], ["NMS_DATABASE"] = _database, ["NMS_CONFIG"] = _config,
                ["NMS_CLUSTER_KEY"] = new string('k', 32), ["NMS_ADMIN_PASSWORD"] = Password, ["NMS_TRAP_PORT"] = $"{25162 + i}", ["NMS_LOG_PORT"] = $"{25514 + i}",
            },
        };
        var process = _servers[i] = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => { lock (_logs[i]) _logs[i].Add(e.Data ?? ""); };
        process.ErrorDataReceived += (_, e) => { lock (_logs[i]) _logs[i].Add(e.Data ?? ""); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
            if (server is { HasExited: false })
            {
                server.Kill();
                await server.WaitForExitAsync();
            }
        if (TestContext.Current.TestState?.Result == TestResult.Failed)
            for (var i = 0; i < 2; i++)
                lock (_logs[i]) TestContext.Current.TestOutputHelper?.WriteLine($"--- node-{i}\n{string.Join('\n', _logs[i].TakeLast(40))}");
        await _network.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    private static async Task SignIn(HttpClient client, string name, string password)
    {
        client.DefaultRequestHeaders.Authorization = null;
        var response = await client.PostAsJsonAsync("api/login", new LoginRequest(name, password), Ct);
        response.EnsureSuccessStatusCode();
        var session = await response.Content.ReadFromJsonAsync<LoginResponse>(NmsJson.Options, Ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session!.Token);
    }

    private static async Task Eventually(Func<Task<bool>> condition, string what, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            try { if (await condition()) return; }
            catch (HttpRequestException) { }
            if (DateTime.UtcNow > until) throw new System.TimeoutException($"Not seen within {seconds} s: {what}");
            await Task.Delay(200, Ct);
        }
    }

    private static async Task<LiveUpdate> Now(HttpClient client, params string[] metrics)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/live") { Content = JsonContent.Create(new WatchRequest { Metrics = [.. metrics] }) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        return JsonSerializer.Deserialize<LiveUpdate>((await reader.ReadLineAsync(Ct))!, NmsJson.Options)!;
    }

    private static async Task<int> Connected(HttpClient client) => (await Now(client)).Devices.Count(d => d.Connected == true);

    private static async Task<Alarm?> FindAlarm(HttpClient client, string rule, string device) =>
        (await Now(client)).Alarms!.FirstOrDefault(a => a.Rule == rule && a.Device == device);

    private static async Task<List<EventItem>> EventsOf(HttpClient client, string device)
    {
        var query = new EventQuery { Device = device, From = DateTimeOffset.UtcNow.AddHours(-1), To = DateTimeOffset.UtcNow.AddMinutes(1) };
        var response = await client.PostAsJsonAsync("api/events", query, NmsJson.Options, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EventPage>(NmsJson.Options, Ct))!.Items;
    }

    [Fact]
    public async Task TwoServersShareTheWorkAndSurviveACrash()
    {
        // Both servers show every device, although each polls only its share.
        foreach (var client in _clients)
            await Eventually(async () => await Connected(client) == 10, "all 10 simulated SNMP devices connected on each server");
        var parking = (await Now(_clients[0], "port-status")).Devices.Single(d => d.Id == "sw-04");
        Assert.Equal(("wayside-switch", "wayside-switch", "switch"), (parking.Type, parking.DetectedType, parking.Icon));
        Assert.Contains(parking.Values, v => v is { Metric: "port-status", Instance: "ge1", Value: 1 });

        // A trap reaches only the first server, whichever one polls the device.
        await _network.SetPort("sw-02", 3, up: false);
        foreach (var client in _clients)
            await Eventually(async () => await FindAlarm(client, "port-down", "sw-02") is not null, "port alarm");

        // An acknowledgement made on one server shows on the other, with the user's name.
        var alarm = (await FindAlarm(_clients[1], "port-down", "sw-02"))!;
        (await _clients[1].PostAsync($"api/alarms/{alarm.Id}/acknowledge", null, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await FindAlarm(_clients[0], "port-down", "sw-02"))?.AcknowledgedBy == "admin", "acknowledgement on the other server");
        Assert.Equal(HttpStatusCode.Conflict, (await _clients[0].PostAsync($"api/alarms/{alarm.Id}/acknowledge", null, Ct)).StatusCode);

        // Kill one server without warning. The other takes over all devices and keeps the same alarm.
        Assert.DoesNotContain((await Now(_clients[1])).Alarms!, a => ServerAlarms.Is(a.Device));
        Assert.All((await Now(_clients[1])).Nodes!, n => Assert.Equal(ServerState.Working, n.State));
        _servers[0]!.Kill();

        // Until the other server takes over, nobody polls the devices of the failed one. Their messages must not get lost.
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" }) await _network.SendLog(device, 3, $"%SYS-3-CRASH: Sent by {device} during the takeover");
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" }) await _network.SetPort(device, 2, up: false);
        var clock = Stopwatch.StartNew();
        await Eventually(async () =>
        {
            var metrics = await _clients[1].GetStringAsync("metrics", Ct);
            Assert.All((await Now(_clients[1])).Devices.Where(d => d.Type != "vehicle"), d => Assert.True(d is { Type: not null, Connected: not null }, $"{d.Id} became unknown"));
            return metrics.Contains("nms_owned_devices{node=\"node-1\"} 14");
        }, "takeover of all 14 devices");
        TestContext.Current.TestOutputHelper?.WriteLine($"Takeover took {clock.Elapsed.TotalSeconds:N1} s");
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" })
            await Eventually(async () => (await EventsOf(_clients[1], device)).Count(e => e.Text.EndsWith("during the takeover")) == 1, $"message of {device}", 10);
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" })
        {
            await Eventually(async () => (await Now(_clients[1])).Alarms!.Any(a => a is { Rule: "port-down", Instance: "ge2" } && a.Device == device), $"port alarm of {device}", 10);
            await Eventually(async () => (await EventsOf(_clients[1], device)).Count(e => e.Text == "Port status ge2: Up \u2192 Down") == 1, $"port change of {device}", 10);
        }
        Assert.Contains((await Now(_clients[1])).Alarms!, a => a.Id == alarm.Id && a.AcknowledgedBy == "admin");

        // New faults are still noticed, and the restarted server takes its share back.
        _network.SetOffline("radio-01", true);
        await Eventually(async () => await FindAlarm(_clients[1], "device-unreachable", "radio-01") is not null, "new alarm after the crash");

        // The missing server is an alarm, too. Taking note of it does not end it, but its return does.
        await Eventually(async () => await FindAlarm(_clients[1], "server-failed", "server:node-0") is not null, "alarm about the server", 40);
        var missing = (await FindAlarm(_clients[1], "server-failed", "server:node-0"))!;
        Assert.Equal(("Server node-0 is not responding", "popup"), (missing.Message, Assert.Single(missing.Channels)));
        Assert.Equal([ServerState.Failed, ServerState.Working], (await Now(_clients[1])).Nodes!.OrderBy(n => n.Id).Select(n => n.State));
        Assert.Equal(HttpStatusCode.Conflict, (await _clients[1].DeleteAsync("api/servers/node-1", Ct)).StatusCode);
        (await _clients[1].PostAsync($"api/alarms/{missing.Id}/acknowledge", null, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => await FindAlarm(_clients[1], "server-failed", "server:node-0") is { AcknowledgedBy: "admin", ClearedAt: null }, "acknowledged, but still there");
        Start(0);
        await Eventually(async () => await FindAlarm(_clients[1], "server-failed", "server:node-0") is null, "end of the alarm about the server", 40);
        await Eventually(async () =>
        {
            var metrics = await _clients[1].GetStringAsync("metrics", Ct);
            return !metrics.Contains("nms_owned_devices{node=\"node-1\"} 14");
        }, "devices shared again", 40);
        await Eventually(async () => await Connected(_clients[1]) == 9, "everything but the failed radio connected");
    }

    [Fact]
    public async Task WhatHappenedCanBeLookedUpAndTurnedIntoAnAlert()
    {
        var (a, b) = (_clients[0], _clients[1]);
        await Eventually(async () => await Connected(a) == 10, "all devices connected");
        Task<List<EventItem>> Events(string device) => EventsOf(b, device);

        // A trap without a rule is not lost, and it becomes an alert that works from then on.
        const string oid = "1.3.6.1.4.1.32473.10.1.0.7";
        await _network.SendTrap("sw-01", oid, "Power supply 2 failed");
        await Eventually(async () => (await Events("sw-01")).Any(e => e is { Kind: EventKind.Trap, Source: oid }), "trap in the history");
        Assert.Equal($"Trap {oid}: Power supply 2 failed", (await Events("sw-01")).Single(e => e.Source == oid).Text);
        var rule = new TrapRuleDef { Name = "Power supply", Oid = oid, Severity = "major", Match = new() { Devices = ["sw-01"] }, Message = "{device}: {text}" };
        (await a.PutAsJsonAsync("api/trap-rules/power", rule, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await b.GetFromJsonAsync<UiConfig>("api/config", NmsJson.Options, Ct))!.EditableTrapRules.Contains("power"), "rule on the other server");
        await Eventually(async () =>
        {
            await _network.SendTrap("sw-01", oid, "Power supply 2 failed");
            return (await FindAlarm(b, "power", "sw-01"))?.Message == "Station 1 switch: Power supply 2 failed";
        }, "alarm from the new rule");

        // Both servers receive a log message, but it is one event, on whichever server polls the device.
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" }) await _network.SendLog(device, 4, $"%SEC-4-LOGIN: Wrong password on {device}");
        await Task.Delay(2500, Ct);
        foreach (var device in new[] { "sw-01", "sw-02", "sw-03", "sw-04" })
            Assert.Equal((1, 4.0, "SEC-4-LOGIN"), Assert.Single((await Events(device)).Where(e => e.Kind == EventKind.Log).Select(e => (e.Count, e.Value!.Value, e.Source))));

        // Port changes are listed, and an alert can be tested on them before it is saved.
        for (var i = 0; i < 2; i++)
        {
            await _network.SetPort("sw-02", 4, up: false);
            await Task.Delay(2500, Ct);
            await _network.SetPort("sw-02", 4, up: true);
            await Task.Delay(2500, Ct);
        }
        await Eventually(async () => (await Events("sw-02")).Count(e => e is { Kind: EventKind.State, Text: "Port status ge4: Up \u2192 Down" }) == 2, "port changes in the history");
        var test = new AlertTestRequest(new()
        {
            Severity = "minor", Match = new() { Devices = ["sw-02"] },
            Conditions = [new() { Metric = "port-status", Instance = "ge4", When = Comparison.Equal, Value = 2, Times = 2, WithinMinutes = 10 }],
        }, 14);
        await Eventually(async () => (await (await a.PostAsJsonAsync("api/alert-rules/test", test, NmsJson.Options, Ct)).Content
            .ReadFromJsonAsync<AlertTestResult>(NmsJson.Options, Ct))!.Count == 1, "test finds the pattern once");
        test.Rule.Severity = "nonsense";
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("api/alert-rules/test", test, NmsJson.Options, Ct)).StatusCode);
    }

    [Fact]
    public async Task ACombinedAlertWorksAcrossServersAndSurvivesACrash()
    {
        var (a, b) = (_clients[0], _clients[1]);
        await Eventually(async () => await Connected(a) == 10, "all devices connected");
        const string restarted = "1.3.6.1.6.3.1.1.5.1", charge = "1.3.6.1.2.1.33.1.2.4.0";

        // Several devices take part, so with two servers the steps are spread over both.
        var rule = new PatternRuleDef
        {
            Name = "Power problem", Severity = "major", WithinMinutes = 10, InOrder = true, CountOngoing = false,
            Steps =
            [
                new() { Device = "ups-01", Metric = "battery-charge", When = Comparison.Below, Value = 50 },
                new() { Device = "ups-03", Metric = "battery-charge", When = Comparison.Below, Value = 50 },
                new() { Device = "sw-01", Oid = restarted }, new() { Device = "sw-02", Oid = restarted }, new() { Device = "radio-03", Metric = "reachable", Value = 0 },
            ],
        };
        var bad = new PatternRuleDef { Name = "Only one step", Severity = "major", Steps = [rule.Steps[0]] };
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync("api/pattern-rules/bad", bad, NmsJson.Options, Ct)).StatusCode);
        (await a.PutAsJsonAsync("api/pattern-rules/power", rule, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await b.GetFromJsonAsync<UiConfig>("api/config", NmsJson.Options, Ct))!.EditablePatternRules.Contains("power"), "rule on the other server");
        await Task.Delay(3000, Ct);

        _network.SetValue("ups-01", charge, 40);
        await Task.Delay(3000, Ct);
        _network.SetValue("ups-03", charge, 40);
        await Task.Delay(3000, Ct);
        await _network.SendTrap("sw-01", restarted, "");
        await _network.SendTrap("sw-02", restarted, "");
        await Task.Delay(4000, Ct);
        Assert.Null(await FindAlarm(b, "power", "ups-01"));

        // One server crashes in the middle of the pattern. The traps went to that server only.
        _servers[0]!.Kill();
        await Eventually(async () => (await b.GetStringAsync("metrics", Ct)).Contains("nms_owned_devices{node=\"node-1\"} 14"), "takeover of all devices");
        await Task.Delay(3000, Ct);
        Assert.Null(await FindAlarm(b, "power", "ups-01"));
        _network.SetOffline("radio-03", true);
        await Eventually(async () => await FindAlarm(b, "power", "ups-01") is not null, "combined alarm after the last step");
        Assert.StartsWith("Power problem (Station 1 UPS: Battery charge below 50%, then Station 3 UPS", (await FindAlarm(b, "power", "ups-01"))!.Message);
    }

    [Fact]
    public async Task OneIncidentIsOneAlarmAndEmptyPortsAreQuiet()
    {
        var (a, b) = (_clients[0], _clients[1]);
        await Eventually(async () => await Connected(a) == 10, "all devices connected");
        (await a.PostAsJsonAsync("api/discovery", new DiscoveryRequest("sw-01"), Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await b.GetFromJsonAsync<UiConfig>("api/config", NmsJson.Options, Ct))!.Links.Count == 11, "links known", 60);

        // The vehicles are not simulated here, so their alarms are left out.
        async Task<List<Alarm>> Shown(HttpClient client) => [.. (await Now(client)).Alarms!.Where(x => !x.Suppressed && !x.Device.StartsWith("vehicle"))];
        Assert.Contains((await Now(a, "port-status")).Devices.Single(d => d.Id == "sw-01").Values, v => v is { Instance: "ge8", Value: 2 });
        await Task.Delay(3000, Ct);
        Assert.Empty(await Shown(a));

        // Someone pulls the cable of a radio.
        await _network.Unplug("radio-02");
        await Eventually(async () => await FindAlarm(b, "device-unreachable", "radio-02") is { Suppressed: true, PartOf: not null }, "radio alarm attached to the port alarm");
        var alarm = Assert.Single(await Shown(b));
        Assert.Equal(("Station 2 radio disconnected from Station 2 switch, port ge3", "critical"), (alarm.Message, alarm.Severity));

        // Plugged in again and acknowledged once, everything is gone.
        await _network.PlugIn("radio-02");
        await Eventually(async () => (await FindAlarm(b, "device-unreachable", "radio-02"))?.ClearedAt is not null && (await Shown(b)).All(x => x.ClearedAt is not null), "repaired");
        Assert.Single(await Shown(b));
        (await a.PostAsync($"api/alarms/{alarm.Id}/acknowledge", null, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await Now(b)).Alarms!.All(x => x.Device.StartsWith("vehicle")), "one acknowledgement for the whole incident");

        // A whole switch fails, together with what hangs on it.
        foreach (var id in new[] { "radio-02", "ups-02" }) _network.SetOffline(id, true);
        await _network.Unplug("sw-02");
        await Eventually(async () => await Shown(b) is [{ Rule: "device-unreachable", Device: "sw-02" }]
            && (await Now(b)).Alarms!.Count(x => x.Suppressed) == 4, "one alarm for the failed switch, with four side effects", 30);
    }

    [Fact]
    public async Task ADeviceThatIsPluggedInIsFoundWatchedAndAnnounced()
    {
        var (a, b) = (_clients[0], _clients[1]);
        await Eventually(async () => await Connected(a) == 10, "all devices connected");
        async Task<DeviceStatus?> Device(HttpClient client, string address) => (await Now(client)).Devices.FirstOrDefault(d => d.Address == address);

        // Nobody asks for a discovery: the port coming up is enough.
        await _network.PlugIn("sensor-01");
        await Eventually(async () => await Device(b, "127.0.5.2") is { Type: "ping", Connected: true, Parent: "sw-03" }, "sensor found and answering ping", 30);
        var sensor = (await Device(b, "127.0.5.2"))!;
        await Eventually(async () => await FindAlarm(b, "new-device", sensor.Id) is not null, "announcement");
        var alarm = (await FindAlarm(b, "new-device", sensor.Id))!;
        Assert.Equal("New device 127.0.5.2 on Station 3 switch, port ge6", alarm.Message);
        (await a.PostAsync($"api/alarms/{alarm.Id}/acknowledge", null, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => await FindAlarm(b, "new-device", sensor.Id) is null, "announcement gone once acknowledged");

        // In review mode a found device waits for approval.
        var system = Path.Combine(_config, "system.yaml");
        await File.WriteAllTextAsync(system, (await File.ReadAllTextAsync(system, Ct)).Replace("addDevices: automatic", "addDevices: review"), Ct);
        await Task.Delay(4000, Ct);
        await using (var db = Npgsql.NpgsqlDataSource.Create(_database))
        await using (var soon = db.CreateCommand("update discovery_queue set last_run = null")) await soon.ExecuteNonQueryAsync(Ct);
        await _network.PlugIn("laptop-01");
        await Eventually(async () => (await Device(b, "127.0.5.3"))?.Attributes.ContainsKey(DiscoveryAttributes.Awaiting) == true, "laptop waiting for approval", 30);
        var laptop = (await Device(b, "127.0.5.3"))!;
        Assert.Equal("unmanaged", laptop.Type);
        (await a.PostAsync($"api/devices/{laptop.Id}/approve", null, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => await Device(b, "127.0.5.3") is { Type: "ping", Connected: true }, "laptop watched after approval");
    }

    [Fact]
    public async Task ADeviceWithoutAKnownAddressIsCompletedLaterInsteadOfAddedTwice()
    {
        var a = _clients[0];
        await Eventually(async () => await Connected(a) == 10, "all devices connected");
        await _network.PlugIn("reader-01");
        await Eventually(async () => (await Now(a)).Devices.Any(d => d.Name.StartsWith("MAC ")), "reader found by hardware address", 30);
        var reader = (await Now(a)).Devices.Single(d => d.Name.StartsWith("MAC "));
        Assert.Equal(("unmanaged", ""), (reader.Type, reader.Address));

        _network.LearnAddress("reader-01");
        (await a.PostAsJsonAsync("api/discovery", new DiscoveryRequest("sw-03"), Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await Now(a)).Devices.SingleOrDefault(d => d.Id == reader.Id) is { Type: "ping", Address: "127.0.5.4", Connected: true }, "same device completed", 40);
        Assert.Single((await Now(a)).Devices, d => d.Address == "127.0.5.4" || d.Name.StartsWith("MAC "));
    }

    [Fact]
    public async Task EditsDiscoveryAndAlertsAreCheckedAppliedEverywhereAndRestrictedByRole()
    {
        var (a, b) = (_clients[0], _clients[1]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await new HttpClient { BaseAddress = new(Urls[0]) }.GetAsync("api/config", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await new HttpClient { BaseAddress = new(Urls[0]) }.GetAsync("internal/live", Ct)).StatusCode);

        (await a.PutAsJsonAsync("api/users/olivia", new UserRequest("olivias-password", Role.Operator, false), NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        using var olivia = new HttpClient { BaseAddress = new(Urls[1]) };
        await SignIn(olivia, "olivia", "olivias-password");
        Assert.Equal(HttpStatusCode.OK, (await olivia.GetAsync("api/config", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await olivia.PostAsJsonAsync("api/discovery", new DiscoveryRequest("sw-01"), Ct)).StatusCode);

        // A page that she makes on one server is there on the other, for her alone.
        var page = new SavedDashboard(Guid.NewGuid(), "Olivias page", "", false, 0, new() { Widgets = [new() { Type = WidgetType.Chart, Metric = "traffic-in", Instances = ["ge1"] }] });
        async Task<List<SavedDashboard>> Pages(HttpClient client) => (await client.GetFromJsonAsync<List<SavedDashboard>>("api/dashboards", NmsJson.Options, Ct))!;
        Assert.Equal(HttpStatusCode.Forbidden, (await olivia.PutAsJsonAsync($"api/dashboards/{page.Id}", page with { Shared = true }, NmsJson.Options, Ct)).StatusCode);
        (await olivia.PutAsJsonAsync($"api/dashboards/{page.Id}", page, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        Assert.Empty(await Pages(a));
        using (var request = new HttpRequestMessage(HttpMethod.Get, Urls[0] + "/api/dashboards") { Headers = { Authorization = olivia.DefaultRequestHeaders.Authorization } })
        {
            var seen = Assert.Single((await (await olivia.SendAsync(request, Ct)).Content.ReadFromJsonAsync<List<SavedDashboard>>(NmsJson.Options, Ct))!);
            Assert.Equal(("Olivias page", "olivia", 1, "ge1"), (seen.Name, seen.Owner, seen.Version, seen.View.Widgets[0].Instances[0]));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"api/dashboards/{page.Id}", Ct)).StatusCode);

        // Device settings: a bad value is refused with a reason, and a good one reaches the other server.
        var bad = await a.PutAsJsonAsync("api/devices/ups-01/settings", new DeviceOverride { Site = "nowhere" }, NmsJson.Options, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Unknown site", await bad.Content.ReadAsStringAsync(Ct));
        (await a.PutAsJsonAsync("api/devices/ups-01/settings", new DeviceOverride { Name = "Renamed UPS" }, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await Now(b)).Devices.Single(d => d.Id == "ups-01").Name == "Renamed UPS", "new name on the other server");

        // Discover refuses a network that is not allowed until an administrator allows it, which then counts on every server.
        (await a.PostAsJsonAsync("api/devices", new DeviceDef { Id = "far", Name = "Far", Address = "203.0.113.9", Type = "auto", Credential = "sim-v2c", Enabled = false }, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        var refused = await a.PostAsJsonAsync("api/discovery", new DiscoveryRequest("far"), Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("203.0.113.9 is not in a network", await refused.Content.ReadAsStringAsync(Ct));
        (await a.PutAsJsonAsync("api/users/erik", new UserRequest("eriks-long-password", Role.Engineer, false), NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        using var erik = new HttpClient { BaseAddress = new(Urls[1]) };
        await SignIn(erik, "erik", "eriks-long-password");
        Assert.Equal(HttpStatusCode.Forbidden, (await erik.PostAsJsonAsync("api/discovery/networks", new AllowedNetwork("203.0.113.0/24"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("api/discovery/networks", new AllowedNetwork("0.0.0.0/0"), Ct)).StatusCode);
        (await a.PostAsJsonAsync("api/discovery/networks", new AllowedNetwork("203.0.113.9/24"), Ct)).EnsureSuccessStatusCode();
        async Task<UiConfig> ConfigOf(HttpClient client) => (await client.GetFromJsonAsync<UiConfig>("api/config", NmsJson.Options, Ct))!;
        await Eventually(async () => (await ConfigOf(b)).AllowedNetworks.SequenceEqual(["127.0.0.0/8", "203.0.113.0/24"]), "network allowed on the other server");
        (await b.DeleteAsync("api/discovery/networks?network=203.0.113.0%2F24", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await b.DeleteAsync("api/discovery/networks?network=127.0.0.0%2F8", Ct)).StatusCode);
        await Eventually(async () => (await ConfigOf(a)).AllowedNetworks.Count == 1, "network removed again");
        (await a.DeleteAsync("api/devices/far", Ct)).EnsureSuccessStatusCode();

        // Discovery from the first switch adds the camera and draws all links.
        (await a.PostAsJsonAsync("api/discovery", new DiscoveryRequest("sw-01"), Ct)).EnsureSuccessStatusCode();
        await Eventually(async () => (await a.GetFromJsonAsync<DiscoveryStatus>("api/discovery", NmsJson.Options, Ct)) is { Running: false }, "discovery finished", 60);
        var status = await a.GetFromJsonAsync<DiscoveryStatus>("api/discovery", NmsJson.Options, Ct);
        Assert.True(status!.Devices.Count == 11, status.Message);
        await Eventually(async () => (await b.GetFromJsonAsync<UiConfig>("api/config", NmsJson.Options, Ct))!.Links.Count == 11, "links on the other server");
        await Eventually(async () => (await Now(b)).Devices.Any(d => d.Address == "127.0.5.1"), "camera on the other server");
        var camera = (await Now(b)).Devices.Single(d => d.Address == "127.0.5.1");
        Assert.Equal(("ping", "sw-04"), (camera.Type, camera.Parent));

        // An alert with two conditions, created in the app.
        var rule = new AlarmRuleDef
        {
            Name = "UPS stressed", Severity = "major", Match = new() { Devices = ["ups-02"] }, Message = "{device}: {values}",
            Conditions = [new() { Metric = "battery-charge", When = Comparison.Below, Value = 90 }, new() { Metric = "load", When = Comparison.Above, Value = 70 }],
        };
        (await a.PutAsJsonAsync("api/alert-rules/ups-stressed", rule, NmsJson.Options, Ct)).EnsureSuccessStatusCode();
        _network.SetValue("ups-02", "1.3.6.1.2.1.33.1.2.4.0", 80);
        await Task.Delay(3000, Ct);
        Assert.Null(await FindAlarm(b, "ups-stressed", "ups-02"));
        _network.SetValue("ups-02", "1.3.6.1.2.1.33.1.4.4.1.5.1", 95);
        await Eventually(async () => (await FindAlarm(b, "ups-stressed", "ups-02"))?.Message == "Station 2 UPS: Battery charge 80%, Load 95%", "two-condition alert");

        // A broken file is reported and does not disturb what is running.
        await File.WriteAllTextAsync(Path.Combine(_config, "broken.yaml"), "devices: [{ id: x, type: nope }]", Ct);
        await Eventually(async () => (await Now(a)).ConfigIssues!.Any(i => i.StartsWith("Error")), "configuration problem reported");
        Assert.True(await Connected(a) >= 10);
    }
}
