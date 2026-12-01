using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.password</c>, the slug and the name as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers.</summary>
public sealed class PostgresOrganizationPasswordPolicy(NpgsqlDataSource dataSource, PlatformCeilings ceilings) : IOrganizationPasswordPolicy
{
    /// <summary><c>ExpiryDays</c> is the stored JSON as written, so that a text, a fraction or null can be told from a whole number.</summary>
    private sealed record Stored(string? MinimumLength, string? HistoryCount, string Slug, string Name, string? ExpiryDays);

    public int PlatformMinimumLength => Math.Max(IOrganizationPasswordPolicy.Floor, ceilings.MinPasswordLength);

    public async Task<int> MinimumLengthAsync(Guid organizationId, CancellationToken cancellationToken) =>
        Minimum(await ReadAsync(organizationId, cancellationToken));

    public async Task<OrganizationPasswordRules> RulesAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var stored = await ReadAsync(organizationId, cancellationToken);
        var history = Math.Clamp(Number(stored.HistoryCount) ?? IOrganizationPasswordPolicy.HistoryFloor, IOrganizationPasswordPolicy.HistoryFloor, IOrganizationPasswordPolicy.HistoryCeiling);
        return new OrganizationPasswordRules(Minimum(stored), history, [stored.Slug, stored.Name]);
    }

    public async Task<int?> ExpiryDaysAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var stored = await ReadAsync(organizationId, cancellationToken);
        if (stored.ExpiryDays is null || stored.Slug == Application.Create.OrganizationCreator.PlatformSlug)
        {
            return null;
        }

        return Number(stored.ExpiryDays) is { } days && days is >= IOrganizationPasswordPolicy.ExpiryMinDays and <= IOrganizationPasswordPolicy.ExpiryMaxDays
            ? days
            : throw new InvalidOperationException("The password expiry of the organization is not valid.");
    }

    private int Minimum(Stored stored) => Math.Max(PlatformMinimumLength, Number(stored.MinimumLength) ?? PlatformMinimumLength);

    /// <summary>Null when the setting was never chosen.</summary>
    private static int? Number(string? value) =>
        value is null ? null
        : int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var chosen) ? chosen
        : throw new InvalidOperationException("A password setting of the organization is not a whole number.");

    private async Task<Stored> ReadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{password,minLength}', settings_jsonb #>> '{password,historyCount}', slug, name, (settings_jsonb #> '{password,expiryDays}')::text FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new Stored(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4))
            : throw new InvalidOperationException("The organization could not be read.");
    }
}
