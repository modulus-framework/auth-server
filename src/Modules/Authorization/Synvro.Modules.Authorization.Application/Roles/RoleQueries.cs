using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application.Roles;

/// <summary>Read port for custom roles and assignments; runs inside the query's unit of work (RLS on the current organization).</summary>
public interface IRoleReader
{
    /// <summary>Custom roles in id order after <paramref name="after"/>, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<RoleDto>> ListCustomAsync(Guid? after, int limit, CancellationToken cancellationToken);

    Task<RoleDto?> GetCustomAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>Organization-scope role refs the user holds directly.</summary>
    Task<IReadOnlyList<string>> RolesOfAsync(string subjectType, Guid subjectId, CancellationToken cancellationToken);
}

/// <summary>FR-AZ-001 reads (<c>role.read</c>): built-in roles come from the catalogue, custom ones from the organization.</summary>
public sealed class RoleQueries(IRoleReader reader, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 100;

    /// <summary>A page of roles: built-in roles first (by name), then custom roles by id. The cursor is <c>b:N</c> (next built-in) or <c>c:ID</c> (custom roles after ID), base64url.</summary>
    public async Task<Result<RolePage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("role.read", cancellationToken))
        {
            return Result.Failure<RolePage>(Denied());
        }

        var builtIns = BuiltIns().OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var startBuiltIn = 0;
        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var text) || !(text.StartsWith("b:", StringComparison.Ordinal) && int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out startBuiltIn) && startBuiltIn <= builtIns.Count
                    || text.StartsWith("c:", StringComparison.Ordinal) && Guid.TryParseExact(text.AsSpan(2), "N", out var g) && (after = g) is not null))
            {
                return Result.Failure<RolePage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            if (after is not null) { startBuiltIn = builtIns.Count; }
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        var items = builtIns.Skip(startBuiltIn).Take(size).ToList();
        if (startBuiltIn + items.Count < builtIns.Count)
        {
            return Result.Success(new RolePage(items, Encode("b:" + (startBuiltIn + items.Count))));
        }

        var room = size - items.Count;
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var custom = await reader.ListCustomAsync(after, room + 1, cancellationToken);
            items.AddRange(custom.Take(room));
            string? next = null;
            if (custom.Count > room)
            {
                next = room == 0 ? Encode("b:" + builtIns.Count) : Encode("c:" + Guid.Parse(items[^1].Id).ToString("N"));
            }

            return Result.Success(new RolePage(items, next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>The organization-scope roles one user or client holds directly, which is the set <c>putRoleAssignments</c> replaces. An unknown subject, or another organization's, holds none.</summary>
    public async Task<Result<IReadOnlyList<RoleAssignmentDto>>> AssignmentsOfAsync(string? subjectType, string? subjectId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("role.read", cancellationToken))
        {
            return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Denied());
        }

        var type = subjectType ?? "user";
        if (type is not ("user" or "client") || !Guid.TryParse(subjectId, out var subject) || subject == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.Validation("role.assignment_invalid", "Name one user or client."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var roles = await reader.RolesOfAsync(type, subject, cancellationToken);
            return Result.Success<IReadOnlyList<RoleAssignmentDto>>([.. roles.Order(StringComparer.Ordinal).Select(r => new RoleAssignmentDto(subject, r))]);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static string Encode(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string cursor, out string text)
    {
        text = string.Empty;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public async Task<Result<RoleDto>> GetAsync(string roleId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("role.read", cancellationToken))
        {
            return Result.Failure<RoleDto>(Denied());
        }

        if (BuiltIns().FirstOrDefault(r => r.Id == roleId) is { } builtIn)
        {
            return Result.Success(builtIn);
        }

        if (!Guid.TryParse(roleId, out var id))
        {
            return Result.Failure<RoleDto>(Error.NotFound("role.not_found", "No such role."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await reader.GetCustomAsync(id, cancellationToken) is { } role ? Result.Success(role) : Result.Failure<RoleDto>(Error.NotFound("role.not_found", "No such role."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static IEnumerable<RoleDto> BuiltIns() =>
        PermissionCatalogue.BuiltInRolePermissions.Select(kv => new RoleDto(kv.Key, kv.Key, null, kv.Value.OrderBy(p => p, StringComparer.Ordinal).ToList(), BuiltIn: true));

    private static Error Denied() => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");
}

/// <summary>
/// FR-AZ-001 <c>getMyCapabilities</c>: the roles and permissions of the caller in the organization of the request, so the console can show only what the caller may do. It needs no
/// permission (it reveals only the caller's own access), but an unidentified caller gets 401. Only the organization of the request is covered: roles in other organizations are not looked up.
/// </summary>
public sealed class CapabilityQueries(
    ICurrentActor actor,
    IOrganizationContextAccessor context,
    ISubjectRoleDirectory directory,
    ICustomRoleStore customRoles,
    IPlatformCaller platform)
{
    public async Task<Result<CapabilitiesDto>> GetAsync(CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || actor.Actor.Id is null)
        {
            return Result.Failure<CapabilitiesDto>(Error.Unauthorized("auth.unauthenticated", "Authentication is required."));
        }

        var organizationId = current.OrganizationId.Value;
        var roleIds = await directory.RoleIdsAsync(organizationId, actor.Actor, cancellationToken);
        var roles = RoleSet.WithBuiltIns(await customRoles.ListAsync(organizationId, cancellationToken));
        var known = roleIds.Where(roles.Contains).OrderBy(r => r, StringComparer.Ordinal).ToList();
        var permissions = roles.EffectivePermissions(known).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var isPlatform = await platform.IsPlatformCallerAsync(cancellationToken);
        return Result.Success(new CapabilitiesDto(isPlatform ? permissions : [], [new OrganizationCapabilities(organizationId, known, permissions)]));
    }
}
