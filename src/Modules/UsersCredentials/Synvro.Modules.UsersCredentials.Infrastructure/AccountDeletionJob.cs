using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// FR-USR-009, AS-USR-50: removes the personal data of people whose 14 days have passed, one person per transaction, and can be run again. A legal hold on the organization keeps its requests
/// waiting, and so does being the only owner or holding a platform role by then. A module whose step is missing stops the run: half a deletion is worse than a late one.
/// </summary>
public sealed partial class AccountDeletionJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<AccountDeletionJob> logger)
{
    /// <summary>The steps a deletion needs, by name.</summary>
    private static readonly string[] Required = ["authenticator", "roles", "sessions", "consents", "memberships", "protocol", "account"];

    /// <summary>One run over every organization; returns how many accounts were deleted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var holds = scope.ServiceProvider.GetRequiredService<IOrganizationLegalHold>();
        var deleted = 0;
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
                    deleted += await DeleteAsync(organizationId, userId, cancellationToken) ? 1 : 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, organizationId, ex.GetType().Name);
            }
        }

        return deleted;
    }

    private async Task<List<Guid>> DueAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var scope = Enter(organizationId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(cancellationToken);
        await using var cmd = Command(scope, "SELECT user_id FROM users.deletion_requests WHERE cancelled_at IS NULL AND completed_at IS NULL AND scheduled_for <= @now ORDER BY scheduled_for LIMIT 500");
        cmd.Parameters.AddWithValue("now", time.GetUtcNow());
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

    private async Task<bool> DeleteAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = Enter(organizationId);
        var services = scope.ServiceProvider;
        var steps = services.GetServices<PersonalDataStep>().ToList();
        var missing = Required.Except(steps.Select(s => s.Name), StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException("Account deletion has no step for: " + string.Join(", ", missing));
        }

        foreach (var source in services.GetServices<IPlatformAdminRoleSource>())
        {
            if (await source.RoleOfAsync(organizationId, userId, cancellationToken) is not null)
            {
                LogWaiting(logger, organizationId, userId, "account.platform_admin");
                return false;
            }
        }

        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var another = await services.GetRequiredService<LastOwnerGuard>().EnsureAnotherOwnerAsync(organizationId, userId, cancellationToken);
            if (another.IsFailure)
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                LogWaiting(logger, organizationId, userId, another.Error.Code);
                return false;
            }

            var now = time.GetUtcNow();
            // Claimed first: a cancellation or another run that came in between leaves nothing to do.
            await using (var claim = Command(scope, "UPDATE users.deletion_requests SET completed_at = @now WHERE user_id = @u AND cancelled_at IS NULL AND completed_at IS NULL AND scheduled_for <= @now"))
            {
                claim.Parameters.AddWithValue("u", userId);
                claim.Parameters.AddWithValue("now", now);
                if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    await unitOfWork.RollbackAsync(cancellationToken);
                    return false;
                }
            }

            // The account itself last: the other steps do not depend on it, and it is what marks the person gone.
            foreach (var sql in steps.OrderBy(s => s.Name == "account").SelectMany(s => s.RemoveSql))
            {
                await using var remove = Command(scope, sql);
                remove.Parameters.AddWithValue("u", userId);
                await remove.ExecuteNonQueryAsync(cancellationToken);
            }

            var session = services.GetRequiredService<IDbSession>();
            var correlationId = Guid.CreateVersion7().ToString();
            await AuditOutbox.InsertAsync(session.Connection, session.Transaction, AuditOutbox.Recorded, organizationId,
                JsonSerializer.Serialize(new { action = "user.delete", actor = new { Type = "system", Id = (Guid?)null }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
            await StoreEvents.AppendAsync(session.Connection, session.Transaction, UserEventTypes.Deleted, organizationId, new EventActor("system", null), new UserDeleted(userId), correlationId, now, cancellationToken);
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

    [LoggerMessage(EventId = 40, Level = LogLevel.Warning, Message = "Account deletion failed in organization {OrganizationId}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 41, Level = LogLevel.Warning, Message = "Account deletion of user {UserId} in organization {OrganizationId} waits: {Reason}")]
    private static partial void LogWaiting(ILogger logger, Guid organizationId, Guid userId, string reason);
}

internal sealed partial class AccountDeletionSchedule(AccountDeletionJob job, ILogger<AccountDeletionSchedule> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // At start, then hourly: a deletion that came due while the Worker was down does not wait another hour.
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

    [LoggerMessage(EventId = 42, Level = LogLevel.Warning, Message = "The account deletion run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class AccountDeletionExtensions
{
    /// <summary>Registers the job, run at start and hourly. Needs persistence, the personal data steps, the organization lister and legal hold, and the owner and platform directories.</summary>
    public static IServiceCollection AddAccountDeletionJob(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IActiveUserDirectory, PostgresActiveUserDirectory>();
        services.TryAddScoped<LastOwnerGuard>();
        services.AddSingleton<AccountDeletionJob>();
        services.AddHostedService<AccountDeletionSchedule>();
        return services;
    }
}
