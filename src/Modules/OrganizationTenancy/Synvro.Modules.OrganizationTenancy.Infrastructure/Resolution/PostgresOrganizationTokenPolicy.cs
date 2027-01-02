using System.Globalization;
using Npgsql;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.tokens</c> as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers.</summary>
public sealed class PostgresOrganizationTokenPolicy(NpgsqlDataSource dataSource) : IOrganizationTokenPolicy
{
    public async Task<TokenLifetimes> ReadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT settings_jsonb #>> '{tokens,accessTokenMinutes}', settings_jsonb #>> '{tokens,idTokenMinutes}', settings_jsonb #>> '{tokens,refreshTokenMinutes}' FROM organizations.organizations WHERE id = @id",
            connection,
            transaction);
        query.Parameters.AddWithValue("id", organizationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The organization or its token settings could not be read."); // no such organization: fail closed
        }

        // A stored value that is not understood is an error, never "not chosen": a shorter lifetime someone set must not silently stop holding.
        int? Minutes(int column) => reader.IsDBNull(column)
            ? null
            : int.TryParse(reader.GetString(column), NumberStyles.None, CultureInfo.InvariantCulture, out var chosen) && chosen > 0
                ? chosen
                : throw new InvalidOperationException("The organization or its token settings could not be read.");

        return new TokenLifetimes(Minutes(0), Minutes(1), Minutes(2));
    }
}
