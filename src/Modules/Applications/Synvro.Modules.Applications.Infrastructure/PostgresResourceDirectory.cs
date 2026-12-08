using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// The real <see cref="IResourceDirectory"/>. Like <see cref="PostgresClientDirectory"/> it runs outside any unit of work, in its own READ ONLY transaction as <c>synvro_app</c> with the
/// organization set, so RLS limits it to that organization's resources.
/// </summary>
public sealed class PostgresResourceDirectory(NpgsqlDataSource dataSource) : IResourceDirectory
{
    public async Task<IReadOnlyList<string>> AudiencesForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Count == 0)
        {
            return [];
        }

        var audiences = new List<string>();
        await ReadAsync(
            organizationId,
            "SELECT DISTINCT r.identifier FROM apps.resources r JOIN apps.resource_scopes s ON s.resource_id = r.id WHERE s.scope_name = ANY(@values) ORDER BY r.identifier",
            scopes,
            null,
            r => audiences.Add(r.GetString(0)),
            cancellationToken);
        return audiences;
    }

    public async Task<bool> MayIntrospectAsync(Guid organizationId, string clientId, IReadOnlyCollection<string> audiences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audiences);
        if (string.IsNullOrEmpty(clientId) || audiences.Count == 0)
        {
            return false;
        }

        var found = false;
        await ReadAsync(
            organizationId,
            "SELECT 1 FROM apps.resources WHERE identifier = ANY(@values) AND introspection_client_id = @client LIMIT 1",
            audiences,
            clientId,
            _ => found = true,
            cancellationToken);
        return found;
    }

    private async Task ReadAsync(Guid organizationId, string sql, IReadOnlyCollection<string> values, string? client, Action<NpgsqlDataReader> row, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.Add(new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() });
        if (client is not null)
        {
            cmd.Parameters.AddWithValue("client", client);
        }

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            row(reader);
        }
    }
}
