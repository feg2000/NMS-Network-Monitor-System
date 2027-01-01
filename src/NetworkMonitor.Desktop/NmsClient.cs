using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop;

public sealed record DesktopSettings
{
    public List<string> Servers { get; init; } = ["http://127.0.0.1:5080"];
    public string UserName { get; init; } = "";
    public string StartView { get; init; } = "";
    public bool FullScreen { get; init; }

    public static DesktopSettings Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "desktop.json");
        return File.Exists(file) ? JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(file), NmsJson.Options)! : new();
    }
}

public sealed class ApiException(string message) : Exception(message);

/// <summary>What the screens need from a server. Tests replace it with fixed data.</summary>
public interface INmsClient
{
    Task<UiConfig> GetConfigAsync();
    Task<List<HistorySeriesView>> GetHistoryAsync(string metric, IEnumerable<string> devices, double minutes);
    Task AcknowledgeAsync(Guid alarm);
    Task AcknowledgeAsync(List<Guid> alarms);
    Task<DeviceSettings> GetSettingsAsync(string device);
    Task SaveSettingsAsync(string device, DeviceOverride values);
    Task AddDeviceAsync(DeviceDef device);
    Task RemoveDeviceAsync(string device);
    Task ApproveDeviceAsync(string device);
    Task SaveRuleAsync(AlarmRuleDef rule);
    Task DeleteRuleAsync(string rule);
    Task<AlertTestResult> TestRuleAsync(AlarmRuleDef rule, double days);
    Task SaveTrapRuleAsync(TrapRuleDef rule);
    Task DeleteTrapRuleAsync(string rule);
    Task<EventPage> GetEventsAsync(EventQuery query);
    Task<AlertTestResult> TestPatternAsync(PatternRuleDef rule, double days);
    Task SavePatternAsync(PatternRuleDef rule);
    Task DeletePatternAsync(string rule);
    Task StartDiscoveryAsync(string device);
    Task<DiscoveryStatus> GetDiscoveryAsync();
    Task AddDiscoveredAsync(List<string> keys);
    Task AllowNetworkAsync(string network);
    Task RemoveNetworkAsync(string network);
    Task<List<UserInfo>> GetUsersAsync();
    Task SaveUserAsync(string name, UserRequest user);
    Task DeleteUserAsync(string name);
    Task ChangePasswordAsync(PasswordChange change);
    Task<List<SavedDashboard>> GetDashboardsAsync();
    Task SaveDashboardAsync(SavedDashboard dashboard);
    Task DeleteDashboardAsync(Guid dashboard);
    Task RemoveServerAsync(string server);
}

public sealed record HistoryPointView(DateTimeOffset Time, double Min, double Avg, double Max);
public sealed record HistorySeriesView(string Device, string Metric, string Instance, List<HistoryPointView> Points);

/// <summary>Talks to whichever server is reachable. A sign-in is valid on all of them.</summary>
public sealed class NmsClient : INmsClient
{
    private readonly List<Uri> _servers;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(70) };
    private readonly HttpClient _stream = new() { Timeout = Timeout.InfiniteTimeSpan };
    private int _current;

    // A discovery's progress is known only to the server that runs it.
    private Uri? _discoveryServer;

    public NmsClient(IEnumerable<string> servers) => _servers = [.. servers.Select(s => new Uri(s.TrimEnd('/') + "/"))];

    public LoginResponse? Session { get; private set; }
    public Uri Server => _servers[_current];

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, Uri? only = null)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < (only is null ? _servers.Count : 1); attempt++)
        {
            var index = (_current + attempt) % _servers.Count;
            using var request = new HttpRequestMessage(method, new Uri(only ?? _servers[index], path));
            if (Session is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Session.Token);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: NmsJson.Options);
            HttpResponseMessage response;
            try { response = await _http.SendAsync(request); }
            catch (HttpRequestException ex)
            {
                // Only a failed connection is safe to repeat elsewhere: nothing was sent yet.
                last = ex;
                if (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError) continue;
                throw new ApiException($"The connection to {request.RequestUri!.Host} was lost.");
            }
            catch (TaskCanceledException) { throw new ApiException("The server did not answer in time."); }

            if (only is null) _current = index;
            if (response.IsSuccessStatusCode) return response;
            throw new ApiException(await Reason(response));
        }
        throw new ApiException($"No server can be reached. {last?.Message}");
    }

    private static async Task<string> Reason(HttpResponseMessage response)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (problem.TryGetProperty("detail", out var detail) && detail.GetString() is { } text) return text;
        }
        catch (JsonException) { }
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Please sign in again.",
            HttpStatusCode.Forbidden => "Your account is not allowed to do this.",
            HttpStatusCode.TooManyRequests => "Too many attempts. Wait a minute and try again.",
            var other => $"The server reported an error ({(int)other}).",
        };
    }

    private async Task<T> Get<T>(string path, Uri? only = null)
    {
        using var response = await Send(HttpMethod.Get, path, null, only);
        return (await response.Content.ReadFromJsonAsync<T>(NmsJson.Options))!;
    }

    private async Task<T> Post<T>(string path, object body)
    {
        using var response = await Send(HttpMethod.Post, path, body);
        return (await response.Content.ReadFromJsonAsync<T>(NmsJson.Options))!;
    }

    private async Task Do(HttpMethod method, string path, object? body = null, Uri? only = null) =>
        (await Send(method, path, body, only)).Dispose();

    public async Task LoginAsync(string name, string password)
    {
        Session = null;
        using var response = await Send(HttpMethod.Post, "api/login", new LoginRequest(name, password));
        Session = await response.Content.ReadFromJsonAsync<LoginResponse>(NmsJson.Options);
    }

    public Task<SignInOptions> GetSignInAsync() => Get<SignInOptions>("api/sign-in");
    public async Task LoginCompanyAsync(CompanyLogin login)
    {
        Session = null;
        Session = await Post<LoginResponse>("api/login/company", login);
    }

    public Task<List<UserInfo>> GetUsersAsync() => Get<List<UserInfo>>("api/users");
    public Task SaveUserAsync(string name, UserRequest user) => Do(HttpMethod.Put, $"api/users/{Uri.EscapeDataString(name)}", user);
    public Task DeleteUserAsync(string name) => Do(HttpMethod.Delete, $"api/users/{Uri.EscapeDataString(name)}");
    public Task ChangePasswordAsync(PasswordChange change) => Do(HttpMethod.Post, "api/password", change);

    public Task<List<SavedDashboard>> GetDashboardsAsync() => Get<List<SavedDashboard>>("api/dashboards");
    public Task SaveDashboardAsync(SavedDashboard dashboard) => Do(HttpMethod.Put, $"api/dashboards/{dashboard.Id}", dashboard);
    public Task DeleteDashboardAsync(Guid dashboard) => Do(HttpMethod.Delete, $"api/dashboards/{dashboard}");

    public Task RemoveServerAsync(string server) => Do(HttpMethod.Delete, $"api/servers/{Uri.EscapeDataString(server)}");

    public Task<UiConfig> GetConfigAsync() => Get<UiConfig>("api/config");
    public Task<List<HistorySeriesView>> GetHistoryAsync(string metric, IEnumerable<string> devices, double minutes) =>
        Get<List<HistorySeriesView>>(FormattableString.Invariant(
            $"api/history?metric={Uri.EscapeDataString(metric)}&minutes={minutes}&devices={Uri.EscapeDataString(string.Join(',', devices))}"));
    public Task AcknowledgeAsync(List<Guid> alarms) => Do(HttpMethod.Post, "api/alarms/acknowledge", new AcknowledgeRequest(alarms));
    public Task AcknowledgeAsync(Guid alarm) => Do(HttpMethod.Post, $"api/alarms/{alarm}/acknowledge");
    public Task<DeviceSettings> GetSettingsAsync(string device) => Get<DeviceSettings>($"api/devices/{Uri.EscapeDataString(device)}/settings");
    public Task SaveSettingsAsync(string device, DeviceOverride values) => Do(HttpMethod.Put, $"api/devices/{Uri.EscapeDataString(device)}/settings", values);
    public Task AddDeviceAsync(DeviceDef device) => Do(HttpMethod.Post, "api/devices", device);
    public Task RemoveDeviceAsync(string device) => Do(HttpMethod.Delete, $"api/devices/{Uri.EscapeDataString(device)}");
    public Task ApproveDeviceAsync(string device) => Do(HttpMethod.Post, $"api/devices/{Uri.EscapeDataString(device)}/approve");
    public Task SaveRuleAsync(AlarmRuleDef rule) => Do(HttpMethod.Put, $"api/alert-rules/{Uri.EscapeDataString(rule.Id)}", rule);
    public Task DeleteRuleAsync(string rule) => Do(HttpMethod.Delete, $"api/alert-rules/{Uri.EscapeDataString(rule)}");

    public Task<AlertTestResult> TestRuleAsync(AlarmRuleDef rule, double days) => Post<AlertTestResult>("api/alert-rules/test", new AlertTestRequest(rule, days));
    public Task SaveTrapRuleAsync(TrapRuleDef rule) => Do(HttpMethod.Put, $"api/trap-rules/{Uri.EscapeDataString(rule.Id)}", rule);
    public Task DeleteTrapRuleAsync(string rule) => Do(HttpMethod.Delete, $"api/trap-rules/{Uri.EscapeDataString(rule)}");
    public Task<AlertTestResult> TestPatternAsync(PatternRuleDef rule, double days) => Post<AlertTestResult>("api/pattern-rules/test", new PatternTestRequest(rule, days));
    public Task SavePatternAsync(PatternRuleDef rule) => Do(HttpMethod.Put, $"api/pattern-rules/{Uri.EscapeDataString(rule.Id)}", rule);
    public Task DeletePatternAsync(string rule) => Do(HttpMethod.Delete, $"api/pattern-rules/{Uri.EscapeDataString(rule)}");
    public Task<EventPage> GetEventsAsync(EventQuery query) => Post<EventPage>("api/events", query);

    public async Task StartDiscoveryAsync(string device)
    {
        await Do(HttpMethod.Post, "api/discovery", new DiscoveryRequest(device));
        _discoveryServer = Server;
    }

    public Task AllowNetworkAsync(string network) => Do(HttpMethod.Post, "api/discovery/networks", new AllowedNetwork(network));
    public Task RemoveNetworkAsync(string network) => Do(HttpMethod.Delete, $"api/discovery/networks?network={Uri.EscapeDataString(network)}");
    public Task<DiscoveryStatus> GetDiscoveryAsync() => Get<DiscoveryStatus>("api/discovery", _discoveryServer);
    public Task AddDiscoveredAsync(List<string> keys) => Do(HttpMethod.Post, "api/discovery/add", keys, _discoveryServer);

    /// <summary>Reads live updates from one server until the link breaks, then the caller tries again.</summary>
    public async Task FollowAsync(WatchRequest watch, Action<LiveUpdate> received, CancellationToken ct)
    {
        var index = _current;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_servers[index], "api/live"))
            {
                Content = JsonContent.Create(watch, options: NmsJson.Options),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Session!.Token);
            using var response = await _stream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new ApiException("Your session has ended. Please sign in again.");
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            while (await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct) is { } line)
                received(JsonSerializer.Deserialize<LiveUpdate>(line, NmsJson.Options)!);
        }
        catch (Exception ex) when (ex is not ApiException && !ct.IsCancellationRequested) { }
        if (!ct.IsCancellationRequested) _current = (index + 1) % _servers.Count;
    }
}
