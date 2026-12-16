using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// FR-USR-002, AS-USR-52 (gap G-24; owner decision 2026-12-16): empties a self-registered user who never confirmed the address, 7 days after the last 24 hour link ended, so strangers' addresses
/// do not pile up. Only a <c>Pending</c> user with a registration link, no verified address and no invitation qualifies. The hosts may not delete users (FR-FND-009), so the row is overwritten
/// as in account deletion and stays as the tombstone; the address and username are free again. One user per transaction, with one audit event (no address); can be run again. An organization
/// under legal hold is skipped.
/// </summary>
public sealed partial class RegistrationCleanupJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<RegistrationCleanupJob> logger)
{
    /// <summary>How long after its last link ended an unconfirmed registration is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private const string Eligible = """
        u.status = 'Pending'
        AND EXISTS (SELECT 1 FROM users.registration_tokens t WHERE t.user_id = u.id)
        AND NOT EXISTS (SELECT 1 FROM users.registration_tokens t WHERE t.user_id = u.id AND t.expires_at > @cutoff)
        AND NOT EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = u.id AND e.verified_at IS NOT NULL)
        AND NOT EXISTS (SELECT 1 FROM users.invitation_tokens i WHERE i.user_id = u.id)
        """;

    /// <summary>One run over every organization; returns how many registrations were emptied.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var holds = scope.ServiceProvider.GetRequiredService<IOrganizationLegalHold>();
        var removed = 0;
        foreach (var organizationId in await scope.ServiceProvider.GetRequiredService<IOrganizationLister>().ListIdsAsync(cancellationToken))
        {
            try
            {
                if (await holds.IsHeldAsync(organizationId, cancellationToken))
                {
                    continue;
                }

                foreach (var userId in await DueAsync(organizationId, cancellationToken))
                {
                    removed += await EmptyAsync(organizationId, userId, cancellationToken) ? 1 : 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, organizationId, ex.GetType().Name);
            }
        }

        return removed;
    }

    private async Task<List<Guid>> DueAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var scope = Enter(organizationId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(cancellationToken);
        await using var cmd = Command(scope, $"SELECT u.id FROM users.users u WHERE {Eligible} ORDER BY u.created_at LIMIT 500");
        cmd.Parameters.AddWithValue("cutoff", time.GetUtcNow() - Retention);
        var due = new List<Guid>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add(reader.GetGuid(0));
            }
        }

        await unitOfWork.RollbackAsync(cancellationToken);
        return due;
    }

    private async Task<bool> EmptyAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = Enter(organizationId);
        var services = scope.ServiceProvider;
        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            // Claimed again under a lock: a confirmation or a new link that came in since the list was read leaves nothing to do.
            await using (var claim = Command(scope, $"SELECT u.id FROM users.users u WHERE u.id = @u AND {Eligible} FOR UPDATE OF u"))
            {
                claim.Parameters.AddWithValue("u", userId);
                claim.Parameters.AddWithValue("cutoff", now - Retention);
                if (await claim.ExecuteScalarAsync(cancellationToken) is null)
                {
                    await unitOfWork.RollbackAsync(cancellationToken);
                    return false;
                }
            }

            foreach (var sql in UsersPersonalData.Removal.RemoveSql)
            {
                await using var remove = Command(scope, sql);
                remove.Parameters.AddWithValue("u", userId);
                await remove.ExecuteNonQueryAsync(cancellationToken);
            }

            var session = services.GetRequiredService<IDbSession>();
            await AuditOutbox.InsertAsync(session.Connection, session.Transaction!, AuditOutbox.Recorded, organizationId,
                JsonSerializer.Serialize(new { action = "user.register.expire", actor = new { Type = "system", Id = (Guid?)null }, target = new { Type = "user", Id = userId } }), Guid.CreateVersion7().ToString(), now, cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private AsyncServiceScope Enter(Guid organizationId)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        return scope;
    }

    private static NpgsqlCommand Command(AsyncServiceScope scope, string sql)
    {
        var session = scope.ServiceProvider.GetRequiredService<IDbSession>();
        return new NpgsqlCommand(sql, session.Connection, session.Transaction);
    }

    [LoggerMessage(EventId = 43, Level = LogLevel.Warning, Message = "Clean-up of unconfirmed registrations failed in organization {OrganizationId}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string errorType);
}

internal sealed partial class RegistrationCleanupSchedule(RegistrationCleanupJob job, ILogger<RegistrationCleanupSchedule> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // At start, then hourly: the 7 days need no finer timing.
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await job.RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(EventId = 44, Level = LogLevel.Warning, Message = "The clean-up of unconfirmed registrations failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class RegistrationCleanupExtensions
{
    /// <summary>Registers the job, run at start and hourly. Needs persistence, the organization lister and legal hold.</summary>
    public static IServiceCollection AddRegistrationCleanupJob(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RegistrationCleanupJob>();
        services.AddHostedService<RegistrationCleanupSchedule>();
        return services;
    }
}
