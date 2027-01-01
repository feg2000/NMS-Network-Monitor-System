using System.Text;
using Npgsql;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Server.Storage;

public sealed record NodeInfo(string Id, string Url, string Version, string ConfigHash);

/// <param name="LastSeen">For a stopped server, when it was stopped. Null if that is not known.</param>
public sealed record KnownNode(NodeInfo Info, bool IsLive, bool IsStopped, DateTimeOffset? LastSeen);

/// <summary>
/// Shares device groups between servers through leases in the database. All timing uses the
/// database clock, so server clocks do not have to agree.
/// </summary>
public sealed class ClusterMembership(NpgsqlDataSource db, Func<NodeInfo> describe, ClusterConfig options)
{
    private NodeInfo Self => describe();
    private volatile IReadOnlyDictionary<int, long> _owned = new Dictionary<int, long>();

    /// <summary>Owned shard ids with the epoch of each lease.</summary>
    public IReadOnlyDictionary<int, long> Owned => _owned;
    public IReadOnlyList<NodeInfo> LiveNodes { get; private set; } = [];

    /// <summary>Also the servers that were stopped or that failed.</summary>
    public IReadOnlyList<KnownNode> Known { get; private set; } = [];

    /// <summary>Awaited before shards are handed over, so pending work can be saved first.</summary>
    public Func<IReadOnlyCollection<int>, Task>? Releasing { get; set; }

    public static int ShardOf(string device, int shards)
    {
        // FNV-1a: unlike string.GetHashCode, it gives every server the same answer.
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(device)) hash = (hash ^ b) * 16777619u;
        return (int)(hash % (uint)shards);
    }

    public int ShardOf(string device) => ShardOf(device, options.Shards);
    public bool Owns(string device) => _owned.ContainsKey(ShardOf(device));

    public async Task JoinAsync(CancellationToken ct)
    {
        await using var batch = db.CreateBatch();
        batch.BatchCommands.Add(new("insert into shards (id) select generate_series(0, $1 - 1) on conflict do nothing")
            { Parameters = { new() { Value = options.Shards } } });
        batch.BatchCommands.Add(new("delete from shards where id >= $1") { Parameters = { new() { Value = options.Shards } } });
        batch.BatchCommands.Add(new("update nodes set started_at = now() where id = $1") { Parameters = { new() { Value = Self.Id } } });
        await batch.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Sends a heartbeat, renews leases and moves towards an even share. If the database is
    /// unreachable this throws and ownership is kept: polling goes on, and the epoch check
    /// refuses this server's writes if another one has taken over in the meantime.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        var lease = TimeSpan.FromSeconds(options.LeaseSeconds);

        await using (var heartbeat = Command(connection, """
            insert into nodes (id, url, version, config_hash) values ($1, $2, $3, $4)
            on conflict (id) do update set url = $2, version = $3, config_hash = $4, last_seen = now(), stopped_at = null
            """, Self.Id, Self.Url, Self.Version, Self.ConfigHash))
            await heartbeat.ExecuteNonQueryAsync(ct);

        // Itself counts as live, even if the heartbeat above took longer than the lease. Ages instead of times, because this server's clock may differ.
        var known = new List<KnownNode>();
        await using (var all = Command(connection, """
            select id, url, version, config_hash, last_seen > now() - $1 or id = $2, not isfinite(last_seen),
                extract(epoch from now() - case when isfinite(last_seen) then last_seen else stopped_at end)::float8
            from nodes order by id
            """, lease, Self.Id))
        await using (var reader = await all.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                known.Add(new(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)), reader.GetBoolean(4), reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : DateTimeOffset.UtcNow.AddSeconds(-reader.GetDouble(6))));
        var nodes = known.Where(n => n.IsLive).Select(n => n.Info).ToList();
        (Known, LiveNodes) = (known, nodes);

        var owned = await ReadShards(Command(connection,
            "update shards set expires_at = now() + $2 where owner = $1 returning id, epoch", Self.Id, lease), ct);

        var position = nodes.FindIndex(n => n.Id == Self.Id);
        var target = options.Shards / nodes.Count + (position < options.Shards % nodes.Count ? 1 : 0);

        if (owned.Count > target)
        {
            var extra = owned.Keys.OrderDescending().Take(owned.Count - target).ToArray();
            if (Releasing is not null) await Releasing(extra);
            await using var release = Command(connection,
                "update shards set owner = null, expires_at = '-infinity' where owner = $1 and id = any($2)", Self.Id, extra);
            await release.ExecuteNonQueryAsync(ct);
            foreach (var id in extra) owned.Remove(id);
        }
        else if (owned.Count < target)
        {
            var gained = await ReadShards(Command(connection, """
                update shards set owner = $1, epoch = epoch + 1, expires_at = now() + $2
                where id in (select id from shards where owner is null or expires_at < now()
                             order by id limit $3 for update skip locked)
                returning id, epoch
                """, Self.Id, lease, target - owned.Count), ct);
            foreach (var (id, epoch) in gained) owned[id] = epoch;
        }
        _owned = owned;
    }

    /// <summary>Hands everything over at once, so a planned restart causes no gap.</summary>
    public async Task LeaveAsync(CancellationToken ct)
    {
        if (Releasing is not null) await Releasing([.. _owned.Keys]);
        await using var batch = db.CreateBatch();
        batch.BatchCommands.Add(new("update shards set owner = null, expires_at = '-infinity' where owner = $1")
            { Parameters = { new() { Value = Self.Id } } });
        batch.BatchCommands.Add(new("update nodes set last_seen = '-infinity', stopped_at = now() where id = $1") { Parameters = { new() { Value = Self.Id } } });
        await batch.ExecuteNonQueryAsync(ct);
        _owned = new Dictionary<int, long>();
    }

    /// <summary>Forgets a server that will not come back. Returns why not, or null.</summary>
    public static async Task<Refusal?> RemoveAsync(NpgsqlDataSource db, string id, double leaseSeconds, Actor actor, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var find = Command(connection, "select last_seen > now() - $2 from nodes where id = $1 for update", id, TimeSpan.FromSeconds(leaseSeconds)))
            switch (await find.ExecuteScalarAsync(ct))
            {
                case null: return new(404, "This server is not known.");
                case true: return new(409, "This server is working. Stop it first.");
            }
        await using var batch = new NpgsqlBatch(connection);
        batch.BatchCommands.Add(new("delete from nodes where id = $1") { Parameters = { new() { Value = id } } });
        batch.BatchCommands.Add(AuditLog.Entry(actor, "remove-server", id));
        await batch.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }

    private static async Task<Dictionary<int, long>> ReadShards(NpgsqlCommand command, CancellationToken ct)
    {
        var result = new Dictionary<int, long>();
        await using (command)
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                result[reader.GetInt32(0)] = reader.GetInt64(1);
        return result;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        return command;
    }
}
