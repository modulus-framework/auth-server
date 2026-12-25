using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// FR-AUD-004: applies every organization's policy, a batch per transaction. What may go is decided in the database (<c>audit.apply_retention</c>): this signs in as
/// <c>synvro_retention</c>, which can ask for that and cannot delete a record itself.
/// </summary>
public sealed partial class AuditRetention(NpgsqlDataSource retention, ILogger<AuditRetention>? logger = null, int batch = 5000)
{
    /// <returns>How many records and security events were removed.</returns>
    public async Task<long> RunAsync(CancellationToken cancellationToken)
    {
        var organizations = new List<Guid>();
        await using (var list = retention.CreateCommand("SELECT organization_id FROM audit_retention.policies"))
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                organizations.Add(reader.GetGuid(0));
            }
        }

        long total = 0;
        foreach (var organization in organizations)
        {
            try
            {
                total += await ApplyAsync(organization, cancellationToken);
            }
            catch (NpgsqlException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One organization's failure does not stop the others.
                if (logger is not null)
                {
                    LogFailed(logger, organization, ex.GetType().Name);
                }
            }
        }

        return total;
    }

    private async Task<long> ApplyAsync(Guid organization, CancellationToken cancellationToken)
    {
        long total = 0;
        while (true)
        {
            long events, security;
            bool broken;
            await using (var command = retention.CreateCommand("SELECT removed_events, removed_security, broken FROM audit.apply_retention(@organization, @batch)"))
            {
                command.Parameters.AddWithValue("organization", organization);
                command.Parameters.AddWithValue("batch", batch);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                (events, security, broken) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetBoolean(2));
            }

            total += events + security;
            if (broken && logger is not null)
            {
                LogBroken(logger, organization);
            }

            if (events < batch && security < batch)
            {
                return total;
            }
        }
    }

    [LoggerMessage(EventId = 73, Level = LogLevel.Error, Message = "Audit retention of organization {Organization} failed: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organization, string errorType);

    [LoggerMessage(EventId = 74, Level = LogLevel.Critical, Message = "Audit retention removed no records of organization {Organization}: its chain does not verify")]
    private static partial void LogBroken(ILogger logger, Guid organization);
}

/// <summary>The Worker job: at start, then every hour.</summary>
internal sealed partial class AuditRetentionService(AuditRetention retention, ILogger<AuditRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await retention.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 75, Level = LogLevel.Error, Message = "Audit retention did not run: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}
