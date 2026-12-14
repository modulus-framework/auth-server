using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>Persistence of deletion requests. Every call takes part in the caller's unit of work.</summary>
public interface IAccountDeletionStore
{
    Task<PendingDeletion?> FindPendingAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Stores the request with its audit record and <c>user.deletion_requested</c>.</summary>
    Task AddAsync(Guid organizationId, Guid userId, PendingDeletion pending, string correlationId, CancellationToken cancellationToken);

    /// <summary>Cancels a pending request, with its audit record. Nothing happens without one.</summary>
    Task CancelAsync(Guid organizationId, Guid userId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

/// <summary>Persistence of data exports. Each call is its own transaction in one organization.</summary>
public interface IDataExportStore
{
    /// <summary>Records a request with its audit record; false when <paramref name="limit"/> were made since <paramref name="since"/>.</summary>
    Task<bool> AddAsync(Guid organizationId, Guid userId, Guid exportId, DateTimeOffset now, DateTimeOffset expiresAt, int limit, DateTimeOffset since, string correlationId, CancellationToken cancellationToken);

    /// <summary>The document of a live export of this person, built now, with its audit record; null otherwise.</summary>
    Task<string?> BuildAsync(Guid organizationId, Guid userId, Guid exportId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// FR-USR-009, the request (accepted proposal 2026-12-14): the password again and, with an authenticator, a code; 14 days until anything is removed; every other session and token ends now.
/// The only owner and a platform administrator are refused, as for any other way out.
/// </summary>
public sealed class AccountDeletionService(
    IAccountDeletionStore store,
    IPasswordChangeStore passwords,
    ILoginStore logins,
    IPasswordHasher hasher,
    IEnumerable<IPlatformAdminRoleSource> platformRoles,
    LastOwnerGuard owners,
    IUnitOfWork unitOfWork,
    ISessionRotation sessions,
    IUserTokenRevoker tokens,
    TimeProvider time,
    ICorrelationContext correlation) : IAccountDeletionPort
{
    public static readonly TimeSpan Grace = TimeSpan.FromDays(14);

    public async Task<Result<PendingDeletion>> RequestAsync(Guid organizationId, Guid userId, Guid keepSessionId, bool confirm, string? currentPassword, Func<CancellationToken, Task<Result>> secondStep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secondStep);
        if (!confirm)
        {
            return Result.Failure<PendingDeletion>(Error.Validation("validation.failed", "Confirm that the account is to be deleted."));
        }

        // Microseconds are what the database keeps: the dates answered now are the ones read later.
        var now = time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (await CurrentPassword.CheckAsync(passwords, logins, hasher, organizationId, userId, currentPassword, browser: null, now, cancellationToken) is null)
        {
            return Result.Failure<PendingDeletion>(Error.Validation("user.current_password_wrong", "The current password is not correct, or using it is temporarily locked."));
        }

        foreach (var source in platformRoles)
        {
            if (await source.RoleOfAsync(organizationId, userId, cancellationToken) is not null)
            {
                return Result.Failure<PendingDeletion>(Error.Conflict("account.platform_admin", "A platform administrator cannot delete their account. Another platform administrator has to remove the role first."));
            }
        }

        PendingDeletion pending;
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var another = await owners.EnsureAnotherOwnerAsync(organizationId, userId, cancellationToken);
            var proven = another.IsFailure ? another : await secondStep(cancellationToken);
            if (proven.IsFailure)
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return Result.Failure<PendingDeletion>(proven.Error);
            }

            if (await store.FindPendingAsync(userId, cancellationToken) is { } existing)
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return Result.Success(existing);
            }

            pending = new PendingDeletion(now, now + Grace);
            await store.AddAsync(organizationId, userId, pending, correlation.Id, cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        // The request is stored, so a closed connection must not stop this.
        await sessions.RevokeOthersForUserAsync(organizationId, userId, keepSessionId, CancellationToken.None);
        await tokens.RevokeForUserExceptSessionAsync(organizationId, userId, keepSessionId, CancellationToken.None);
        return Result.Success(pending);
    }

    public async Task<PendingDeletion?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindPendingAsync(userId, cancellationToken);
        }
        finally
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
        }
    }

    public async Task CancelAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            await store.CancelAsync(organizationId, userId, time.GetUtcNow(), correlation.Id, cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}

/// <summary>FR-USR-009, the export: at most five requests a day, each downloadable for 24 hours by the person who asked.</summary>
public sealed class DataExportService(IDataExportStore store, TimeProvider time, ICorrelationContext correlation) : IDataExportPort
{
    private const int PerDay = 5;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public async Task<Result<Guid>> RequestAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var id = Guid.CreateVersion7();
        return await store.AddAsync(organizationId, userId, id, now, now + Lifetime, PerDay, now - TimeSpan.FromDays(1), correlation.Id, cancellationToken)
            ? Result.Success(id)
            : Result.Failure<Guid>(Error.RateLimited("rate_limit.exceeded", "Too many exports today. Try again tomorrow."));
    }

    public async Task<Result<string>> BuildAsync(Guid organizationId, Guid userId, Guid exportId, CancellationToken cancellationToken) =>
        await store.BuildAsync(organizationId, userId, exportId, time.GetUtcNow(), correlation.Id, cancellationToken) is { } document
            ? Result.Success(document)
            : Result.Failure<string>(Error.NotFound("user.export_not_found", "There is no such export, or it has expired."));
}

/// <summary>AS-USR-47: tells the user when their account will be deleted and how to stop it. Built from <c>user.deletion_requested</c>.</summary>
public sealed class DeletionRequestedNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.deletion-requested-notice";

    public string EventType => UserEventTypes.DeletionRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<UserDeletionRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await contacts.FindAsync(organization, data.UserId, cancellationToken) is not { } contact)
        {
            return;
        }

        var text = "Deletion of your account was requested by someone who was signed in to it, and your other sessions were ended. It will be deleted after "
            + data.ScheduledFor.ToString("u", CultureInfo.InvariantCulture)
            + ". To stop it, sign in to the account portal and cancel. If you did not ask for this, cancel, change your password and tell your administrator. The request was made";
        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, "deletion-requested:" + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["event"] = text,
                ["time"] = message.OccurredAt.ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
