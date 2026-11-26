using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.session.absoluteLifetimeMinutes</c> as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers.</summary>
public sealed class PostgresOrganizationSessionPolicy(NpgsqlDataSource dataSource, PlatformCeilings ceilings) : IOrganizationSessionPolicy
{
    public async Task<TimeSpan> AbsoluteLifetimeAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{session,absoluteLifetimeMinutes}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        var minutes = await query.ExecuteScalarAsync(cancellationToken) switch
        {
            DBNull => IOrganizationSessionPolicy.DefaultAbsoluteMinutes, // never chosen
            string value when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var chosen) && chosen > 0 => chosen,
            _ => throw new InvalidOperationException("The organization or its session setting could not be read."), // no such organization (null) or a value that is not a positive whole number
        };
        return TimeSpan.FromMinutes(Math.Min(minutes, ceilings.MaxSessionLifetimeMinutes));
    }
}
