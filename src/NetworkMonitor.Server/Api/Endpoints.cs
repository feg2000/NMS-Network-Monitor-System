using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Server.Monitoring;
using NetworkMonitor.Server.Security;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Api;

public static class Endpoints
{
    private const string UserItem = "nms-user", TokenItem = "nms-token", RoleItem = "nms-role";

    /// <summary>Marks the least role that may call an endpoint.</summary>
    private sealed record Requires(Role Role);

    private static TBuilder For<TBuilder>(this TBuilder builder, Role role) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new Requires(role));

    private static Actor Actor(this HttpContext http) =>
        new(http.Items[UserItem] as string ?? "", http.Connection.RemoteIpAddress?.ToString() ?? "");

    private static bool SameSecret(string? given, string expected) => given is not null
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    private static string? Bearer(HttpContext http) =>
        http.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ") ? h[7..] : null;

    /// <summary>Denies by default: an endpoint without a role is reachable only if listed here.</summary>
    public static async Task Authorize(HttpContext http, RequestDelegate next, ServerOptions options, Accounts accounts)
    {
        var path = http.Request.Path;
        var allowed = false;
        if (path.StartsWithSegments("/internal"))
            allowed = SameSecret(http.Request.Headers[MonitoringService.KeyHeader], options.ClusterKey);
        else if (path == "/metrics")
            allowed = options.MetricsToken is { } expected
                ? SameSecret(Bearer(http), expected)
                : IPAddress.IsLoopback(http.Connection.RemoteIpAddress ?? IPAddress.None);
        else if (path.StartsWithSegments("/health") || path == "/api/login" || path == "/api/login/company" || path == "/api/sign-in") allowed = true;
        else if (http.GetEndpoint()?.Metadata.GetMetadata<Requires>() is { } requires && Bearer(http) is { } token
            && await accounts.CheckAsync(token, http.RequestAborted) is { } user)
        {
            if (user.Role < requires.Role)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            http.Items[UserItem] = user.Name;
            http.Items[TokenItem] = token;
            http.Items[RoleItem] = user.Role;
            allowed = true;
        }

        if (allowed) await next(http);
        else http.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    public static void MapApi(this WebApplication app)
    {
        app.MapGet("/health/live", () => "ok");
        app.MapGet("/health/ready", (MonitoringService m) => m is { Ready: true, DatabaseOnline: true } ? Results.Ok("ok") : Results.StatusCode(503));

        app.MapPost("/api/login", async (LoginRequest request, Accounts accounts, HttpContext http) =>
            await accounts.LoginAsync(request, http.Connection.RemoteIpAddress?.ToString() ?? "", http.RequestAborted) is { } session
                ? Results.Json(session, NmsJson.Options)
                : Results.Problem("The name or password is wrong, or the account is locked.", statusCode: 401)).RequireRateLimiting("login");
        app.MapGet("/api/sign-in", async (CompanySignIn company, HttpContext http) =>
            Results.Json(new SignInOptions(await company.InfoAsync(http.RequestAborted)), NmsJson.Options)).RequireRateLimiting("sign-in");
        app.MapPost("/api/login/company", async (CompanyLogin login, CompanySignIn company, Accounts accounts, HttpContext http) =>
        {
            var (user, problem) = await company.CheckAsync(login, http.RequestAborted);
            LoginResponse? session = null;
            if (user is not null) (session, problem) = await accounts.LoginCompanyAsync(user, http.Connection.RemoteIpAddress?.ToString() ?? "", http.RequestAborted);
            return session is not null ? Results.Json(session, NmsJson.Options) : Results.Problem(problem, statusCode: 401);
        }).RequireRateLimiting("login");
        app.MapPost("/api/password", async (PasswordChange change, Accounts accounts, HttpContext http) =>
            await accounts.ChangePasswordAsync((string)http.Items[TokenItem]!, change, http.Actor(), http.RequestAborted) is { } problem
                ? Results.Problem(problem, statusCode: 400) : Results.NoContent()).For(Role.Viewer).RequireRateLimiting("login");
        app.MapPost("/api/logout", (Accounts accounts, HttpContext http) =>
            accounts.LogoutAsync((string)http.Items[TokenItem]!, http.RequestAborted)).For(Role.Viewer);

        app.MapGet("/api/config", (ConfigStore config) => Results.Json(config.Current.ForScreens(), NmsJson.Options)).For(Role.Viewer);
        app.MapPost("/api/live", StreamLive).For(Role.Viewer);

        // Viewers may make their own pages, too. The store decides what each person may see and change.
        app.MapGet("/api/dashboards", async (DashboardStore dashboards, HttpContext http) =>
            Results.Json(await dashboards.ListAsync(http.Actor().Name, http.RequestAborted), NmsJson.Options)).For(Role.Viewer);
        app.MapPut("/api/dashboards/{id:guid}", async (Guid id, SavedDashboard wanted, DashboardStore dashboards, HttpContext http) =>
            Outcome(await dashboards.SaveAsync(wanted with { Id = id }, (Role)http.Items[RoleItem]!, http.Actor(), http.RequestAborted))).For(Role.Viewer);
        app.MapDelete("/api/dashboards/{id:guid}", async (Guid id, DashboardStore dashboards, HttpContext http) =>
            Outcome(await dashboards.DeleteAsync(id, (Role)http.Items[RoleItem]!, http.Actor(), http.RequestAborted))).For(Role.Viewer);

        app.MapGet("/api/history", async (string metric, string devices, double minutes, HistoryStore history, HttpContext http) =>
        {
            var now = DateTimeOffset.UtcNow;
            if (minutes is not (> 0 and <= 60 * 24 * 1000)) return Results.Problem("minutes is out of range.", statusCode: 400);
            return Results.Json(await history.QueryAsync(devices.Split(','), metric, now.AddMinutes(-minutes), now, 400, http.RequestAborted), NmsJson.Options);
        }).For(Role.Viewer);

        app.MapGet("/api/alarms", async (DateTimeOffset? before, int? limit, AlarmStore alarms, HttpContext http) => Results.Json(
            await alarms.HistoryAsync(before ?? DateTimeOffset.UtcNow.AddMinutes(1), Math.Clamp(limit ?? 200, 1, 1000), http.RequestAborted),
            NmsJson.Options)).For(Role.Viewer);
        app.MapPost("/api/events", async (EventQuery query, EventStore events, ConfigStore config, HttpContext http) =>
        {
            if (query.Limit is < 1 or > 1000 || query.Offset is < 0 or > 100_000 || query.From >= query.To)
                return Results.Problem("The period or page is not valid.", statusCode: 400);
            var search = query.Search?.Trim() ?? "";
            var devices = search.Length == 0 ? [] : config.Current.Config.Devices
                .Where(d => d.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || d.Id.Contains(search, StringComparison.OrdinalIgnoreCase)).Select(d => d.Id).ToList();
            return Results.Json(await events.QueryAsync(query, devices, http.RequestAborted), NmsJson.Options);
        }).For(Role.Viewer);

        app.MapPost("/api/alarms/{id:guid}/acknowledge", async (Guid id, AlarmStore alarms, NpgsqlDataSource db, HttpContext http) =>
        {
            var actor = http.Actor();
            if (await alarms.AcknowledgeAsync(id, actor.Name, http.RequestAborted) is not { } alarm)
                return Results.Problem("This alarm was already acknowledged.", statusCode: 409);
            await AuditLog.WriteAsync(db, actor, "acknowledge", $"{alarm.Key} {alarm.Message}", http.RequestAborted);
            return Results.NoContent();
        }).For(Role.Operator);

        app.MapPost("/api/alarms/acknowledge", async (AcknowledgeRequest request, AlarmStore alarms, NpgsqlDataSource db, HttpContext http) =>
        {
            if (request.Alarms.Count > 1000) return Results.Problem("At most 1000 alarms at once.", statusCode: 400);

            // A colleague may have been faster with some of them, which is no problem.
            foreach (var id in request.Alarms.Distinct())
                if (await alarms.AcknowledgeAsync(id, http.Actor().Name, http.RequestAborted) is { } alarm)
                    await AuditLog.WriteAsync(db, http.Actor(), "acknowledge", $"{alarm.Key} {alarm.Message}", http.RequestAborted);
            return Results.NoContent();
        }).For(Role.Operator);

        app.MapGet("/api/devices/{id}/settings", (string id, ConfigStore config) =>
        {
            if (!config.Current.Devices.TryGetValue(id, out var d)) return Results.NotFound();
            return Results.Json(new DeviceSettings(new()
            {
                Name = d.Name, Type = d.Type, Site = d.Site, Address = d.Address, Port = d.Port, Credential = d.Credential,
                IntervalSeconds = d.IntervalSeconds, Enabled = d.Enabled, SettingsUrl = d.SettingsUrl, Tags = d.Tags,
            }, FromFile: !config.Current.Managed.Devices.ContainsKey(id)), NmsJson.Options);
        }).For(Role.Viewer);

        app.MapPut("/api/devices/{id}/settings", (string id, DeviceOverride values, ConfigStore config, HttpContext http) =>
            config.Current.Config.BaseDevices.TryGetValue(id, out var original)
                ? Save(config, http, "device-settings", id, new ConfigChange(ConfigStore.DeviceSettingsKind, id, ManagedConfig.Difference(original, values)))
                : Task.FromResult(Results.NotFound())).For(Role.Engineer);

        app.MapPost("/api/devices", (DeviceDef device, ConfigStore config, HttpContext http) =>
        {
            device.Repeat = null;
            return config.Current.Devices.ContainsKey(device.Id)
                ? Task.FromResult(Results.Problem("A device with this id already exists.", statusCode: 409))
                : Save(config, http, "add-device", device.Id, new ConfigChange(ConfigStore.DeviceKind, device.Id, device));
        }).For(Role.Engineer);

        app.MapDelete("/api/devices/{id}", (string id, ConfigStore config, HttpContext http) =>
        {
            var current = config.Current;
            if (!current.Managed.Devices.ContainsKey(id))
                return Task.FromResult(Results.Problem("This device is defined in a configuration file, so remove it there.", statusCode: 409));
            var changes = new List<ConfigChange> { new(ConfigStore.DeviceKind, id, null), new(ConfigStore.DeviceSettingsKind, id, null) };

            // Devices below it move up one level instead of pointing at something that is gone.
            foreach (var child in current.Managed.Devices.Values.Where(d => d.Parent == id))
            {
                child.Parent = current.Managed.Devices[id].Parent;
                changes.Add(new(ConfigStore.DeviceKind, child.Id, child));
            }
            return Save(config, http, "remove-device", id, [.. changes]);
        }).For(Role.Engineer);

        app.MapPost("/api/alert-rules/test", async (AlertTestRequest request, AlertTester tester, ConfigStore config, LiveState live, HttpContext http) =>
        {
            var rule = request.Rule;
            rule.Id = "test-" + Guid.NewGuid().ToString("N");
            if (config.Check(rule) is { Count: > 0 } problems) return Outcome(problems);
            return Results.Json(await tester.RunAsync(rule, request.Days, config.Current, id => live.Find(id)?.Type, http.RequestAborted), NmsJson.Options);
        }).For(Role.Engineer).RequireRateLimiting("test");

        app.MapPost("/api/pattern-rules/test", async (PatternTestRequest request, AlertTester tester, ConfigStore config, HttpContext http) =>
        {
            request.Rule.Id = "test-" + Guid.NewGuid().ToString("N");
            if (config.Check(request.Rule) is { Count: > 0 } problems) return Outcome(problems);
            return Results.Json(await tester.RunAsync(request.Rule, request.Days, config.Current, http.RequestAborted), NmsJson.Options);
        }).For(Role.Engineer).RequireRateLimiting("test");
        app.MapPut("/api/pattern-rules/{id}", (string id, PatternRuleDef rule, ConfigStore config, HttpContext http) =>
        {
            var current = config.Current;
            if (current.Config.PatternRules.Any(r => r.Id == id) && !current.Managed.PatternRules.ContainsKey(id))
                return Task.FromResult(Results.Problem("This alert is defined in a configuration file, so change it there.", statusCode: 409));
            rule.Id = id;
            return Save(config, http, "pattern-rule", id, new ConfigChange(ConfigStore.PatternRuleKind, id, rule));
        }).For(Role.Engineer);
        app.MapDelete("/api/pattern-rules/{id}", (string id, ConfigStore config, HttpContext http) =>
            Save(config, http, "remove-pattern-rule", id, new ConfigChange(ConfigStore.PatternRuleKind, id, null))).For(Role.Engineer);

        app.MapPut("/api/trap-rules/{id}", (string id, TrapRuleDef rule, ConfigStore config, HttpContext http) =>
        {
            var current = config.Current;
            if (current.Config.TrapRules.Any(r => r.Id == id) && !current.Managed.TrapRules.ContainsKey(id))
                return Task.FromResult(Results.Problem("This rule is defined in a configuration file, so change it there.", statusCode: 409));
            rule.Id = id;
            return Save(config, http, "trap-rule", id, new ConfigChange(ConfigStore.TrapRuleKind, id, rule));
        }).For(Role.Engineer);
        app.MapDelete("/api/trap-rules/{id}", (string id, ConfigStore config, HttpContext http) =>
            Save(config, http, "remove-trap-rule", id, new ConfigChange(ConfigStore.TrapRuleKind, id, null))).For(Role.Engineer);

        app.MapPut("/api/alert-rules/{id}", (string id, AlarmRuleDef rule, ConfigStore config, HttpContext http) =>
        {
            var current = config.Current;
            if (current.Config.AlarmRules.Any(r => r.Id == id) && !current.Managed.AlarmRules.ContainsKey(id))
                return Task.FromResult(Results.Problem("This rule is defined in a configuration file, so change it there.", statusCode: 409));
            rule.Id = id;
            return Save(config, http, "alert-rule", id, new ConfigChange(ConfigStore.AlertRuleKind, id, rule));
        }).For(Role.Engineer);
        app.MapDelete("/api/alert-rules/{id}", (string id, ConfigStore config, HttpContext http) =>
            Save(config, http, "remove-alert-rule", id, new ConfigChange(ConfigStore.AlertRuleKind, id, null))).For(Role.Engineer);

        app.MapPost("/api/devices/{id}/approve", (string id, ConfigStore config, HttpContext http) =>
        {
            if (!config.Current.Managed.Devices.TryGetValue(id, out var saved) || !saved.Attributes.TryGetValue(DiscoveryAttributes.Awaiting, out var type))
                return Task.FromResult(Results.Problem("This device is not waiting for approval.", statusCode: 409));
            var device = JsonSerializer.Deserialize<DeviceDef>(JsonSerializer.Serialize(saved, NmsJson.Options), NmsJson.Options)!;
            device.Type = type;
            device.Attributes.Remove(DiscoveryAttributes.Awaiting);
            return Save(config, http, "approve-device", id, new ConfigChange(ConfigStore.DeviceKind, id, device));
        }).For(Role.Engineer);

        app.MapGet("/api/discovery", async (DiscoveryRunner discovery, HttpContext http) =>
            Results.Json(await discovery.GetStatusAsync(http.RequestAborted), NmsJson.Options)).For(Role.Viewer);
        app.MapPost("/api/discovery", async (DiscoveryRequest request, DiscoveryRunner discovery, NpgsqlDataSource db, HttpContext http) =>
        {
            if (discovery.Start(request.Device, http.Actor()) is { } problem) return Results.Problem(problem, statusCode: 409);
            await AuditLog.WriteAsync(db, http.Actor(), "start-discovery", request.Device, http.RequestAborted);
            return Results.Accepted();
        }).For(Role.Engineer);
        app.MapPost("/api/discovery/add", async (List<string> keys, DiscoveryRunner discovery, HttpContext http) =>
            Outcome(await discovery.AddChosenAsync(keys, http.Actor(), http.RequestAborted))).For(Role.Engineer);

        // This list limits where the SNMP logins are sent, so only administrators change it.
        app.MapPost("/api/discovery/networks", (AllowedNetwork request, ConfigStore config, HttpContext http) =>
        {
            if (NetworkRanges.Problem(request.Network) is { } problem) return Task.FromResult(Results.Problem(problem, statusCode: 400));
            var network = NetworkRanges.Normalise(request.Network)!;
            return Save(config, http, "allow-network", network, new ConfigChange(ConfigStore.NetworkKind, network, new AllowedNetwork(network)));
        }).For(Role.Admin);
        app.MapDelete("/api/discovery/networks", (string network, ConfigStore config, HttpContext http) =>
            config.Current.Managed.AllowedNetworks.ContainsKey(network)
                ? Save(config, http, "remove-network", network, new ConfigChange(ConfigStore.NetworkKind, network, null))
                : Task.FromResult(Results.Problem("This network is allowed in a configuration file, so remove it there.", statusCode: 409))).For(Role.Admin);

        app.MapDelete("/api/servers/{id}", async (string id, ConfigStore config, NpgsqlDataSource db, HttpContext http) =>
            Outcome(await ClusterMembership.RemoveAsync(db, id, config.Current.System.Cluster.LeaseSeconds, http.Actor(), http.RequestAborted))).For(Role.Admin);

        app.MapGet("/api/users", async (Accounts accounts, HttpContext http) =>
            Results.Json(await accounts.ListAsync(http.RequestAborted), NmsJson.Options)).For(Role.Admin);
        app.MapPut("/api/users/{name}", async (string name, UserRequest request, Accounts accounts, HttpContext http) =>
            await accounts.SaveAsync(name, request, http.Actor(), http.RequestAborted) is { } problem
                ? Results.Problem(problem, statusCode: 400) : Results.NoContent()).For(Role.Admin);
        app.MapDelete("/api/users/{name}", async (string name, Accounts accounts, HttpContext http) =>
            await accounts.DeleteAsync(name, http.Actor(), http.RequestAborted) is { } problem
                ? Results.Problem(problem, statusCode: 400) : Results.NoContent()).For(Role.Admin);

        app.MapGet("/internal/live", StreamPeer);
        app.MapPost("/internal/messages", (List<DeviceMessage> messages, MonitoringService m) => messages.Select(m.Take).ToList());
        app.MapGet("/metrics", Metrics);
    }

    private static async Task<IResult> Save(ConfigStore config, HttpContext http, string action, string target, params ConfigChange[] changes) =>
        Outcome(await config.SaveAsync(changes, http.Actor(), action, target, http.RequestAborted));

    private static IResult Outcome(List<string> problems) =>
        problems.Count == 0 ? Results.NoContent() : Results.Problem(string.Join('\n', problems), statusCode: 400);

    private static IResult Outcome(Refusal? refusal) =>
        refusal is null ? Results.NoContent() : Results.Problem(refusal.Message, statusCode: refusal.Status);

    private static async Task Stream(HttpContext http, IHostApplicationLifetime lifetime, Func<bool, Task<LiveUpdate?>> next)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        http.Response.ContentType = "application/x-ndjson";
        var full = true;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                if (await next(full) is not { } update) return;
                full = false;
                await JsonSerializer.SerializeAsync(http.Response.Body, update, NmsJson.Options, stop.Token);
                await http.Response.Body.WriteAsync("\n"u8.ToArray(), stop.Token);
                await http.Response.Body.FlushAsync(stop.Token);
            } while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    private static async Task StreamLive(HttpContext http, WatchRequest watch, LiveState live, ConfigStore config,
        MonitoringService monitoring, Accounts accounts, ServerOptions options, IHostApplicationLifetime lifetime)
    {
        var cursor = new LiveState.Cursor();
        var token = (string)http.Items[TokenItem]!;
        await Stream(http, lifetime, async full =>
        {
            // A signed-out or disabled user must not keep receiving data on an open stream.
            if (await accounts.CheckAsync(token, http.RequestAborted) is null) return null;
            var (devices, removed, alarms) = live.Changes(cursor, watch);
            return new()
            {
                Node = options.NodeId, Time = DateTimeOffset.UtcNow, Full = full, DatabaseOnline = monitoring.DatabaseOnline,
                ConfigVersion = config.Current.Version, ConfigIssues = config.Issues, Nodes = monitoring.Nodes(),
                Devices = devices, Removed = removed, Alarms = alarms,
            };
        });
    }

    private static Task StreamPeer(HttpContext http, LiveState live, ConfigStore config, MonitoringService monitoring,
        ServerOptions options, IHostApplicationLifetime lifetime)
    {
        var cursor = new LiveState.Cursor();
        return Stream(http, lifetime, full =>
        {
            var (devices, alarms) = live.OwnChanges(cursor, options.NodeId);
            return Task.FromResult<LiveUpdate?>(new()
            {
                Node = options.NodeId, Time = DateTimeOffset.UtcNow, Full = full, DatabaseOnline = monitoring.DatabaseOnline,
                ConfigVersion = config.Current.Version, Devices = devices, Alarms = alarms, Traps = live.OwnTraps(),
            });
        });
    }

    private static IResult Metrics(LiveState live, MonitoringService m, ServerOptions options, AlarmSaver saver, TrapReceiver traps, LogReceiver deviceLogs)
    {
        Dictionary<string, string> node = new() { ["node"] = options.NodeId };
        List<MetricSample> samples =
        [
            new("nms_database_online", node, m.DatabaseOnline ? 1 : 0),
            new("nms_owned_devices", node, m.OwnedDevices),
            new("nms_polls", node, m.Polls),
            new("nms_readings_stored", node, m.Buffer.Written),
            new("nms_readings_waiting", node, m.Buffer.Waiting),
            new("nms_alarm_changes_waiting", node, saver.Waiting),
            new("nms_traps_accepted", node, traps.Accepted),
            new("nms_traps_rejected", node, traps.Rejected),
            new("nms_logs_accepted", node, deviceLogs.Accepted),
            new("nms_logs_rejected", node, deviceLogs.Rejected),
        ];
        foreach (var d in live.All)
        {
            var labels = new Dictionary<string, string> { ["device"] = d.Id, ["name"] = d.Name, ["site"] = d.Site ?? "", ["type"] = d.Type ?? "" };
            if (d.Connected is { } up) samples.Add(new("nms_device_reachable", labels, up ? 1 : 0));
            if (d.Connected == true)
                samples.AddRange(d.Values.Select(v => new MetricSample("nms_reading",
                    new(labels) { ["metric"] = v.Metric, ["instance_name"] = v.Instance }, v.Value)));
        }
        return Results.Text(OpenMetricsText.Write(samples), OpenMetricsText.ContentType);
    }
}
