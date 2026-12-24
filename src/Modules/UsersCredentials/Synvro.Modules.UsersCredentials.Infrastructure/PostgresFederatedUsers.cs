using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Module 004's part of sign-in with a provider, inside the caller's unit of work (row-level security applies).</summary>
public sealed class PostgresFederatedUsers(IDbSession session, TimeProvider time) : IFederatedUsers
{
    public async Task<bool> CanSignInAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM users.users WHERE organization_id = @o AND id = @u AND status = 'Active' AND (locked_until IS NULL OR locked_until <= @now))");
        cmd.Parameters.AddWithValue("o", organizationId);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> HasPasswordAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        // '!' is what an emptied credential holds (FR-USR-009): it matches no password.
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM users.password_credentials WHERE organization_id = @o AND user_id = @u AND hash <> '!')");
        cmd.Parameters.AddWithValue("o", organizationId);
        cmd.Parameters.AddWithValue("u", userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> SetAttributesAsync(Guid organizationId, Guid userId, IReadOnlyDictionary<string, System.Text.Json.JsonElement> attributes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        if (attributes.Count == 0)
        {
            return true;
        }

        Dictionary<string, System.Text.Json.JsonElement> held;
        await using (var read = Command("SELECT attributes_jsonb::text FROM users.users WHERE organization_id = @o AND id = @u FOR UPDATE"))
        {
            read.Parameters.AddWithValue("o", organizationId);
            read.Parameters.AddWithValue("u", userId);
            if (await read.ExecuteScalarAsync(cancellationToken) is not string json)
            {
                return false;
            }

            held = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(json) ?? [];
        }

        var changed = false;
        foreach (var (key, value) in attributes)
        {
            if (!held.TryGetValue(key, out var old) || !System.Text.Json.JsonElement.DeepEquals(old, value))
            {
                held[key] = value;
                changed = true;
            }
        }

        if (!changed)
        {
            return true;
        }

        var valid = UserAttributes.Validate(held);
        if (valid.IsFailure)
        {
            return false;
        }

        await using var write = Command("UPDATE users.users SET attributes_jsonb = @a::jsonb, updated_at = @now, row_version = row_version + 1 WHERE organization_id = @o AND id = @u");
        write.Parameters.AddWithValue("a", valid.Value);
        write.Parameters.AddWithValue("now", time.GetUtcNow());
        write.Parameters.AddWithValue("o", organizationId);
        write.Parameters.AddWithValue("u", userId);
        await write.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public async Task RecordSignInAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE users.users SET last_login_at = @now WHERE organization_id = @o AND id = @u");
        cmd.Parameters.AddWithValue("o", organizationId);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> CreateAsync(Guid organizationId, string email, string? displayName, CancellationToken cancellationToken)
    {
        var parsed = EmailAddress.Parse(email);
        if (parsed.IsFailure)
        {
            return null;
        }

        var address = parsed.Value;
        // Two sign-ins for one new address at the same time: the second waits and then sees the first one's account.
        await using (var held = Command("SELECT pg_advisory_xact_lock(hashtextextended('users.address/' || @o::text || '/' || @m, 0))"))
        {
            held.Parameters.AddWithValue("o", organizationId);
            held.Parameters.AddWithValue("m", address.Normalized);
            await held.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var taken = Command(
            "SELECT EXISTS (SELECT 1 FROM users.user_emails WHERE organization_id = @o AND email_normalized = @m) OR EXISTS (SELECT 1 FROM users.users WHERE organization_id = @o AND lower(username) = @m)"))
        {
            taken.Parameters.AddWithValue("o", organizationId);
            taken.Parameters.AddWithValue("m", address.Normalized);
            if ((bool)(await taken.ExecuteScalarAsync(cancellationToken))!)
            {
                return null;
            }
        }

        var id = Guid.CreateVersion7();
        var name = displayName?.Trim();
        name = name is { Length: > 0 and <= 200 } && !name.Any(char.IsControl) ? name : null;
        await using (var user = Command("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @o, @m, 'Active', @n) ON CONFLICT DO NOTHING"))
        {
            user.Parameters.AddWithValue("id", id);
            user.Parameters.AddWithValue("o", organizationId);
            user.Parameters.AddWithValue("m", address.Normalized);
            user.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
            if (await user.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                return null;
            }
        }

        await using var insert = Command(
            "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@id, @o, @u, @e, @m, true, @now)");
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("o", organizationId);
        insert.Parameters.AddWithValue("u", id);
        insert.Parameters.AddWithValue("e", address.Value);
        insert.Parameters.AddWithValue("m", address.Normalized);
        insert.Parameters.AddWithValue("now", time.GetUtcNow());
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
