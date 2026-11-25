using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>Writes one event into <c>core.outbox_messages</c> as <c>synvro_app</c> with <c>app.organization_id</c> set for the transaction, so the row-level security policy of the table applies.</summary>
public sealed class PostgresOrganizationEventPublisher(NpgsqlDataSource dataSource) : IOrganizationEventPublisher
{
    public async Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var organization = envelope.OrganizationId?.Value ?? throw new ArgumentException("An organization event needs an organization id.", nameof(envelope));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", connection, transaction))
        {
            scope.Parameters.AddWithValue("o", organization.ToString());
            await scope.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            connection,
            transaction);
        insert.Parameters.AddWithValue("id", envelope.Id);
        insert.Parameters.AddWithValue("org", organization);
        insert.Parameters.AddWithValue("type", envelope.Type);
        insert.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { actor = envelope.Actor, data = envelope.Data }));
        insert.Parameters.AddWithValue("cid", envelope.CorrelationId);
        insert.Parameters.AddWithValue("at", envelope.OccurredAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
