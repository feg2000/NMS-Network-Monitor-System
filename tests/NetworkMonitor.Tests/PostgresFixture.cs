using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;
using NetworkMonitor.Server.Storage;
using NetworkMonitor.Tests;
using Xunit;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace NetworkMonitor.Tests;

/// <summary>
/// Gives each test its own empty database. Uses NMS_TEST_DATABASE if set, otherwise starts the
/// portable PostgreSQL from .tools\postgres on a free port.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private string _server = "";
    private string? _data;
    private string? _bin;
    private int _count;

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("NMS_TEST_DATABASE") is { Length: > 0 } configured)
        {
            _server = configured;
            return;
        }

        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props"))) root = Path.GetDirectoryName(root)!;
        _bin = Path.Combine(root, ".tools", "postgres", "bin");
        if (!Directory.Exists(_bin))
            throw new InvalidOperationException("Run tools\\get-postgres.ps1 first, or set NMS_TEST_DATABASE.");

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _data = Path.Combine(Path.GetTempPath(), "nms-test-" + Guid.NewGuid().ToString("N"));
        await Run("initdb", $"-D \"{_data}\" -U postgres -A trust -E UTF8 --no-locale --no-sync");
        await Run("pg_ctl", $"-D \"{_data}\" -w -l \"{_data}.log\" -o \"-p {port} -h 127.0.0.1 -c fsync=off\" start");
        _server = $"Host=127.0.0.1;Port={port};Username=postgres";
    }

    public async Task<NpgsqlDataSource> CreateDatabase()
    {
        var name = $"nms_test_{Environment.ProcessId}_{Interlocked.Increment(ref _count)}";
        await using (var admin = NpgsqlDataSource.Create(_server + ";Database=postgres"))
        await using (var create = admin.CreateCommand($"create database {name}"))
            await create.ExecuteNonQueryAsync();
        var db = NpgsqlDataSource.Create($"{_server};Database={name}");
        await Migrations.ApplyAsync(db, default);
        return db;
    }

    public async ValueTask DisposeAsync()
    {
        if (_data is null) return;
        NpgsqlConnection.ClearAllPools();
        await Run("pg_ctl", $"-D \"{_data}\" -m immediate -w stop");
        Directory.Delete(_data, recursive: true);
        File.Delete(_data + ".log");
    }

    private async Task Run(string tool, string arguments)
    {
        // Output is not redirected: the database server would inherit the pipe and keep it open.
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(_bin!, tool), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
        })!;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} failed with exit code {process.ExitCode}.");
    }
}
