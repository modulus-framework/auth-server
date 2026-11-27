using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Known browsers in <c>users.known_browsers</c> (AS-USR-24 to 26). Lapsed rows of an account are removed at its next completed sign-in.</summary>
public sealed class PostgresKnownBrowsers(NpgsqlDataSource dataSource, TimeProvider time) : IKnownBrowsers
{
    public async Task<string> RememberAsync(Guid organizationId, Guid userId, string? browser, CancellationToken cancellationToken)
    {
        var presented = KnownBrowserCookie.Values(browser).ToDictionary(v => Convert.ToHexString(KnownBrowserCookie.Hash(v)), v => v);
        var fresh = KnownBrowserCookie.NewValue();
        var now = time.GetUtcNow();
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);

        // The browser's old value for this account is replaced, so a copy of it taken earlier stops working. Its values for other accounts stay in the cookie.
        var kept = new HashSet<string>(presented.Keys, StringComparer.Ordinal);
        await using (var remove = scope.Command("DELETE FROM users.known_browsers WHERE user_id = @id AND (token_hash = ANY(@presented) OR expires_at <= @now) RETURNING token_hash"))
        {
            remove.Parameters.AddWithValue("id", userId);
            remove.Parameters.Add(new NpgsqlParameter("presented", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = presented.Values.Select(KnownBrowserCookie.Hash).ToArray() });
            remove.Parameters.AddWithValue("now", now);
            await using var reader = await remove.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                kept.Remove(Convert.ToHexString(reader.GetFieldValue<byte[]>(0)));
            }
        }

        await using (var add = scope.Command("INSERT INTO users.known_browsers (user_id, token_hash, organization_id, created_at, expires_at) VALUES (@id, @hash, @org, @now, @expires)"))
        {
            add.Parameters.AddWithValue("id", userId);
            add.Parameters.AddWithValue("hash", KnownBrowserCookie.Hash(fresh));
            add.Parameters.AddWithValue("org", organizationId);
            add.Parameters.AddWithValue("now", now);
            add.Parameters.AddWithValue("expires", now + IKnownBrowsers.Lifetime);
            await add.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var trim = scope.Command(
            "DELETE FROM users.known_browsers WHERE user_id = @id AND token_hash IN (SELECT token_hash FROM users.known_browsers WHERE user_id = @id ORDER BY created_at DESC, token_hash OFFSET @keep)"))
        {
            trim.Parameters.AddWithValue("id", userId);
            trim.Parameters.AddWithValue("keep", KnownBrowserCookie.MaxBrowsersPerAccount);
            await trim.ExecuteNonQueryAsync(cancellationToken);
        }

        await scope.CommitAsync(cancellationToken);
        var others = KnownBrowserCookie.Values(browser).Where(v => kept.Contains(Convert.ToHexString(KnownBrowserCookie.Hash(v))));
        return string.Join('.', others.Prepend(fresh).Take(KnownBrowserCookie.MaxAccounts));
    }
}
