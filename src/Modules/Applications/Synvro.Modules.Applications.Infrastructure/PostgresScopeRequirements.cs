using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Which of the scopes of a grant name required permissions, for token issue. Like <see cref="PostgresScopeClaimDirectory"/> it reads in its own READ ONLY transaction with the organization set.</summary>
public sealed class PostgresScopeRequirements(NpgsqlDataSource dataSource) : IScopeRequirements
{
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var required = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (scopes.Count == 0)
        {
            return required;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT name, required_permissions FROM apps.scopes WHERE name = ANY(@names) AND required_permissions <> '{}'", connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scopes.ToArray() });
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            required[r.GetString(0)] = r.GetFieldValue<string[]>(1);
        }

        return required;
    }
}
