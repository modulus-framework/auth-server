using System.Data.Common;
using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <inheritdoc cref="IOrganizationOwnerInvitations"/>
public sealed class PostgresOrganizationOwnerInvitations(NpgsqlDataSource dataSource) : IOrganizationOwnerInvitations
{
    public async Task<OpenOwnerInvitation?> FindOpenAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        // Like the other readers of the tenant root: platform role in a READ ONLY transaction.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT i.request_id, i.email, o.issuer FROM organizations.owner_invitations i JOIN organizations.organizations o ON o.id = i.organization_id WHERE i.organization_id = @id AND i.accepted_at IS NULL AND o.status = 'Active'",
            connection,
            transaction);
        query.Parameters.AddWithValue("id", organizationId);
        await using var r = await query.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new OpenOwnerInvitation(r.GetGuid(0), r.GetString(1), new Uri(r.GetString(2))) : null;
    }

    public async Task<bool> TryAcceptAsync(DbTransaction transaction, Guid organizationId, Guid requestId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        // One conditional update: a concurrent resend or replacement holds the row lock, and after it commits the request id no longer matches.
        await using var command = new NpgsqlCommand(
            "UPDATE organizations.owner_invitations SET accepted_user_id = @user, accepted_at = @now, email = NULL, updated_at = @now WHERE organization_id = @org AND request_id = @request AND accepted_at IS NULL",
            (NpgsqlConnection)transaction.Connection!,
            (NpgsqlTransaction)transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
