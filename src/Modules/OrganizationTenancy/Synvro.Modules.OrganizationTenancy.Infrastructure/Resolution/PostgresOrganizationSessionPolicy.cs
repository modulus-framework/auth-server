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

    public async Task<TimeSpan?> IdleTimeoutAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{session,idleTimeoutMinutes}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        return await query.ExecuteScalarAsync(cancellationToken) switch
        {
            DBNull => null, // never chosen
            string value when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes > 0
                => TimeSpan.FromMinutes(Math.Min(minutes, ceilings.MaxSessionLifetimeMinutes)),
            _ => throw new InvalidOperationException("The organization or its session setting could not be read."), // no such organization or a value that is not a positive whole number
        };
    }

    public async Task<ConcurrentSessionLimit?> ConcurrentLimitAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{session,maxConcurrentSessions}', settings_jsonb #>> '{session,concurrentSessionStrategy}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The organization or its session setting could not be read."); // no such organization: fail closed
        }

        if (reader.IsDBNull(0))
        {
            return null; // no limit chosen
        }

        // A stored value that is not understood is an error, never "no limit": a limit someone set must not silently stop holding.
        if (!int.TryParse(reader.GetString(0), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var max) || max is < 1 or > ConcurrentSessionLimit.MaxAllowed)
        {
            throw new InvalidOperationException("The organization or its session setting could not be read.");
        }

        var strategy = reader.IsDBNull(1) ? ConcurrentSessionLimit.EvictOldestName : reader.GetString(1);
        return strategy switch
        {
            ConcurrentSessionLimit.EvictOldestName => new ConcurrentSessionLimit(max, ConcurrentSessionStrategy.EvictOldest),
            ConcurrentSessionLimit.BlockName => new ConcurrentSessionLimit(max, ConcurrentSessionStrategy.Block),
            _ => throw new InvalidOperationException("The organization or its session setting could not be read."),
        };
    }
}
