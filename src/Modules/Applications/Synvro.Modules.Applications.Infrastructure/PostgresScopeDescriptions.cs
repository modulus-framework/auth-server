using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Applications.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>The texts and consent flag of registered scopes, for consent and its screen. Like <see cref="PostgresResourceDirectory"/> it reads in its own READ ONLY transaction with the organization set.</summary>
public sealed class PostgresScopeDescriptions(NpgsqlDataSource dataSource) : IScopeDescriptions
{
    public async Task<IReadOnlyDictionary<string, ScopeText>> ForAsync(Guid organizationId, IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT name, display_name, description, consent_required FROM apps.scopes WHERE name = ANY(@names)", connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names.ToArray() });
        var texts = new Dictionary<string, ScopeText>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            texts[r.GetString(0)] = new ScopeText(r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3));
        }

        return texts;
    }
}
