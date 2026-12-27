using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary><c>api.report_jobs</c> of the current organization.</summary>
public sealed class PostgresReportStore(IDbSession session) : IReportStore
{
    public async Task<int> CountLiveAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var exclusive = Command("SELECT pg_advisory_xact_lock(hashtextextended('report_jobs:' || @organization::text, 0))"))
        {
            exclusive.Parameters.AddWithValue("organization", organization);
            await exclusive.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = Command("SELECT count(*) FROM api.report_jobs WHERE organization_id = @organization AND expires_at > @now AND status IN ('Queued', 'Running', 'Completed')");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("now", now);
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task AddAsync(NewReportJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var command = Command(
            "INSERT INTO api.report_jobs (id, organization_id, report_type, format, filters_jsonb, status, requested_by, requested_at, expires_at) VALUES (@id, @organization, @type, @format, @filters, 'Queued', @by, @at, @expires)");
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("organization", job.OrganizationId);
        command.Parameters.AddWithValue("type", job.Type);
        command.Parameters.AddWithValue("format", job.Format);
        command.Parameters.AddWithValue("filters", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(job.Filters));
        command.Parameters.AddWithValue("by", job.RequestedBy);
        command.Parameters.AddWithValue("at", job.RequestedAt);
        command.Parameters.AddWithValue("expires", job.ExpiresAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ReportJob?> FindAsync(Guid organization, Guid id, bool forDownload, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT report_type, format, status, expires_at FROM api.report_jobs WHERE organization_id = @organization AND id = @id" + (forDownload ? " FOR UPDATE" : string.Empty));
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ReportJob(id, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }

    public async Task<byte[]?> TakeContentAsync(Guid organization, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The row is locked by FindAsync, so what is read here is what the update removes.
        byte[]? content;
        await using (var read = Command("SELECT content FROM api.report_jobs WHERE organization_id = @organization AND id = @id AND status = 'Completed'"))
        {
            read.Parameters.AddWithValue("organization", organization);
            read.Parameters.AddWithValue("id", id);
            content = await read.ExecuteScalarAsync(cancellationToken) as byte[];
        }

        if (content is not null)
        {
            await using var taken = Command("UPDATE api.report_jobs SET status = 'Expired', content = NULL, downloaded_at = @now WHERE organization_id = @organization AND id = @id");
            taken.Parameters.AddWithValue("organization", organization);
            taken.Parameters.AddWithValue("id", id);
            taken.Parameters.AddWithValue("now", now);
            await taken.ExecuteNonQueryAsync(cancellationToken);
        }

        return content;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
