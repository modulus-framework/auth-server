using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// The Worker's part of signing everyone out (FR-SES-013, AS-SES-28). The Worker does not host OpenIddict, so the families of people's sessions (those with a session; machine clients have none) and their
/// tokens are set to <c>revoked</c> with SQL, as OpenIddict's own stores do: a new concurrency token, and the database stamps <c>inactive_at</c> when the status leaves <c>valid</c> (migration 0004). Batches,
/// each its own transaction with <c>app.organization_id</c> set, so row-level security applies; rows are claimed with <c>FOR UPDATE SKIP LOCKED</c>. A repeat finds nothing.
/// </summary>
public sealed class PersonTokenSweep(NpgsqlDataSource dataSource, int batchSize = 500) : IOrganizationTokenSweep
{
    private const string FamiliesSql =
        """
        WITH doomed AS (
          SELECT id FROM protocol.oidc_authorizations
          WHERE organization_id = @org AND session_id IS NOT NULL AND status = 'valid'
          ORDER BY id LIMIT @batch FOR UPDATE SKIP LOCKED)
        UPDATE protocol.oidc_authorizations a SET status = 'revoked', concurrency_token = gen_random_uuid()::text
        FROM doomed d WHERE a.id = d.id RETURNING a.id
        """;

    private const string TokensSql =
        """
        UPDATE protocol.oidc_tokens SET status = 'revoked', concurrency_token = gen_random_uuid()::text
        WHERE organization_id = @org AND authorization_id = ANY(@families) AND status IS DISTINCT FROM 'revoked'
        """;

    public async Task<int> SweepPersonsAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("An organization is required.", nameof(organizationId));
        }

        var total = 0;
        int families;
        do
        {
            families = await OneBatchAsync(organizationId, cancellationToken);
            total += families;
        }
        while (families >= batchSize);

        return total;
    }

    private async Task<int> OneBatchAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            scope.Parameters.AddWithValue("org", organizationId.ToString());
            await scope.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(FamiliesSql, connection, transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("batch", batchSize);
        var ended = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ended.Add(reader.GetGuid(0));
            }
        }

        if (ended.Count > 0)
        {
            await using var tokens = new NpgsqlCommand(TokensSql, connection, transaction);
            tokens.Parameters.AddWithValue("org", organizationId);
            tokens.Parameters.AddWithValue("families", ended.ToArray());
            await tokens.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return ended.Count;
    }
}

public static class PersonTokenSweepExtensions
{
    /// <summary>Registers the SQL sweep of people's token families, for the Worker (needs <c>NpgsqlDataSource</c>).</summary>
    public static IServiceCollection AddPersonTokenSweep(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IOrganizationTokenSweep>(sp => new PersonTokenSweep(sp.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }
}
