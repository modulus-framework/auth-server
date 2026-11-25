using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

/// <summary>
/// Sets <c>app.organization_id</c> on every connection the stores open, so PostgreSQL row-level security applies to OpenIddict's own queries (ADR-002, second layer behind the EF query filter).
/// OpenIddict's managers read without an explicit transaction, so this is set for the session instead of per transaction (documented deviation from ADR-002 constraint 1, see
/// specs/007-oidc-protocol/tasks.md): Npgsql resets the session when the connection returns to the pool, and the policy treats an empty value as "no organization" (zero rows).
/// With no organization context the value is cleared, never inherited.
/// </summary>
public sealed class OrganizationConnectionInterceptor : DbConnectionInterceptor
{
    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(eventData);
        var organization = (eventData.Context as ProtocolDbContext)?.CurrentOrganization;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT set_config('app.organization_id', @org, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "org";
        parameter.Value = organization?.ToString() ?? string.Empty;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        ConnectionOpenedAsync(connection, eventData).GetAwaiter().GetResult();
}
