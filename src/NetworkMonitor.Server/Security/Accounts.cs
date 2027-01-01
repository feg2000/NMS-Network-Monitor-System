using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Security;

/// <summary>Accounts, password checks and sign-in sessions.</summary>
public sealed class Accounts(NpgsqlDataSource db, ServerOptions options, ILogger<Accounts> log)
{
    private const int Iterations = 600_000;
    private const int MaxFailures = 5;
    private const int MinPassword = 12;
    private static readonly TimeSpan SessionLength = TimeSpan.FromHours(12);
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(15);
    private static readonly string DummyHash = Hash("not a real password");

    private sealed record Session(string Name, Role Role, DateTimeOffset ExpiresAt, DateTimeOffset CheckedAt);
    private readonly ConcurrentDictionary<string, Session> _sessions = [];

    public async Task CreateFirstAdminAsync(CancellationToken ct)
    {
        await using var any = db.CreateCommand("select exists (select 1 from users)");
        if (await any.ExecuteScalarAsync(ct) is true) return;
        if (options.AdminPassword is not { } password)
        {
            log.LogWarning("No accounts exist. Set NMS_ADMIN_PASSWORD and restart to create the first one.");
            return;
        }
        if (CheckPassword(password) is { } problem) throw new InvalidOperationException("NMS_ADMIN_PASSWORD: " + problem);
        await using var add = db.CreateCommand("insert into users (name, password_hash, role) values ('admin', $1, 'Admin') on conflict do nothing");
        add.Parameters.Add(new() { Value = Hash(password) });
        await add.ExecuteNonQueryAsync(ct);
        log.LogInformation("Created the first account, 'admin'.");
    }

    private static string? CheckPassword(string password) =>
        password.Length < MinPassword ? $"The password must have at least {MinPassword} characters." : null;

    private static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }

    private static bool Verify(string password, string stored)
    {
        var parts = stored.Split('.');
        var key = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[1]), int.Parse(parts[0]), HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(key, Convert.FromBase64String(parts[2]));
    }

    public async Task<LoginResponse?> LoginAsync(LoginRequest request, string address, CancellationToken ct)
    {
        long id = 0;
        string? stored = null;
        var (role, blocked) = (Role.Viewer, false);
        await using (var find = db.CreateCommand(
            "select id, password_hash, role, disabled or coalesce(locked_until > now(), false) from users where name = $1 and external_id is null"))
        {
            find.Parameters.Add(new() { Value = request.Name });
            await using var r = await find.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                (id, stored, role, blocked) = (r.GetInt64(0), r.GetString(1), Enum.Parse<Role>(r.GetString(2)), r.GetBoolean(3));
        }

        // The same work is done for unknown names, so timing does not reveal which names exist.
        var matches = Verify(request.Password, stored ?? DummyHash);
        var actor = new Actor(request.Name[..Math.Min(request.Name.Length, 100)], address);
        if (stored is null || blocked || !matches)
        {
            if (stored is not null && !blocked)
            {
                await using var fail = db.CreateCommand("""
                    update users set failed_logins = failed_logins + 1,
                        locked_until = case when failed_logins + 1 >= $2 then now() + $3 end where id = $1
                    """);
                fail.Parameters.Add(new() { Value = id });
                fail.Parameters.Add(new() { Value = MaxFailures });
                fail.Parameters.Add(new() { Value = LockTime });
                await fail.ExecuteNonQueryAsync(ct);
            }
            await AuditLog.WriteAsync(db, actor, "login-failed", blocked ? "blocked" : "", ct);
            return null;
        }

        return await StartSessionAsync(id, request.Name, role, company: false, actor, ct);
    }

    /// <summary>
    /// Signs in someone whom the company's sign-in vouches for, and adds the account the first time. It is found
    /// by its permanent id, never by name, so nobody gets into another person's account by having the same name.
    /// </summary>
    public async Task<(LoginResponse? Session, string? Problem)> LoginCompanyAsync(CompanyUser user, string address, CancellationToken ct)
    {
        long id = 0;
        string? name = null;
        var disabled = false;
        await using (var update = db.CreateCommand("update users set role = $2 where external_id = $1 returning id, name, disabled"))
        {
            update.Parameters.Add(new() { Value = user.ExternalId });
            update.Parameters.Add(new() { Value = user.Role.ToString() });
            await using var r = await update.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) (id, name, disabled) = (r.GetInt64(0), r.GetString(1), r.GetBoolean(2));
        }
        foreach (var free in name is null ? new[] { user.Name, $"{user.Name} (company)" } : [])
        {
            await using var add = db.CreateCommand("insert into users (name, role, external_id) values ($1, $2, $3) on conflict do nothing returning id");
            add.Parameters.Add(new() { Value = free });
            add.Parameters.Add(new() { Value = user.Role.ToString() });
            add.Parameters.Add(new() { Value = user.ExternalId });
            if (await add.ExecuteScalarAsync(ct) is not long added) continue;
            (id, name) = (added, free);
            break;
        }
        var actor = new Actor(name ?? user.Name, address);
        if (name is null || disabled)
        {
            await AuditLog.WriteAsync(db, actor, "login-failed", disabled ? "blocked" : "name in use", ct);
            return (null, disabled ? "Your account is blocked." : "Another account already has your name. Ask an administrator.");
        }
        return (await StartSessionAsync(id, name, user.Role, company: true, actor, ct), null);
    }

    private async Task<LoginResponse> StartSessionAsync(long id, string name, Role role, bool company, Actor actor, CancellationToken ct)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expires = DateTimeOffset.UtcNow + SessionLength;
        await using (var batch = db.CreateBatch())
        {
            batch.BatchCommands.Add(new("update users set failed_logins = 0, locked_until = null, last_login = now() where id = $1") { Parameters = { new() { Value = id } } });
            batch.BatchCommands.Add(new("insert into sessions (token_hash, user_id, expires_at) values ($1, $2, $3)")
                { Parameters = { new() { Value = TokenHash(token) }, new() { Value = id }, new() { Value = expires } } });
            batch.BatchCommands.Add(AuditLog.Entry(actor, "login", ""));
            await batch.ExecuteNonQueryAsync(ct);
        }
        return new(token, name, role, expires, company);
    }

    private static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Checks a token. During a database outage, people who are signed in stay signed in.</summary>
    public async Task<(string Name, Role Role)?> CheckAsync(string token, CancellationToken ct)
    {
        var hash = TokenHash(token);
        var key = Convert.ToHexString(hash);
        var now = DateTimeOffset.UtcNow;
        var known = _sessions.GetValueOrDefault(key);
        if (known is not null && now - known.CheckedAt < CacheTime && now < known.ExpiresAt) return (known.Name, known.Role);

        try
        {
            await using var find = db.CreateCommand("""
                select u.name, u.role, s.expires_at from sessions s join users u on u.id = s.user_id
                where s.token_hash = $1 and s.expires_at > now() and not u.disabled
                """);
            find.Parameters.Add(new() { Value = hash });
            await using var r = await find.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                _sessions.TryRemove(key, out _);
                return null;
            }
            known = new(r.GetString(0), Enum.Parse<Role>(r.GetString(1)), r.GetFieldValue<DateTimeOffset>(2), now);
            _sessions[key] = known;
        }
        catch (NpgsqlException) when (known is not null && now < known.ExpiresAt) { }
        return (known!.Name, known.Role);
    }

    public async Task LogoutAsync(string token, CancellationToken ct)
    {
        _sessions.TryRemove(Convert.ToHexString(TokenHash(token)), out _);
        await using var command = db.CreateCommand("delete from sessions where token_hash = $1");
        command.Parameters.Add(new() { Value = TokenHash(token) });
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<UserInfo>> ListAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("select name, role, disabled, external_id is not null, coalesce(locked_until > now(), false), last_login from users order by name");
        await using var r = await command.ExecuteReaderAsync(ct);
        var users = new List<UserInfo>();
        while (await r.ReadAsync(ct)) 
            users.Add(new(r.GetString(0), Enum.Parse<Role>(r.GetString(1)), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5)));
        return users;
    }

    /// <summary>One administrator has to have a password, to get in when the company sign-in does not work.</summary>
    private static async Task<string?> AdminMissing(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var admins = new NpgsqlCommand("select exists (select 1 from users where role = 'Admin' and not disabled and external_id is null)", connection);
        return await admins.ExecuteScalarAsync(ct) is true ? null : "At least one administrator with a password must remain.";
    }

    public async Task<string?> DeleteAsync(string name, Actor actor, CancellationToken ct)
    {
        if (name == actor.Name) return "You cannot delete your own account.";
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // What this person shared stays. What only they could see goes with them.
        await using (var own = new NpgsqlCommand("delete from dashboards where not shared and owner_id = (select id from users where name = $1)", connection) { Parameters = { new() { Value = name } } })
            await own.ExecuteNonQueryAsync(ct);
        await using (var delete = new NpgsqlCommand("delete from users where name = $1", connection) { Parameters = { new() { Value = name } } })
            if (await delete.ExecuteNonQueryAsync(ct) == 0) return "This account does not exist.";
        if (await AdminMissing(connection, ct) is { } missing) return missing;
        await using (var batch = new NpgsqlBatch(connection))
        {
            batch.BatchCommands.Add(AuditLog.Entry(actor, "delete-user", name));
            await batch.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return null;
    }

    /// <summary>Changes the caller's own password and ends their other sessions. Returns a problem, or null.</summary>
    public async Task<string?> ChangePasswordAsync(string token, PasswordChange change, Actor actor, CancellationToken ct)
    {
        if (CheckPassword(change.New) is { } problem) return problem;
        string? stored;
        await using (var find = db.CreateCommand("select password_hash from users where name = $1") )
        {
            find.Parameters.Add(new() { Value = actor.Name });
            stored = await find.ExecuteScalarAsync(ct) as string;
        }
        if (stored is null) return "Your password is managed by the company sign-in.";
        if (!Verify(change.Current, stored)) return "The current password is wrong.";
        await using var batch = db.CreateBatch();
        batch.BatchCommands.Add(new("update users set password_hash = $2 where name = $1") { Parameters = { new() { Value = actor.Name }, new() { Value = Hash(change.New) } } });
        batch.BatchCommands.Add(new("delete from sessions where user_id = (select id from users where name = $1) and token_hash <> $2")
            { Parameters = { new() { Value = actor.Name }, new() { Value = TokenHash(token) } } });
        batch.BatchCommands.Add(AuditLog.Entry(actor, "change-password", ""));
        await batch.ExecuteNonQueryAsync(ct);
        return null;
    }

    /// <summary>Creates or changes an account and signs it out everywhere. Returns a problem, or null.</summary>
    public async Task<string?> SaveAsync(string name, UserRequest request, Actor actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Contains('/')) return "A name of up to 100 characters without / is required.";
        if (request.Password is not null && CheckPassword(request.Password) is { } problem) return problem;

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var save = new NpgsqlCommand(request.Password is null
            ? "update users set role = case when external_id is null then $2 else role end, disabled = $3 where name = $1"
            : """
              insert into users (name, role, disabled, password_hash) values ($1, $2, $3, $4)
              on conflict (name) do update set role = $2, disabled = $3, password_hash = $4, failed_logins = 0, locked_until = null
                  where users.external_id is null
              """, connection))
        {
            save.Parameters.Add(new() { Value = name });
            save.Parameters.Add(new() { Value = request.Role.ToString() });
            save.Parameters.Add(new() { Value = request.Disabled });
            if (request.Password is not null) save.Parameters.Add(new() { Value = Hash(request.Password) });
            if (await save.ExecuteNonQueryAsync(ct) == 0) 
                return request.Password is null ? "A new account needs a password." : "This is a company account, so its password cannot be set here.";
        }
        if (await AdminMissing(connection, ct) is { } missing) return missing;
        await using (var batch = new NpgsqlBatch(connection))
        {
            batch.BatchCommands.Add(new("delete from sessions where user_id = (select id from users where name = $1)") { Parameters = { new() { Value = name } } });
            batch.BatchCommands.Add(AuditLog.Entry(actor, "save-user", $"{name} ({request.Role}{(request.Disabled ? ", disabled" : "")})"));
            await batch.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return null;
    }
}
