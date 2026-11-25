using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.registration.invitationLifetimeDays</c> as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers.</summary>
public sealed class PostgresOrganizationInvitationPolicy(NpgsqlDataSource dataSource) : IOrganizationInvitationPolicy
{
    public async Task<TimeSpan> LifetimeAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{registration,invitationLifetimeDays}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        var value = await query.ExecuteScalarAsync(cancellationToken) as string;
        var days = int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed is >= IOrganizationInvitationPolicy.MinDays and <= IOrganizationInvitationPolicy.MaxDays
            ? parsed
            : IOrganizationInvitationPolicy.DefaultDays;
        return TimeSpan.FromDays(days);
    }
}
