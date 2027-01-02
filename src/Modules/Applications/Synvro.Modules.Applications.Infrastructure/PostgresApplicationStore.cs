using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Applications inside the command's unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so RLS limits every read and write to the current organization.</summary>
public sealed class PostgresApplicationStore(IDbSession session) : IApplicationStore
{
    public async Task<bool> AddAsync(OAuthApplication application, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(application);
        await using (var cmd = Command(
            "INSERT INTO apps.applications (id, organization_id, client_id, name, type, status, grant_types, first_party, system_purpose, consent_mode, require_pkce, id_token_signing_alg) VALUES (@id, @org, @client, @name, @type, @status, @grants, @first, @purpose, @consent, @pkce, @alg) ON CONFLICT DO NOTHING"))
        {
            cmd.Parameters.AddWithValue("id", application.Id);
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("client", application.ClientId);
            cmd.Parameters.AddWithValue("name", application.Name);
            cmd.Parameters.AddWithValue("type", ApplicationTypes.ToWire(application.Type));
            cmd.Parameters.AddWithValue("status", application.Status.ToString());
            cmd.Parameters.AddWithValue("first", application.FirstParty);
            cmd.Parameters.AddWithValue("consent", application.ConsentMode);
            cmd.Parameters.AddWithValue("pkce", application.RequirePkce);
            cmd.Parameters.AddWithValue("alg", application.IdTokenSigningAlg);
            cmd.Parameters.Add(new NpgsqlParameter("purpose", NpgsqlDbType.Text) { Value = (object?)application.SystemPurpose ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("grants", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = application.GrantTypes.ToArray() });
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        foreach (var uri in application.RedirectUris)
        {
            await using var cmd = Command("INSERT INTO apps.redirect_uris (id, organization_id, application_id, uri) VALUES (@id, @org, @app, @uri)");
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.AddWithValue("uri", uri);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var uri in application.PostLogoutUris)
        {
            await using var cmd = Command("INSERT INTO apps.post_logout_uris (id, organization_id, application_id, uri) VALUES (@id, @org, @app, @uri)");
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.AddWithValue("uri", uri);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var origin in application.AllowedOrigins)
        {
            await using var cmd = Command("INSERT INTO apps.allowed_origins (id, organization_id, application_id, origin) VALUES (@id, @org, @app, @origin)");
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.AddWithValue("origin", origin);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var scope in application.AllowedScopes)
        {
            await using var cmd = Command("INSERT INTO apps.application_scopes (application_id, organization_id, scope_name) VALUES (@app, @org, @scope)");
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("scope", scope);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await UpsertCredentialsAsync(application, cancellationToken);
        await UpsertKeysAsync(application, cancellationToken);
        return true;
    }

    public async Task<OAuthApplication?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        // Read without FOR UPDATE here; UpdateAsync is guarded by the row_version check.
        return await ApplicationReader.FindAsync(session.Connection, session.Transaction, "id = @key", ("key", id), cancellationToken);
    }

    public async Task<string?> FindNameAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT name FROM apps.applications WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<OAuthApplication?> FindBySystemPurposeAsync(string purpose, CancellationToken cancellationToken) =>
        await ApplicationReader.FindAsync(session.Connection, session.Transaction, "system_purpose = @key", ("key", purpose), cancellationToken);

    public async Task<IReadOnlyList<OAuthApplication>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using (var cmd = Command("SELECT id FROM apps.applications WHERE status <> 'Deleted' AND (@after::uuid IS NULL OR id > @after::uuid) ORDER BY id LIMIT @limit"))
        {
            cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
            cmd.Parameters.AddWithValue("limit", limit);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                ids.Add(r.GetGuid(0));
            }
        }

        var list = new List<OAuthApplication>();
        foreach (var id in ids)
        {
            if (await FindAsync(id, cancellationToken) is { } application)
            {
                list.Add(application);
            }
        }

        return list;
    }

    public async Task<bool> UpdateAsync(OAuthApplication application, CancellationToken cancellationToken, int? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        await using (var cmd = Command("UPDATE apps.applications SET status = @status, name = @name, grant_types = @grants, first_party = @first, backchannel_logout_uri = @bcl, backchannel_logout_session_required = @bclsid, mfa_required = @mfa, assignment_required = @assignment, consent_mode = @consent, require_pkce = @pkce, id_token_signing_alg = @alg, access_token_minutes = @access, id_token_minutes = @idtoken, refresh_token_minutes = @refresh, jwks_uri = @jwksuri, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND (@expected::int IS NULL OR row_version = @expected::int)"))
        {
            cmd.Parameters.Add(new NpgsqlParameter("expected", NpgsqlDbType.Integer) { Value = (object?)expectedVersion ?? DBNull.Value });
            cmd.Parameters.AddWithValue("status", application.Status.ToString());
            cmd.Parameters.AddWithValue("name", application.Name);
            cmd.Parameters.Add(new NpgsqlParameter("grants", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = application.GrantTypes.ToArray() });
            cmd.Parameters.AddWithValue("first", application.FirstParty);
            cmd.Parameters.Add(new NpgsqlParameter("bcl", NpgsqlDbType.Text) { Value = (object?)application.BackchannelLogoutUri ?? DBNull.Value });
            cmd.Parameters.AddWithValue("bclsid", application.BackchannelLogoutSessionRequired);
            cmd.Parameters.AddWithValue("mfa", application.MfaRequired);
            Minutes(cmd, "access", application.Lifetimes.AccessTokenMinutes);
            Minutes(cmd, "idtoken", application.Lifetimes.IdTokenMinutes);
            Minutes(cmd, "refresh", application.Lifetimes.RefreshTokenMinutes);
            cmd.Parameters.AddWithValue("assignment", application.AssignmentRequired);
            cmd.Parameters.AddWithValue("consent", application.ConsentMode);
            cmd.Parameters.AddWithValue("pkce", application.RequirePkce);
            cmd.Parameters.AddWithValue("alg", application.IdTokenSigningAlg);
            cmd.Parameters.Add(new NpgsqlParameter("jwksuri", NpgsqlDbType.Text) { Value = (object?)application.JwksUri ?? DBNull.Value });
            cmd.Parameters.AddWithValue("id", application.Id);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        // The URI lists are small; replace them as a whole.
        foreach (var (table, column, uris) in new[] { ("apps.redirect_uris", "uri", application.RedirectUris), ("apps.post_logout_uris", "uri", application.PostLogoutUris), ("apps.allowed_origins", "origin", application.AllowedOrigins) })
        {
            await using (var delete = Command($"DELETE FROM {table} WHERE application_id = @app"))
            {
                delete.Parameters.AddWithValue("app", application.Id);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var uri in uris)
            {
                await using var insert = Command($"INSERT INTO {table} (id, organization_id, application_id, {column}) VALUES (@id, @org, @app, @uri)");
                insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
                insert.Parameters.AddWithValue("org", application.OrganizationId);
                insert.Parameters.AddWithValue("app", application.Id);
                insert.Parameters.AddWithValue("uri", uri);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var deleteScopes = Command("DELETE FROM apps.application_scopes WHERE application_id = @app"))
        {
            deleteScopes.Parameters.AddWithValue("app", application.Id);
            await deleteScopes.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var scope in application.AllowedScopes)
        {
            await using var insertScope = Command("INSERT INTO apps.application_scopes (application_id, organization_id, scope_name) VALUES (@app, @org, @scope)");
            insertScope.Parameters.AddWithValue("app", application.Id);
            insertScope.Parameters.AddWithValue("org", application.OrganizationId);
            insertScope.Parameters.AddWithValue("scope", scope);
            await insertScope.ExecuteNonQueryAsync(cancellationToken);
        }

        await UpsertCredentialsAsync(application, cancellationToken);
        await UpsertKeysAsync(application, cancellationToken);
        return true;
    }

    private async Task UpsertCredentialsAsync(OAuthApplication application, CancellationToken cancellationToken)
    {
        foreach (var c in application.Credentials)
        {
            await using var cmd = Command(
                """
                INSERT INTO apps.application_credentials (id, organization_id, application_id, kind, secret_hash, pepper_id, state, expires_at, created_at)
                VALUES (@id, @org, @app, 'secret', @hash, @pepper, @state, @expires, @created)
                ON CONFLICT (id) DO UPDATE SET state = EXCLUDED.state, expires_at = EXCLUDED.expires_at
                """);
            cmd.Parameters.AddWithValue("id", c.Id);
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = c.SecretHash });
            cmd.Parameters.Add(new NpgsqlParameter("pepper", NpgsqlDbType.Smallint) { Value = c.PepperId });
            cmd.Parameters.AddWithValue("state", c.State.ToString());
            cmd.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz) { Value = (object?)c.ExpiresAt ?? DBNull.Value });
            cmd.Parameters.AddWithValue("created", c.CreatedAt);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task UpsertKeysAsync(OAuthApplication application, CancellationToken cancellationToken)
    {
        foreach (var k in application.Keys)
        {
            await using var cmd = Command(
                """
                INSERT INTO apps.application_credentials (id, organization_id, application_id, kind, jwk, state, expires_at, created_at)
                VALUES (@id, @org, @app, 'private_key_jwt', @jwk, @state, @expires, @created)
                ON CONFLICT (id) DO UPDATE SET state = EXCLUDED.state, expires_at = EXCLUDED.expires_at
                """);
            cmd.Parameters.AddWithValue("id", k.Id);
            cmd.Parameters.AddWithValue("org", application.OrganizationId);
            cmd.Parameters.AddWithValue("app", application.Id);
            cmd.Parameters.Add(new NpgsqlParameter("jwk", NpgsqlDbType.Jsonb) { Value = k.Jwk });
            cmd.Parameters.AddWithValue("state", k.State.ToString());
            cmd.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz) { Value = (object?)k.ExpiresAt ?? DBNull.Value });
            cmd.Parameters.AddWithValue("created", k.CreatedAt);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);

    private static void Minutes(NpgsqlCommand cmd, string name, int? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)value ?? DBNull.Value });
}

internal static class ApplicationReader
{
    public static async Task<OAuthApplication?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string where, (string Name, object Value) parameter, CancellationToken cancellationToken)
    {
        Guid id, organization;
        string clientId, name, type, status;
        string[] grants;
        int rowVersion;
        bool firstParty;
        string? backchannelUri;
        bool backchannelSid;
        bool mfaRequired;
        bool assignmentRequired;
        string? systemPurpose;
        string consentMode;
        bool requirePkce;
        string signingAlg;
        TokenLifetimes lifetimes;
        string? jwksUri;
        await using (var cmd = new NpgsqlCommand($"SELECT id, organization_id, client_id, name, type, status, grant_types, row_version, first_party, backchannel_logout_uri, backchannel_logout_session_required, mfa_required, system_purpose, consent_mode, assignment_required, require_pkce, id_token_signing_alg, access_token_minutes, id_token_minutes, refresh_token_minutes, jwks_uri FROM apps.applications WHERE ({where}) AND status <> 'Deleted'", connection, transaction))
        {
            cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken))
            {
                return null;
            }

            id = r.GetGuid(0);
            organization = r.GetGuid(1);
            clientId = r.GetString(2);
            name = r.GetString(3);
            type = r.GetString(4);
            status = r.GetString(5);
            grants = r.GetFieldValue<string[]>(6);
            rowVersion = r.GetInt32(7);
            firstParty = r.GetBoolean(8);
            backchannelUri = r.IsDBNull(9) ? null : r.GetString(9);
            backchannelSid = r.GetBoolean(10);
            mfaRequired = r.GetBoolean(11);
            assignmentRequired = r.GetBoolean(14);
            systemPurpose = r.IsDBNull(12) ? null : r.GetString(12);
            consentMode = r.GetString(13);
            requirePkce = r.GetBoolean(15);
            signingAlg = r.GetString(16);
            lifetimes = new TokenLifetimes(r.IsDBNull(17) ? null : r.GetInt32(17), r.IsDBNull(18) ? null : r.GetInt32(18), r.IsDBNull(19) ? null : r.GetInt32(19));
            jwksUri = r.IsDBNull(20) ? null : r.GetString(20);
        }

        var uris = await ListAsync(connection, transaction, "SELECT uri FROM apps.redirect_uris WHERE application_id = @id ORDER BY uri", id, r => r.GetString(0), cancellationToken);
        var logoutUris = await ListAsync(connection, transaction, "SELECT uri FROM apps.post_logout_uris WHERE application_id = @id ORDER BY uri", id, r => r.GetString(0), cancellationToken);
        var origins = await ListAsync(connection, transaction, "SELECT origin FROM apps.allowed_origins WHERE application_id = @id ORDER BY origin", id, r => r.GetString(0), cancellationToken);
        var scopes = await ListAsync(connection, transaction, "SELECT scope_name FROM apps.application_scopes WHERE application_id = @id ORDER BY scope_name", id, r => r.GetString(0), cancellationToken);
        var credentials = await ListAsync(
            connection,
            transaction,
            "SELECT id, secret_hash, pepper_id, state, expires_at, created_at FROM apps.application_credentials WHERE application_id = @id AND kind = 'secret'",
            id,
            r => new ClientCredential(r.GetGuid(0), r.GetFieldValue<byte[]>(1), r.GetInt16(2), Enum.Parse<CredentialState>(r.GetString(3)), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5)),
            cancellationToken);
        var keys = await ListAsync(
            connection,
            transaction,
            "SELECT id, jwk::text, state, expires_at, created_at FROM apps.application_credentials WHERE application_id = @id AND kind = 'private_key_jwt' AND jwk IS NOT NULL ORDER BY created_at, id",
            id,
            r => new ClientKey(r.GetGuid(0), r.GetString(1), Enum.Parse<CredentialState>(r.GetString(2)), r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3), r.GetFieldValue<DateTimeOffset>(4)),
            cancellationToken);
        if (!ApplicationTypes.TryParse(type, out var parsedType))
        {
            return null; // unknown type in the database: treat as not found, fail closed
        }

        return OAuthApplication.Rehydrate(id, organization, clientId, name, parsedType, Enum.Parse<ApplicationStatus>(status), grants, uris, scopes, credentials, rowVersion, firstParty, logoutUris, backchannelUri, backchannelSid, mfaRequired, systemPurpose, consentMode, origins, assignmentRequired, requirePkce, signingAlg, lifetimes, keys, jwksUri);
    }

    private static async Task<List<T>> ListAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid id, Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var list = new List<T>();
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(map(r));
        }

        return list;
    }
}
