using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;

/// <summary>Persistence of <c>platform.feature_flags</c>, in the caller's transaction; the implementation enters PlatformScope itself. Nothing is cached, so every instance reads what was last committed.</summary>
public interface IFeatureFlagStore
{
    /// <summary>Flags in key order, those after <paramref name="afterKey"/>.</summary>
    Task<IReadOnlyList<FeatureFlagDto>> ListAsync(string? afterKey, int limit, CancellationToken cancellationToken);

    /// <summary>Makes <paramref name="flags"/> the whole set. Concurrent replacements run one after the other.</summary>
    Task ReplaceAsync(IReadOnlyList<FeatureFlagDto> flags, Guid? updatedBy, CancellationToken cancellationToken);
}

internal static partial class FeatureFlagRules
{
    public const int MaxFlags = 100;
    public const int MaxDescriptionLength = 200;

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]{0,63}\z")]
    private static partial Regex Key();

    public static Result<IReadOnlyList<FeatureFlagDto>> Check(IReadOnlyList<FeatureFlagInput?>? inputs)
    {
        if (inputs is null || inputs.Count > MaxFlags)
        {
            return Invalid($"A list of at most {MaxFlags} flags is required.");
        }

        var flags = new List<FeatureFlagDto>(inputs.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            if (input is not { Key: { } key, Enabled: { } enabled } || !Key().IsMatch(key))
            {
                return Invalid("Each flag needs 'enabled' and a 'key' of 1 to 64 characters: a lower-case letter, then lower-case letters, digits, '.', '_' or '-'.");
            }

            if (input.Description?.Length > MaxDescriptionLength || input.Description?.Contains('\0', StringComparison.Ordinal) == true)
            {
                return Invalid($"A description is at most {MaxDescriptionLength} characters.");
            }

            if (!keys.Add(key))
            {
                return Invalid("A key appears more than once.");
            }

            flags.Add(new FeatureFlagDto(key, enabled, input.Description));
        }

        return Result.Success<IReadOnlyList<FeatureFlagDto>>(flags);
    }

    private static Result<IReadOnlyList<FeatureFlagDto>> Invalid(string message) => Result.Failure<IReadOnlyList<FeatureFlagDto>>(Error.Validation("platform.feature_flags_invalid", message));
}

/// <summary>
/// FR-API-006: replace the platform's feature flags (<c>platform.settings.update</c>, platform callers only), audited. The answer is the whole set, which is small enough for one page.
/// </summary>
public sealed record PutFeatureFlagsCommand(IReadOnlyList<FeatureFlagInput?>? Flags) : ICommand<FeatureFlagPage>, IPermissionGuarded, IAuditedCommand<FeatureFlagPage>
{
    string IPermissionGuarded.Permission => "platform.settings.update";

    string IAuditedCommand.AuditAction => "platform.feature_flags.update";

    AuditDetails IAuditedCommand<FeatureFlagPage>.Audit(FeatureFlagPage response, OrganizationId? organization) => AuditDetails.NoTarget;

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class PutFeatureFlagsHandler(IFeatureFlagStore store, IPlatformCaller platform, ICurrentActor actor) : ICommandHandler<PutFeatureFlagsCommand, FeatureFlagPage>
{
    public async Task<Result<FeatureFlagPage>> HandleAsync(PutFeatureFlagsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<FeatureFlagPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var flags = FeatureFlagRules.Check(command.Flags);
        if (flags.IsFailure)
        {
            return Result.Failure<FeatureFlagPage>(flags.Error);
        }

        await store.ReplaceAsync(flags.Value, actor.Actor.Id, cancellationToken);
        return Result.Success(new FeatureFlagPage(await store.ListAsync(null, FeatureFlagRules.MaxFlags, cancellationToken), null));
    }
}

/// <summary>
/// Read side (<c>platform.settings.read</c>, platform callers only). The permission alone never opens it: an organization can assign the built-in <c>auditor</c> role, which carries it (BR-019).
/// </summary>
public sealed class FeatureFlagQueries(IFeatureFlagStore store, IPermissionAuthorizer authorizer, IPlatformCaller platform, IUnitOfWork unitOfWork)
{
    public async Task<Result<FeatureFlagPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("platform.settings.read", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<FeatureFlagPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        string? after = null;
        if (cursor is not null)
        {
            if (!Base64Url.IsValid(cursor))
            {
                return Result.Failure<FeatureFlagPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
        }

        var size = Math.Clamp(limit ?? 50, 1, 200);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            // One more than asked for says whether there is a further page.
            var flags = await store.ListAsync(after, size + 1, cancellationToken);
            return Result.Success(flags.Count > size
                ? new FeatureFlagPage([.. flags.Take(size)], Base64Url.EncodeToString(Encoding.UTF8.GetBytes(flags[size - 1].Key)))
                : new FeatureFlagPage(flags, null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
