using Npgsql;

namespace NetworkMonitor.Server.Storage;

public static class Migrations
{
    // Any fixed number works; it only has to be the same on every server.
    private const long LockId = 7_364_001;

    /// <summary>Brings the schema up to date. Safe to call from several servers at once.</summary>
    public static async Task ApplyAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Execute(connection, $"select pg_advisory_xact_lock({LockId})", ct);
        await Execute(connection,
            "create table if not exists schema_versions (name text primary key, applied_at timestamptz not null default now())", ct);

        var applied = new HashSet<string>();
        await using (var command = new NpgsqlCommand("select name from schema_versions", connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                applied.Add(ShortName(reader.GetString(0)));

        var assembly = typeof(Migrations).Assembly;
        var resources = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).ToDictionary(ShortName);
        var scripts = resources.Keys.Order(StringComparer.Ordinal).ToList();
        if (applied.Except(scripts).FirstOrDefault() is { } unknown)
            throw new InvalidOperationException($"The database was upgraded by a newer version of this server ({unknown}).");

        foreach (var name in scripts.Where(n => !applied.Contains(n)))
        {
            using var stream = new StreamReader(assembly.GetManifestResourceStream(resources[name])!);
            await Execute(connection, await stream.ReadToEndAsync(ct), ct);
            await using var record = new NpgsqlCommand("insert into schema_versions (name) values ($1)", connection)
            {
                Parameters = { new() { Value = name } },
            };
            await record.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static string ShortName(string resource)
    {
        const string folder = ".Migrations.";
        var at = resource.IndexOf(folder, StringComparison.Ordinal);
        return at < 0 ? resource : resource[(at + folder.Length)..];
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
