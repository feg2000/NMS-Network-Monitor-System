using System.Net;

namespace NetworkMonitor.Server;

/// <summary>Settings of one server, read from environment variables that start with NMS_.</summary>
public sealed record ServerOptions
{
    public required string NodeId { get; init; }

    /// <summary>Address that other servers and desktop apps use to reach this server.</summary>
    public required Uri Url { get; init; }
    public required string Database { get; init; }

    /// <summary>Shared by all servers, which use it to trust each other.</summary>
    public required string ClusterKey { get; init; }
    public string ConfigFolder { get; init; } = "config";
    public int? TrapPort { get; init; }
    public int? LogPort { get; init; }

    /// <summary>Password for the first "admin" account, used only while no accounts exist.</summary>
    public string? AdminPassword { get; init; }

    /// <summary>Token for Prometheus. Without it, only this computer can read /metrics.</summary>
    public string? MetricsToken { get; init; }
    public bool AllowHttp { get; init; }

    public static ServerOptions Read(IConfiguration c)
    {
        string Need(string name) => c[name] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"NMS_{name} is not set.");
        return new()
        {
            NodeId = c["NODE_ID"] ?? Environment.MachineName.ToLowerInvariant(),
            Url = new(Need("URL")),
            Database = Need("DATABASE"),
            ClusterKey = Need("CLUSTER_KEY"),
            ConfigFolder = c["CONFIG"] ?? "config",
            TrapPort = c["TRAP_PORT"] is { } port ? int.Parse(port) : null,
            LogPort = c["LOG_PORT"] is { } logPort ? int.Parse(logPort) : null,
            AdminPassword = c["ADMIN_PASSWORD"],
            MetricsToken = c["METRICS_TOKEN"],
            AllowHttp = c["ALLOW_HTTP"] == "true",
        };
    }

    public void Check()
    {
        if (ClusterKey.Length < 32) throw new InvalidOperationException("NMS_CLUSTER_KEY must have at least 32 characters.");
        var local = Url.IsLoopback || IPAddress.TryParse(Url.Host, out var ip) && IPAddress.IsLoopback(ip);
        if (Url.Scheme != "https" && !local && !AllowHttp)
            throw new InvalidOperationException(
                "NMS_URL must use https, because passwords are sent over it. Set NMS_ALLOW_HTTP=true only behind a TLS proxy.");
    }
}
