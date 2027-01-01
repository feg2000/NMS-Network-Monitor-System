using System.Globalization;
using System.Threading.RateLimiting;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Server.Api;
using NetworkMonitor.Server.Monitoring;
using NetworkMonitor.Server.Security;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server;

public static class ServerApp
{
    /// <summary>Prepares the database and configuration and returns a server that is ready to run.</summary>
    public static async Task<WebApplication> CreateAsync(ServerOptions options, string[] args, CancellationToken ct = default)
    {
        options.Check();

        // Logs, database names and messages must not depend on the regional settings of the server.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        if (builder.Configuration["urls"] is null && builder.Configuration.GetSection("Kestrel:Endpoints").Value is null
            && !builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            builder.WebHost.UseUrls(options.Url.GetLeftPart(UriPartial.Authority));
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 1 << 20);
        builder.Host.UseWindowsService().UseSystemd();

        var database = new NpgsqlDataSourceBuilder(options.Database);
        database.ConnectionStringBuilder.ApplicationName = $"nms {options.NodeId}";
        database.ConnectionStringBuilder.Timeout = 5;
        database.ConnectionStringBuilder.KeepAlive = 10;

        var services = builder.Services;
        services.AddSingleton(options).AddSingleton(database.Build());
        services.AddSingleton<EventLog>().AddSingleton<EventStore>().AddSingleton<AlertTester>();
        services.AddSingleton<ConfigStore>().AddSingleton<AlarmStore>().AddSingleton<HistoryStore>().AddSingleton<DashboardStore>();
        services.AddSingleton<LiveState>().AddSingleton<AlarmSaver>().AddSingleton<Notifier>().AddSingleton<TrapReceiver>().AddSingleton<LogReceiver>();
        services.AddSingleton<DiscoveryRunner>().AddSingleton<Accounts>().AddSingleton<CompanySignIn>().AddSingleton<MonitoringService>();
        services.AddHostedService(p => p.GetRequiredService<MonitoringService>());
        services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(30));
        services.ConfigureHttpJsonOptions(o => NmsJson.Configure(o.SerializerOptions));
        services.AddProblemDetails();
        services.AddHttpClient("webhook", c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient("device", c => c.MaxResponseContentBufferSize = 4 << 20)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        services.AddHttpClient("peer");
        services.AddHttpClient("company", c => { c.Timeout = TimeSpan.FromSeconds(15); c.MaxResponseContentBufferSize = 4 << 20; });
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // A test reads a lot of history, so only a few run at the same time.
            o.AddPolicy("test", _ => RateLimitPartition.GetConcurrencyLimiter("test", _ => new() { PermitLimit = 2, QueueLimit = 10 }));
            o.AddPolicy("sign-in", http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "", _ => new() { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("login", http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "", _ => new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
        });
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning).AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var app = builder.Build();
        var log = app.Services.GetRequiredService<ILogger<MonitoringService>>();
        var db = app.Services.GetRequiredService<NpgsqlDataSource>();
        for (var reported = false; ; reported = true)
        {
            try
            {
                await Migrations.ApplyAsync(db, ct);
                break;
            }
            catch (NpgsqlException ex) when (ex is not PostgresException { IsTransient: false })
            {
                if (!reported) log.LogWarning("Waiting for the database: {Reason}", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
        await app.Services.GetRequiredService<ConfigStore>().StartAsync(ct);
        await app.Services.GetRequiredService<Accounts>().CreateFirstAdminAsync(ct);

        app.UseExceptionHandler();
        app.UseRouting();
        app.Use((http, next) => Endpoints.Authorize(http, next, options, http.RequestServices.GetRequiredService<Accounts>()));
        app.UseRateLimiter();
        app.MapApi();
        return app;
    }
}
