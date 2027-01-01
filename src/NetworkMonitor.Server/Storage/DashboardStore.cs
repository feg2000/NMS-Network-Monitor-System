using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Storage;

public sealed record Refusal(int Status, string Message);

/// <summary>Dashboards that people made in the app. Nobody else sees a private one, not even an administrator.</summary>
public sealed class DashboardStore(NpgsqlDataSource db)
{
    public const int MaxPerPerson = 50;
    private static readonly Refusal Gone = new(404, "This dashboard does not exist any more.");

    public async Task<List<SavedDashboard>> ListAsync(string user, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            select d.id, d.name, coalesce(u.name, ''), d.shared, d.version, d.body::text from dashboards d left join users u on u.id = d.owner_id
            where d.shared or u.name = $1 order by lower(d.name), d.id
            """);
        command.Parameters.Add(new() { Value = user });
        await using var r = await command.ExecuteReaderAsync(ct);
        var found = new List<SavedDashboard>();
        while (await r.ReadAsync(ct)) found.Add(Read(r));
        return found;
    }

    private static SavedDashboard Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt32(4), JsonSerializer.Deserialize<ViewDef>(r.GetString(5), NmsJson.Options)!);

    /// <summary>Returns why it was not saved, or null.</summary>
    public async Task<Refusal?> SaveAsync(SavedDashboard wanted, Role role, Actor actor, CancellationToken ct)
    {
        if (wanted.Problem() is { } problem) return new(400, problem);
        if (wanted.Shared && role < Role.Engineer) return new(403, "Only engineers and administrators can show a dashboard to everyone.");

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var old = await FindAsync(connection, wanted.Id, actor.Name, ct);
        if (old is null)
        {
            if (wanted.Version != 0) return Gone;
            await using var count = new NpgsqlCommand("select count(*) from dashboards where owner_id = (select id from users where name = $1)", connection)
                { Parameters = { new() { Value = actor.Name } } };
            if (await count.ExecuteScalarAsync(ct) is >= (long)MaxPerPerson) return new(409, $"You already have {MaxPerPerson} dashboards. Delete one first.");
        }
        else
        {
            if (!old.CanChange(role, actor.Name)) return new(403, "Only engineers and administrators can change a dashboard that everyone sees.");
            if (old.Version != wanted.Version) return new(409, "Someone else changed this dashboard in the meantime, so your change was not saved.");
            if (old.Shared && !wanted.Shared && old.Owner != actor.Name) return new(403, $"Only {(old.Owner.Length > 0 ? old.Owner : "its owner")} can make this dashboard private.");
        }

        await using var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new(old is null
            ? "insert into dashboards (id, owner_id, name, shared, version, body) values ($1, (select id from users where name = $5), $2, $3, 1, $4) on conflict do nothing"
            : "update dashboards set name = $2, shared = $3, body = $4, version = version + 1, updated_at = now() where id = $1")
        {
            Parameters =
            {
                new() { Value = wanted.Id }, new() { Value = wanted.Name.Trim() }, new() { Value = wanted.Shared },
                new() { Value = JsonSerializer.Serialize(new ViewDef { Columns = wanted.View.Columns, Widgets = wanted.View.Widgets }, NmsJson.Options), NpgsqlDbType = NpgsqlDbType.Jsonb },
                new() { Value = actor.Name },
            },
        });
        if (wanted.Shared || old?.Shared == true) batch.BatchCommands.Add(AuditLog.Entry(actor, "save-dashboard", wanted.Name.Trim()));
        await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }

    public async Task<Refusal?> DeleteAsync(Guid id, Role role, Actor actor, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (await FindAsync(connection, id, actor.Name, ct) is not { } old) return Gone;
        if (!old.CanChange(role, actor.Name)) return new(403, "Only engineers and administrators can delete a dashboard that everyone sees.");
        await using var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new("delete from dashboards where id = $1") { Parameters = { new() { Value = id } } });
        if (old.Shared) batch.BatchCommands.Add(AuditLog.Entry(actor, "remove-dashboard", old.Name));
        await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }

    private static async Task<SavedDashboard?> FindAsync(NpgsqlConnection connection, Guid id, string user, CancellationToken ct)
    {
        await using var find = new NpgsqlCommand("""
            select d.id, d.name, coalesce((select u.name from users u where u.id = d.owner_id), '') owner, d.shared, d.version, d.body::text
            from dashboards d where d.id = $1 for update
            """, connection) { Parameters = { new() { Value = id } } };
        await using var r = await find.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && Read(r) is var found && (found.Shared || found.Owner == user) ? found : null;
    }
}
