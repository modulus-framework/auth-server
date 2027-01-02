using System.Net;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Known browsers in <c>users.known_browsers</c> (AS-USR-24 to 26). Lapsed rows of an account are removed at its next completed sign-in.</summary>
public sealed class PostgresKnownBrowsers(NpgsqlDataSource dataSource, TimeProvider time, ICorrelationContext? correlation = null) : IKnownBrowsers
{
    private const int MaxNetworksPerAccount = 20;

    public async Task<string> RememberAsync(Guid organizationId, Guid userId, string? browser, CancellationToken cancellationToken) =>
        (await CompleteSignInAsync(organizationId, userId, browser, null, cancellationToken)).Cookie;

    public async Task<SignInMemory> CompleteSignInAsync(Guid organizationId, Guid userId, string? browser, IPAddress? address, CancellationToken cancellationToken)
    {
        var presented = KnownBrowserCookie.Values(browser).ToDictionary(v => Convert.ToHexString(KnownBrowserCookie.Hash(v)), v => v);
        var fresh = KnownBrowserCookie.NewValue();
        var now = time.GetUtcNow();
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);

        var unusual = await IsUnusualAsync(scope, userId, presented.Values.Select(KnownBrowserCookie.Hash).ToArray(), address, now, cancellationToken);
        if (address is not null)
        {
            await RememberNetworkAsync(scope, organizationId, userId, SignInNetworks.Hash(address), now, cancellationToken);
        }

        if (unusual)
        {
            await OutboxAudit.AppendAsync(
                scope.Connection, scope.Transaction, organizationId, new AuditEntry("user.sign_in.new_device", "user", userId, "user", userId), correlation?.Id, now, cancellationToken);
            await StoreEvents.AppendAsync(
                scope.Connection, scope.Transaction, UserEventTypes.UnusualSignIn, organizationId, new EventActor("user", userId), new UnusualSignIn(userId), correlation?.Id, now, cancellationToken);
        }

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
        return new SignInMemory(string.Join('.', others.Prepend(fresh).Take(KnownBrowserCookie.MaxAccounts)), unusual);
    }

    /// <summary>
    /// Asked before anything is written. Unusual: the account has signed in somewhere before, and this browser is not one it knows, or the network is not one of those it has (an account with no
    /// network recorded yet has nothing to compare with).
    /// </summary>
    private static async Task<bool> IsUnusualAsync(PostgresLoginStore.Scope scope, Guid userId, byte[][] presented, IPAddress? address, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var ask = scope.Command(
            """
            SELECT EXISTS (SELECT 1 FROM users.known_browsers WHERE user_id = @id),
                   EXISTS (SELECT 1 FROM users.known_browsers WHERE user_id = @id AND token_hash = ANY(@presented) AND expires_at > @now),
                   EXISTS (SELECT 1 FROM users.known_networks WHERE user_id = @id),
                   EXISTS (SELECT 1 FROM users.known_networks WHERE user_id = @id AND network_hash = @network AND expires_at > @now)
            """);
        ask.Parameters.AddWithValue("id", userId);
        ask.Parameters.Add(new NpgsqlParameter("presented", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = presented });
        ask.Parameters.Add(new NpgsqlParameter("network", NpgsqlDbType.Bytea) { Value = address is null ? DBNull.Value : SignInNetworks.Hash(address) });
        ask.Parameters.AddWithValue("now", now);
        await using var reader = await ask.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var (signedInBefore, knownBrowser, hasNetworks, knownNetwork) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3));
        return signedInBefore && (!knownBrowser || (address is not null && hasNetworks && !knownNetwork));
    }

    private static async Task RememberNetworkAsync(PostgresLoginStore.Scope scope, Guid organizationId, Guid userId, byte[] network, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var add = scope.Command(
            """
            INSERT INTO users.known_networks (user_id, network_hash, organization_id, last_seen_at, expires_at) VALUES (@id, @network, @org, @now, @expires)
            ON CONFLICT (user_id, network_hash) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at, expires_at = EXCLUDED.expires_at
            """))
        {
            add.Parameters.AddWithValue("id", userId);
            add.Parameters.AddWithValue("network", network);
            add.Parameters.AddWithValue("org", organizationId);
            add.Parameters.AddWithValue("now", now);
            add.Parameters.AddWithValue("expires", now + IKnownBrowsers.Lifetime);
            await add.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var trim = scope.Command(
            "DELETE FROM users.known_networks WHERE user_id = @id AND network_hash IN (SELECT network_hash FROM users.known_networks WHERE user_id = @id ORDER BY last_seen_at DESC, network_hash OFFSET @keep)");
        trim.Parameters.AddWithValue("id", userId);
        trim.Parameters.AddWithValue("keep", MaxNetworksPerAccount);
        await trim.ExecuteNonQueryAsync(cancellationToken);
    }
}
