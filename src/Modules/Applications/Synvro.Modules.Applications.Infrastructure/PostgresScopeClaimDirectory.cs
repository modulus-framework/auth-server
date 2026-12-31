using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>The claim mappings of granted scopes for token issue. Like <see cref="PostgresResourceDirectory"/> it reads in its own READ ONLY transaction with the organization set.</summary>
public sealed class PostgresScopeClaimDirectory(NpgsqlDataSource dataSource) : IScopeClaimDirectory
{
    public async Task<IReadOnlyList<MappedClaim>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Count == 0)
        {
            return [];
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(
            "SELECT c.claim, c.attribute, c.value::text FROM apps.scope_claims c JOIN apps.scopes s ON s.id = c.scope_id WHERE s.name = ANY(@names)", connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scopes.ToArray() });
        var claims = new List<MappedClaim>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            claims.Add(new MappedClaim(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }

        return claims;
    }
}
