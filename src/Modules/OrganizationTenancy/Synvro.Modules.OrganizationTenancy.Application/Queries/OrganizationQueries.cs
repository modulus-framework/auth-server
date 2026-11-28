using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Queries;

/// <summary>An organization with its ETag (row version).</summary>
public sealed record OrganizationResource(OrganizationDto Organization, int RowVersion);

/// <summary>
/// Read side of the organization resource. Visibility: a caller sees their own organization (the one of the request context); only a platform caller (platform owner/admin
/// on the platform organization) can list or read others. Anything else is <c>404</c>, never <c>403</c>, so the existence of other organizations is not revealed (AS-RLM-14).
/// </summary>
public sealed class OrganizationQueries(
    IOrganizationRepository repository,
    IOrganizationContextAccessor context,
    IPermissionAuthorizer authorizer,
    IPlatformCaller platform,
    IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 100;

    public async Task<Result<OrganizationResource>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("organization.read", cancellationToken))
        {
            return Result.Failure<OrganizationResource>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var own = context.Current?.OrganizationId.Value == id;
        if (!own && !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<OrganizationResource>(NotFound());
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var organization = await repository.FindAsync(new OrganizationId(id), cancellationToken);
            return organization is null
                ? Result.Failure<OrganizationResource>(NotFound())
                : Result.Success(new OrganizationResource(OrganizationMapper.ToDto(organization), organization.RowVersion));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<Page<OrganizationDto>>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("organization.read", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<Page<OrganizationDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!TryDecode(cursor, out var after))
        {
            return Result.Failure<Page<OrganizationDto>>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await repository.ListAsync(size + 1, after, cancellationToken);
            var items = rows.Take(size).Select(OrganizationMapper.ToDto).ToList();
            var next = rows.Count > size ? Encode(items[^1].Id) : null;
            return Result.Success(new Page<OrganizationDto>(items, next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>FR-RLM-001 helper: is a hostname well formed and free? Needs the create permission, so it cannot be used by tenants to probe names.</summary>
    public async Task<Result<HostnameCheckResult>> ValidateHostnameAsync(string? hostname, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("organization.create", cancellationToken))
        {
            return Result.Failure<HostnameCheckResult>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var parsed = Hostname.Create(hostname);
        if (parsed.IsFailure)
        {
            return Result.Success(new HostnameCheckResult(false, false, [parsed.Error.Code]));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var taken = await repository.HostnameExistsAsync(parsed.Value.Value, cancellationToken);
            return Result.Success(new HostnameCheckResult(true, !taken, taken ? ["organization.hostname_taken"] : []));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static Error NotFound() => Error.NotFound("organization.not_found", "No such organization.");

    private static string Encode(Guid id) => Convert.ToBase64String(Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string? cursor, out Guid? id)
    {
        id = null;
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            if (Guid.TryParseExact(Encoding.UTF8.GetString(Convert.FromBase64String(padded)), "N", out var parsed))
            {
                id = parsed;
                return true;
            }
        }
        catch (FormatException)
        {
        }

        return false;
    }
}

/// <summary>FR-RLM-001: rename the current organization (<c>PATCH</c>). The organization comes from the context; <c>IfMatch</c> is the ETag (row version).</summary>
public sealed record RenameOrganizationCommand(string? Name, int? IfMatch)
    : ICommand<OrganizationResource>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<OrganizationResource>
{
    string IPermissionGuarded.Permission => "organization.update";

    string IAuditedCommand.AuditAction => "organization.update";

    AuditDetails IAuditedCommand<OrganizationResource>.Audit(OrganizationResource response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class RenameOrganizationHandler(IOrganizationRepository repository, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<RenameOrganizationCommand, OrganizationResource>
{
    public async Task<Result<OrganizationResource>> HandleAsync(RenameOrganizationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var id = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<OrganizationResource>(Error.Validation("organization.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        var organization = await repository.FindAsync(id, cancellationToken);
        if (organization is null)
        {
            return Result.Failure<OrganizationResource>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var renamed = organization.Rename(command.Name, clock.UtcNow);
        if (renamed.IsFailure)
        {
            return Result.Failure<OrganizationResource>(renamed.Error);
        }

        if (!await repository.UpdateNameAsync(id, organization.Name, expected, clock.UtcNow, cancellationToken))
        {
            return Result.Failure<OrganizationResource>(Error.Conflict("organization.stale_version", "The organization was changed by someone else; reload and retry."));
        }

        return Result.Success(new OrganizationResource(OrganizationMapper.ToDto(organization), expected + 1));
    }
}
