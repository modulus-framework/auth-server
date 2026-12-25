using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// How long a client's address is kept (decided 2026-11-27, spec 015 section 9): one setting for the whole platform. 90 days is an engineering default, not a legal finding.
/// </summary>
public sealed class ClientAddressRetentionOptions
{
    public const string Section = "Audit:ClientAddresses";

    [Range(30, 365)]
    public int RetentionDays { get; set; } = 90;
}

/// <summary>
/// Deletes every client address older than the period, with its record's random value (FR-AUD-001). The record stays and its chain still verifies; nothing then says what the address
/// was. It needs the connection of <c>synvro_retention</c>, which can read and delete addresses and cannot touch the chain: the role of the application cannot delete one. The run covers
/// every organization and writes no audit record.
/// </summary>
public sealed partial class ClientAddressRetention(
    NpgsqlDataSource retention, ClientAddressRetentionOptions options, AuditMetrics metrics, TimeProvider time, ILogger<ClientAddressRetention> logger, int batchSize = 5000)
{
    // No FOR UPDATE: it would need the right to change addresses, which the role does not have. Two workers deleting the same rows is harmless.
    private const string DeleteSql =
        "DELETE FROM audit.event_addresses WHERE event_id IN (SELECT event_id FROM audit.event_addresses WHERE occurred_at < @cutoff AND (organization_id IS NULL OR NOT audit.on_hold(organization_id)) ORDER BY occurred_at LIMIT @batch)";

    /// <returns>How many addresses were deleted. Throws when the run could not finish; what earlier batches deleted stays deleted.</returns>
    public async Task<long> RunAsync(CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow().AddDays(-options.RetentionDays);
        long total = 0;
        int deleted;
        do
        {
            // Each batch commits by itself.
            await using var command = retention.CreateCommand(DeleteSql);
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch", batchSize);
            deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
            metrics.AddressesDeleted(deleted);
        }
        while (deleted >= batchSize);

        metrics.AddressRetentionRan(time.GetUtcNow());
        LogDone(logger, total, options.RetentionDays);
        return total;
    }

    [LoggerMessage(EventId = 71, Level = LogLevel.Information, Message = "Client address retention: deleted {Deleted} addresses older than {RetentionDays} days")]
    private static partial void LogDone(ILogger logger, long deleted, int retentionDays);
}

/// <summary>The Worker job: at start, then every hour.</summary>
internal sealed partial class ClientAddressRetentionService(ClientAddressRetention retention, ILogger<ClientAddressRetentionService> logger) : BackgroundService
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

    [LoggerMessage(EventId = 72, Level = LogLevel.Error, Message = "Client addresses past their period were not deleted: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}
