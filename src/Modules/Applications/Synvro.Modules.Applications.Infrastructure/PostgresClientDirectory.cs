using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// The real <see cref="IProtocolClientDirectory"/> (module 007 asks it to authenticate a client). Runs before any unit of work, in its own READ ONLY transaction as <c>synvro_app</c> with the
/// organization set, so RLS limits it to this organization's applications. Unknown, disabled, expired and wrong-secret all return null; an unknown client still pays one hash so timing
/// does not reveal that it does not exist.
/// </summary>
public sealed class PostgresClientDirectory(NpgsqlDataSource dataSource, ClientSecrets secrets, TimeProvider time, HttpClientKeySource published) : IProtocolClientDirectory
{
    public async Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            return null;
        }

        OAuthApplication? application;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
            {
                setup.Parameters.AddWithValue("org", organizationId.ToString());
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }

            application = await ApplicationReader.FindAsync(connection, transaction, "client_id = @key", ("key", clientId), cancellationToken);
        }

        var now = time.GetUtcNow();
        if (application is null)
        {
            // Equalise timing with the found-but-wrong-secret path.
            secrets.Verify(clientSecret, new ClientCredential(Guid.Empty, new byte[32], 1, CredentialState.Revoked, null, now));
            return null;
        }

        return ClientAuthenticator.Authenticate(application, clientSecret, now, secrets)
            ? new ProtocolClient(application.ClientId, application.AllowedScopes.ToHashSet(StringComparer.Ordinal), application.Id)
            : null;
    }

    /// <summary>The usable keys as a JSON Web Key Set, or null when there is none.</summary>
    private async Task<string?> KeySetAsync(OAuthApplication application, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!ApplicationTypes.AllowsSecret(application.Type))
        {
            return null;
        }

        var usable = application.Keys.Where(k => k.IsUsableAt(now)).Select(k => k.Jwk).ToList();
        if (application.JwksUri is { } uri)
        {
            usable.AddRange(await published.CachedAsync(uri, cancellationToken));
        }

        return usable.Count == 0 ? null : $$"""{"keys":[{{string.Join(',', usable)}}]}""";
    }

    public async Task<ProtocolClient?> AuthenticateByKeyAsync(Guid organizationId, string clientId, CancellationToken cancellationToken)
    {
        var application = await FindAsync(organizationId, clientId, cancellationToken);
        return application is { IsConfidential: true, PublicKeys: not null }
            ? new ProtocolClient(application.ClientId, application.AllowedScopes, application.ApplicationId)
            : null;
    }

    public async Task<string?> ClientIdOfAsync(Guid organizationId, Guid applicationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        return (await ApplicationReader.FindAsync(connection, transaction, "id = @key", ("key", applicationId), cancellationToken))?.ClientId;
    }

    public async Task<bool> IsOriginAllowedAsync(Guid organizationId, string origin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(origin) || origin.Length > OriginRules.MaxLength)
        {
            return false;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        // Row-level security limits both tables to the organization; an application that is not Active does not count.
        await using var query = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM apps.allowed_origins o JOIN apps.applications a ON a.id = o.application_id WHERE o.origin = @origin AND a.status = 'Active')", connection, transaction);
        query.Parameters.AddWithValue("origin", origin);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return null;
        }

        OAuthApplication? application;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
            {
                setup.Parameters.AddWithValue("org", organizationId.ToString());
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }

            application = await ApplicationReader.FindAsync(connection, transaction, "client_id = @key", ("key", clientId), cancellationToken);
        }

        return application is { Status: ApplicationStatus.Active }
            ? new ProtocolApplication(
                application.ClientId,
                ApplicationTypes.AllowsSecret(application.Type),
                application.FirstParty,
                application.RedirectUris,
                application.AllowedScopes.ToHashSet(StringComparer.Ordinal),
                application.GrantTypes.ToHashSet(StringComparer.Ordinal),
                application.PostLogoutUris,
                application.BackchannelLogoutUri,
                application.MfaRequired,
                application.SystemPurpose == SystemPurposes.AdminSignIn,
                application.Id,
                application.SystemPurpose == SystemPurposes.AccountPortal,
                application.ConsentMode,
                application.AssignmentRequired,
                application.RequirePkce,
                application.IdTokenSigningAlg,
                application.Lifetimes,
                await KeySetAsync(application, time.GetUtcNow(), cancellationToken))
            : null;
    }
}
