using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>
/// Host resolution reads <c>organizations</c> and <c>organization_domains</c> as <c>synvro_platform</c> inside a <b>READ ONLY</b> transaction (data-model.md): the database itself
/// refuses any write on this path. Resolution is hot-path and not a privileged command, so it does not write an audit entry per request (unlike PlatformScope entries for changes).
/// </summary>
public sealed class PostgresOrganizationDirectory(NpgsqlDataSource dataSource) : IOrganizationDirectory
{
    public async Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            """
            SELECT o.id, o.slug, o.issuer, o.status
            FROM organizations.organization_domains d
            JOIN organizations.organizations o ON o.id = d.organization_id
            WHERE d.hostname = @hostname
            """,
            connection,
            transaction);
        query.Parameters.AddWithValue("hostname", hostname);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ResolvedOrganization(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }
}
