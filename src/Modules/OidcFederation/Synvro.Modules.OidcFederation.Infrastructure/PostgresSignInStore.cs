using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OidcFederation.Application;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Links and sign-ins in flight, inside the caller's unit of work (row-level security applies). Expiry is judged by one clock, the application's.</summary>
public sealed class PostgresSignInStore(IDbSession session, TimeProvider time) : ISignInStore
{
    private const string Returning = " RETURNING idp_id, user_id, subject, return_url";

    public async Task AddStateAsync(Guid organizationId, SignInStateKind kind, byte[] keyHash, SignInState state, TimeSpan lifetime, byte[]? challengeHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        // What has expired goes whenever something new comes, so the table holds only what is in flight.
        await using (var sweep = Command("DELETE FROM federation.sign_in_states WHERE expires_at <= @now"))
        {
            sweep.Parameters.AddWithValue("now", time.GetUtcNow());
            await sweep.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = Command(
            "INSERT INTO federation.sign_in_states (id, organization_id, idp_id, kind, key_hash, user_id, subject, return_url, challenge_hash, expires_at) " +
            "VALUES (@id, @o, @idp, @kind, @key, @user, @subject, @return, @challenge, @expires)");
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("o", organizationId);
        cmd.Parameters.Add(Nullable("idp", NpgsqlDbType.Uuid, state.ProviderId));
        cmd.Parameters.AddWithValue("kind", Name(kind));
        cmd.Parameters.AddWithValue("key", keyHash);
        cmd.Parameters.Add(Nullable("user", NpgsqlDbType.Uuid, state.UserId));
        cmd.Parameters.Add(Nullable("subject", NpgsqlDbType.Text, state.Subject));
        cmd.Parameters.Add(Nullable("return", NpgsqlDbType.Text, state.ReturnUrl));
        cmd.Parameters.Add(Nullable("challenge", NpgsqlDbType.Bytea, challengeHash));
        cmd.Parameters.AddWithValue("expires", time.GetUtcNow() + lifetime);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SignInState?> TakeStateAsync(SignInStateKind kind, byte[] keyHash, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM federation.sign_in_states WHERE kind = @kind AND key_hash = @key AND expires_at > @now" + Returning);
        cmd.Parameters.AddWithValue("kind", Name(kind));
        cmd.Parameters.AddWithValue("key", keyHash);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task HoldLinkAsync(byte[] keyHash, Guid userId, byte[] challengeHash, CancellationToken cancellationToken)
    {
        // Once held for one person, never for another.
        await using var cmd = Command("UPDATE federation.sign_in_states SET user_id = @user, challenge_hash = @challenge WHERE kind = 'link' AND key_hash = @key AND (user_id IS NULL OR user_id = @user)");
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("challenge", challengeHash);
        cmd.Parameters.AddWithValue("key", keyHash);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SignInState?> TakeHeldLinkAsync(byte[] challengeHash, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM federation.sign_in_states WHERE kind = 'link' AND challenge_hash = @challenge AND user_id = @user AND expires_at > @now" + Returning);
        cmd.Parameters.AddWithValue("challenge", challengeHash);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task<Guid?> FindUserAsync(Guid providerId, string subject, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT user_id FROM federation.external_accounts WHERE idp_id = @idp AND subject = @subject");
        cmd.Parameters.AddWithValue("idp", providerId);
        cmd.Parameters.AddWithValue("subject", subject);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<bool> LinkAsync(Guid organizationId, Guid providerId, Guid userId, string subject, CancellationToken cancellationToken)
    {
        await using var cmd = Command("INSERT INTO federation.external_accounts (id, organization_id, user_id, idp_id, subject) VALUES (@id, @o, @u, @idp, @subject) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("o", organizationId);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("idp", providerId);
        cmd.Parameters.AddWithValue("subject", subject);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SignedInAsync(Guid providerId, string subject, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE federation.external_accounts SET last_login_at = @now WHERE idp_id = @idp AND subject = @subject");
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
        cmd.Parameters.AddWithValue("idp", providerId);
        cmd.Parameters.AddWithValue("subject", subject);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ExternalAccount>> LinksOfAsync(Guid userId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "SELECT a.id, p.alias, p.display_name, a.subject, a.linked_at FROM federation.external_accounts a JOIN federation.identity_providers p ON p.id = a.idp_id " +
            "WHERE a.user_id = @u ORDER BY a.linked_at, a.id" + (forUpdate ? " FOR UPDATE OF a" : string.Empty));
        cmd.Parameters.AddWithValue("u", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var links = new List<ExternalAccount>();
        while (await r.ReadAsync(cancellationToken))
        {
            links.Add(new ExternalAccount(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4)));
        }

        return links;
    }

    public async Task RemoveLinkAsync(Guid userId, Guid linkId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM federation.external_accounts WHERE user_id = @u AND id = @id");
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("id", linkId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Name(SignInStateKind kind) => kind switch { SignInStateKind.Redirect => "redirect", SignInStateKind.Link => "link", _ => "second-step" };

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? value) => new(name, type) { Value = value ?? DBNull.Value };

    private static async Task<SignInState?> ReadAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new SignInState(r.IsDBNull(0) ? null : r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))
            : null;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
