using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

public sealed class PostgresAuditExportStore(IDbSession session) : IAuditExportStore
{
    public async Task<int> CountLiveAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT pg_advisory_xact_lock(hashtextextended('audit.export:' || @organization::text, 0)); SELECT count(*)::int FROM audit_export.jobs WHERE organization_id = @organization AND expires_at > @now");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetInt32(0);
    }

    public async Task AddAsync(NewExportJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var command = Command(
            """
            INSERT INTO audit_export.jobs (id, organization_id, requested_by, format, range_from, range_to, actor, target, action, outcome, correlation_id, status, created_at, expires_at)
            VALUES (@id, @organization, @by, @format, @from, @to, @actor, @target, @action, @outcome, @correlation, 'Queued', @created, @expires)
            """);
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("organization", job.OrganizationId);
        command.Parameters.AddWithValue("by", job.RequestedBy);
        command.Parameters.AddWithValue("format", job.Format);
        command.Parameters.AddWithValue("from", job.Filter.From!.Value.ToUniversalTime());
        command.Parameters.AddWithValue("to", job.Filter.To!.Value.ToUniversalTime());
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Uuid, (object?)job.Filter.Actor ?? DBNull.Value);
        command.Parameters.AddWithValue("target", NpgsqlDbType.Text, (object?)job.Filter.Target ?? DBNull.Value);
        command.Parameters.AddWithValue("action", NpgsqlDbType.Text, (object?)job.Filter.Action ?? DBNull.Value);
        command.Parameters.AddWithValue("outcome", NpgsqlDbType.Text, (object?)job.Filter.Outcome ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation", NpgsqlDbType.Text, (object?)job.Filter.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("created", job.CreatedAt.ToUniversalTime());
        command.Parameters.AddWithValue("expires", job.ExpiresAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ExportJob?> FindAsync(Guid organization, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT status, format, expires_at FROM audit_export.jobs WHERE organization_id = @organization AND id = @id");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ExportJob(id, reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)) : null;
    }

    public async Task<byte[]?> ContentAsync(Guid organization, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT content FROM audit_export.jobs WHERE organization_id = @organization AND id = @id");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
