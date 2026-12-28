using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Application;

public enum ResourceWriteOutcome
{
    Written,
    IdentifierTaken,
    ScopeTaken,
    Stale,
}

/// <summary>Resources of the current organization inside the command's unit of work (RLS). Uniqueness of identifier and of each scope is enforced by the database too.</summary>
public interface IResourceStore
{
    Task<ResourceWriteOutcome> AddAsync(ApiResource resource, CancellationToken cancellationToken);

    Task<ApiResource?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<ApiResource>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Stores name, scopes and link when the stored version is <paramref name="expectedVersion"/>.</summary>
    Task<ResourceWriteOutcome> UpdateAsync(ApiResource resource, int expectedVersion, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Which of <paramref name="scopes"/> another resource (not <paramref name="except"/>) owns.</summary>
    Task<IReadOnlyList<string>> ScopesOwnedElsewhereAsync(IReadOnlyCollection<string> scopes, Guid? except, CancellationToken cancellationToken);

    /// <summary>True when an application of this organization has this client id and is of a type that keeps a secret.</summary>
    Task<bool> IsConfidentialClientAsync(string clientId, CancellationToken cancellationToken);
}

internal static class ResourceMapper
{
    public static ResourceDto ToDto(ApiResource r) => new(r.Id, r.Identifier, r.Name, r.Scopes, false, r.IntrospectionClientId, r.RowVersion);

    public static Error ScopeTaken() => Error.Conflict("resource.scope_taken", "A scope belongs to at most one resource; another resource owns one of these.");

    public static Error Stale() => Error.PreconditionFailed("resource.stale_version", "The resource was changed by someone else; reload and retry.");

    public static async Task<Error?> CheckAsync(IResourceStore store, ApiResource resource, Guid? except, CancellationToken cancellationToken)
    {
        if (resource.IntrospectionClientId is { } client && !await store.IsConfidentialClientAsync(client, cancellationToken))
        {
            return ApiResource.InvalidClient();
        }

        return (await store.ScopesOwnedElsewhereAsync(resource.Scopes.ToArray(), except, cancellationToken)).Count > 0 ? ScopeTaken() : null;
    }
}

/// <summary>FR-APP-005, AS-APP-22: register a resource.</summary>
public sealed record CreateResourceCommand(string? Identifier, string? Name, IReadOnlyList<string>? Scopes, bool? Sensitive, string? IntrospectionClientId, string? IdempotencyKey = null)
    : ICommand<ResourceDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ResourceDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "resource.create";

    string IAuditedCommand.AuditAction => "resource.create";

    AuditDetails IAuditedCommand<ResourceDto>.Audit(ResourceDto response, OrganizationId? organization) => AuditDetails.On("resource", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateResourceHandler(IResourceStore store, IOrganizationContextAccessor context, IScopeStore scopes) : ICommandHandler<CreateResourceCommand, ResourceDto>
{
    public async Task<Result<ResourceDto>> HandleAsync(CreateResourceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var created = ApiResource.Create(AppMapper.Org(context), command.Identifier, command.Name, command.Scopes, command.Sensitive, command.IntrospectionClientId);
        if (created.IsFailure)
        {
            return Result.Failure<ResourceDto>(created.Error);
        }

        var resource = created.Value;
        if (await ResourceMapper.CheckAsync(store, resource, null, cancellationToken) is { } refused)
        {
            return Result.Failure<ResourceDto>(refused);
        }

        if (!await ScopeRegistration.AllKnownAsync(scopes, resource.Scopes, [], cancellationToken))
        {
            return Result.Failure<ResourceDto>(ScopeRegistration.Unknown("resource"));
        }

        return await store.AddAsync(resource, cancellationToken) switch
        {
            ResourceWriteOutcome.Written => Result.Success(ResourceMapper.ToDto(resource)),
            ResourceWriteOutcome.IdentifierTaken => Result.Failure<ResourceDto>(Error.Conflict("resource.identifier_taken", "Another resource has this identifier.")),
            _ => Result.Failure<ResourceDto>(ResourceMapper.ScopeTaken()),
        };
    }
}

/// <summary>FR-APP-005, AS-APP-22: a whole new write of a resource with the version read (<c>If-Match</c>). The identifier cannot change.</summary>
public sealed record UpdateResourceCommand(Guid ResourceId, string? Identifier, string? Name, IReadOnlyList<string>? Scopes, bool? Sensitive, string? IntrospectionClientId, int? IfMatch)
    : ICommand<ResourceDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ResourceDto>
{
    string IPermissionGuarded.Permission => "resource.update";

    string IAuditedCommand.AuditAction => "resource.update";

    AuditDetails IAuditedCommand<ResourceDto>.Audit(ResourceDto response, OrganizationId? organization) => AuditDetails.On("resource", ResourceId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("resource", ResourceId);
}

public sealed class UpdateResourceHandler(IResourceStore store, IScopeStore scopes) : ICommandHandler<UpdateResourceCommand, ResourceDto>
{
    public async Task<Result<ResourceDto>> HandleAsync(UpdateResourceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ResourceId, cancellationToken) is not { } resource)
        {
            return Result.Failure<ResourceDto>(Error.NotFound("resource.not_found", "No such resource."));
        }

        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<ResourceDto>(Error.Validation("resource.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (resource.RowVersion != expected)
        {
            return Result.Failure<ResourceDto>(ResourceMapper.Stale());
        }

        string[] held = [.. resource.Scopes];
        var replaced = resource.Replace(command.Identifier, command.Name, command.Scopes, command.Sensitive, command.IntrospectionClientId);
        if (replaced.IsFailure)
        {
            return Result.Failure<ResourceDto>(replaced.Error);
        }

        if (await ResourceMapper.CheckAsync(store, resource, resource.Id, cancellationToken) is { } refused)
        {
            return Result.Failure<ResourceDto>(refused);
        }

        if (!await ScopeRegistration.AllKnownAsync(scopes, resource.Scopes, held, cancellationToken))
        {
            return Result.Failure<ResourceDto>(ScopeRegistration.Unknown("resource"));
        }

        switch (await store.UpdateAsync(resource, expected, cancellationToken))
        {
            case ResourceWriteOutcome.Written:
                resource.Saved(expected);
                return Result.Success(ResourceMapper.ToDto(resource));
            case ResourceWriteOutcome.Stale:
                return Result.Failure<ResourceDto>(ResourceMapper.Stale());
            default:
                return Result.Failure<ResourceDto>(ResourceMapper.ScopeTaken());
        }
    }
}

/// <summary>
/// FR-APP-005: remove a resource. Its scopes stay on applications as ordinary scopes; tokens issued from now on lose its <c>aud</c>; its linked client can no longer introspect at once.
/// </summary>
public sealed record DeleteResourceCommand(Guid ResourceId)
    : ICommand<DeletedResourceDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<DeletedResourceDto>
{
    string IPermissionGuarded.Permission => "resource.delete";

    string IAuditedCommand.AuditAction => "resource.delete";

    AuditDetails IAuditedCommand<DeletedResourceDto>.Audit(DeletedResourceDto response, OrganizationId? organization) => AuditDetails.On("resource", ResourceId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("resource", ResourceId);
}

public sealed class DeleteResourceHandler(IResourceStore store) : ICommandHandler<DeleteResourceCommand, DeletedResourceDto>
{
    public async Task<Result<DeletedResourceDto>> HandleAsync(DeleteResourceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return await store.DeleteAsync(command.ResourceId, cancellationToken)
            ? Result.Success(new DeletedResourceDto(command.ResourceId))
            : Result.Failure<DeletedResourceDto>(Error.NotFound("resource.not_found", "No such resource."));
    }
}

/// <summary>Read side of resources (permission <c>resource.read</c>).</summary>
public sealed class ResourceQueries(IResourceStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<ResourceDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("resource.read", cancellationToken))
        {
            return Result.Failure<ResourceDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(id, cancellationToken) is { } resource
                ? Result.Success(ResourceMapper.ToDto(resource))
                : Result.Failure<ResourceDto>(Error.NotFound("resource.not_found", "No such resource."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<ResourcePage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("resource.read", cancellationToken))
        {
            return Result.Failure<ResourcePage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!Cursor.TryDecode(cursor, out var decoded))
            {
                return Result.Failure<ResourcePage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = decoded;
        }

        var size = Math.Clamp(limit ?? 50, 1, ApplicationQueries.MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, cancellationToken);
            var items = rows.Take(size).Select(ResourceMapper.ToDto).ToList();
            return Result.Success(new ResourcePage(items, rows.Count > size ? Cursor.Encode(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>The same opaque cursor as the applications list.</summary>
    private static class Cursor
    {
        public static string Encode(Guid id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static bool TryDecode(string cursor, out Guid id)
        {
            id = default;
            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
                return Guid.TryParseExact(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)), "N", out id);
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }
}
