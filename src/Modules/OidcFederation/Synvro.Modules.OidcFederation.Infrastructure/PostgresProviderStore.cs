using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Providers inside the command's unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits every read and write to the current organization.</summary>
public sealed class PostgresProviderStore(IDbSession session) : IProviderStore
{
    private const string Columns = "id, alias, display_name, type, issuer, config_jsonb::text, client_id, secret_ref, first_login_policy, enabled, row_version";

    private sealed record Config(string DiscoveryUrl, IReadOnlyList<string> Scopes, ProviderMetadata Metadata);

    public async Task<bool> AddAsync(Guid organizationId, StoredProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await using var cmd = Command(
            "INSERT INTO federation.identity_providers (id, organization_id, alias, display_name, type, issuer, config_jsonb, client_id, secret_ref, first_login_policy, enabled) " +
            "VALUES (@id, @org, @alias, @name, @type, @issuer, @config, @client, @secret, @policy, @enabled) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("alias", provider.Provider.Alias);
        cmd.Parameters.AddWithValue("type", provider.Provider.Type);
        cmd.Parameters.AddWithValue("issuer", provider.Provider.Issuer);
        Bind(cmd, provider);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredProvider?> FindAsync(string alias, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM federation.identity_providers WHERE alias = @alias" + (forUpdate ? " FOR UPDATE" : string.Empty));
        cmd.Parameters.AddWithValue("alias", alias);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<IReadOnlyList<StoredProvider>> ListAsync(int limit, string? afterAlias, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM federation.identity_providers WHERE (@after::text IS NULL OR alias > @after) ORDER BY alias LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Text) { Value = (object?)afterAlias ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<StoredProvider>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(Read(r));
        }

        return rows;
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        // Held to the end of the unit of work, so that two registrations cannot both pass the limit.
        await using (var held = Command("SELECT pg_advisory_xact_lock(hashtextextended('federation.identity_providers/' || current_setting('app.organization_id'), 0))"))
        {
            await held.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = Command("SELECT count(*)::int FROM federation.identity_providers");
        return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task UpdateAsync(StoredProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await using var cmd = Command(
            "UPDATE federation.identity_providers SET display_name = @name, config_jsonb = @config, client_id = @client, secret_ref = @secret, first_login_policy = @policy, enabled = @enabled, " +
            "updated_at = now(), row_version = row_version + 1 WHERE id = @id");
        Bind(cmd, provider);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM federation.identity_providers WHERE id = @id");
        cmd.Parameters.AddWithValue("id", providerId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand cmd, StoredProvider stored)
    {
        var p = stored.Provider;
        cmd.Parameters.AddWithValue("id", p.Id);
        cmd.Parameters.AddWithValue("name", p.DisplayName);
        cmd.Parameters.Add(new NpgsqlParameter("config", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(new Config(p.DiscoveryUrl, p.Scopes, stored.Metadata), JsonSerializerOptions.Web) });
        cmd.Parameters.AddWithValue("client", p.ClientId);
        cmd.Parameters.Add(new NpgsqlParameter("secret", NpgsqlDbType.Text) { Value = (object?)stored.SecretRef ?? DBNull.Value });
        cmd.Parameters.AddWithValue("policy", p.FirstLoginPolicy);
        cmd.Parameters.AddWithValue("enabled", p.Enabled);
    }

    private static StoredProvider Read(NpgsqlDataReader r)
    {
        var config = JsonSerializer.Deserialize<Config>(r.GetString(5), JsonSerializerOptions.Web)!;
        var provider = new IdentityProvider(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), config.DiscoveryUrl, r.GetString(6), config.Scopes, r.GetString(8), r.GetBoolean(9));
        return new StoredProvider(provider, config.Metadata, r.IsDBNull(7) ? null : r.GetString(7), r.GetInt32(10));
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);

    public async Task<IReadOnlyList<ClaimMapper>> MappersAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT source_claim, target_attribute, mode FROM federation.idp_mappers WHERE idp_id = @p ORDER BY target_attribute", session.Connection, session.Transaction);
        cmd.Parameters.AddWithValue("p", providerId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var mappers = new List<ClaimMapper>();
        while (await r.ReadAsync(cancellationToken))
        {
            mappers.Add(new ClaimMapper(r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        return mappers;
    }

    public async Task ReplaceMappersAsync(Guid organizationId, Guid providerId, IReadOnlyList<ClaimMapper> mappers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mappers);
        await using (var clear = new NpgsqlCommand("DELETE FROM federation.idp_mappers WHERE idp_id = @p", session.Connection, session.Transaction))
        {
            clear.Parameters.AddWithValue("p", providerId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var mapper in mappers)
        {
            await using var add = new NpgsqlCommand(
                "INSERT INTO federation.idp_mappers (id, organization_id, idp_id, source_claim, target_attribute, mode) VALUES (@id, @o, @p, @claim, @target, @mode)", session.Connection, session.Transaction);
            add.Parameters.AddWithValue("id", Guid.CreateVersion7());
            add.Parameters.AddWithValue("o", organizationId);
            add.Parameters.AddWithValue("p", providerId);
            add.Parameters.AddWithValue("claim", mapper.SourceClaim);
            add.Parameters.AddWithValue("target", mapper.TargetAttribute);
            add.Parameters.AddWithValue("mode", mapper.Mode);
            await add.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
