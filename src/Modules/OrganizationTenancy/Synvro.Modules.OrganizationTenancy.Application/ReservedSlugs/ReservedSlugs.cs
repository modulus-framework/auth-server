using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;

/// <summary>
/// Slugs the platform itself depends on (hostnames and paths of the platform surface). They are seeded by the migration and can never be removed from the reserved list,
/// even by the platform owner: freeing <c>auth</c> or <c>scim</c> would let an organization claim a name the platform uses.
/// </summary>
public static class ProtectedSlugs
{
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "auth", "admin", "api", "www", "platform", "console", "account", "static", "assets", "connect", "health", "metrics", "scim", "saml",
    };
}

public static partial class ReservedSlugRules
{
    public const int MaxEntries = 1000;

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,30}[a-z0-9])?$", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex Shape();

    public static bool IsValidShape(string? slug) => slug is not null && Shape().IsMatch(slug);
}

/// <summary>FR-RLM-008: replace the reserved list. Platform owner only, step-up, audited. Protected platform slugs must stay in the list.</summary>
public sealed record ReplaceReservedSlugsCommand(IReadOnlyList<ReservedSlugDto>? Slugs, string? IfMatch = null)
    : ICommand<IReadOnlyList<ReservedSlugDto>>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<IReadOnlyList<ReservedSlugDto>>
{
    string IPermissionGuarded.Permission => "platform.reserved_slugs.manage";

    string IAuditedCommand.AuditAction => "organization.reserved_slugs.replace";

    AuditDetails IAuditedCommand<IReadOnlyList<ReservedSlugDto>>.Audit(IReadOnlyList<ReservedSlugDto> response, OrganizationId? organization) => AuditDetails.NoTarget;

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public static class ReservedSlugVersion
{
    /// <summary>What <see cref="ContentVersion"/> fingerprints; the time is compared as an instant.</summary>
    public static IEnumerable<string> Entries(IEnumerable<ReservedSlugDto> slugs) =>
        slugs.Select(s => string.Join('\u001f', s.Slug, s.Reason, s.ReservedUntil?.UtcTicks / TimeSpan.TicksPerMicrosecond));
}

public sealed class ReplaceReservedSlugsHandler(IOrganizationRepository repository)
    : ICommandHandler<ReplaceReservedSlugsCommand, IReadOnlyList<ReservedSlugDto>>
{
    public async Task<Result<IReadOnlyList<ReservedSlugDto>>> HandleAsync(ReplaceReservedSlugsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Slugs is null || command.Slugs.Count > ReservedSlugRules.MaxEntries)
        {
            return Result.Failure<IReadOnlyList<ReservedSlugDto>>(Error.Validation("reserved_slugs.invalid", $"A list of at most {ReservedSlugRules.MaxEntries} entries is required."));
        }

        var details = new List<ErrorDetail>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < command.Slugs.Count; i++)
        {
            var entry = command.Slugs[i];
            if (entry is null || !ReservedSlugRules.IsValidShape(entry.Slug))
            {
                details.Add(new($"[{i}].slug", "reserved_slugs.slug_invalid"));
            }
            else if (!seen.Add(entry.Slug))
            {
                details.Add(new($"[{i}].slug", "reserved_slugs.duplicate"));
            }

            if (entry is not null && string.IsNullOrWhiteSpace(entry.Reason))
            {
                details.Add(new($"[{i}].reason", "reserved_slugs.reason_required"));
            }
        }

        foreach (var protectedSlug in ProtectedSlugs.All.Where(p => !command.Slugs.Any(e => e?.Slug == p && e.ReservedUntil is null)))
        {
            details.Add(new("slugs", "reserved_slugs.protected_slug_removed", protectedSlug));
        }

        if (details.Count > 0)
        {
            return Result.Failure<IReadOnlyList<ReservedSlugDto>>(Error.Validation("reserved_slugs.invalid", "The reserved slug list is invalid.", details));
        }

        if (command.IfMatch is not { } ifMatch)
        {
            return Result.Failure<IReadOnlyList<ReservedSlugDto>>(Error.Validation("reserved_slugs.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        await repository.LockReservedSlugsAsync(cancellationToken);
        if (!ContentVersion.Matches(ifMatch, ReservedSlugVersion.Entries(await repository.ListReservedSlugsAsync(cancellationToken))))
        {
            return Result.Failure<IReadOnlyList<ReservedSlugDto>>(Error.PreconditionFailed("reserved_slugs.stale_version", "The list was changed by someone else; reload and retry."));
        }

        await repository.ReplaceReservedSlugsAsync(command.Slugs, cancellationToken);
        return Result.Success(await repository.ListReservedSlugsAsync(cancellationToken));
    }
}

/// <summary>Read side of FR-RLM-008 (permission <c>organization.read</c>).</summary>
public sealed class ReservedSlugReader(IOrganizationRepository repository, IPermissionAuthorizer authorizer, IPlatformCaller platform, IUnitOfWork unitOfWork)
{
    public async Task<Result<IReadOnlyList<ReservedSlugDto>>> ListAsync(CancellationToken cancellationToken)
    {
        // Platform callers only: the list is the installation's and holds the names of deleted organizations, while every tenant role has organization.read (AS-PLT-07).
        if (!await authorizer.IsAllowedAsync("organization.read", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<IReadOnlyList<ReservedSlugDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return Result.Success(await repository.ListReservedSlugsAsync(cancellationToken));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
