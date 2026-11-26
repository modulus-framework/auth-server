using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.password.minLength</c> as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers.</summary>
public sealed class PostgresOrganizationPasswordPolicy(NpgsqlDataSource dataSource, PlatformCeilings ceilings) : IOrganizationPasswordPolicy
{
    public int PlatformMinimumLength => Math.Max(IOrganizationPasswordPolicy.Floor, ceilings.MinPasswordLength);

    public async Task<int> MinimumLengthAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{password,minLength}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        return await query.ExecuteScalarAsync(cancellationToken) switch
        {
            DBNull => PlatformMinimumLength, // never chosen
            string value when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var chosen) => Math.Max(PlatformMinimumLength, chosen),
            _ => throw new InvalidOperationException("The organization or its password setting could not be read."), // no such organization (null) or a value that is not a whole number
        };
    }
}
