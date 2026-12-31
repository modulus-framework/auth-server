using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Application;

/// <summary>Registered scopes of the current organization inside the command's unit of work (RLS).</summary>
public interface IScopeStore
{
    /// <summary>False when the name is already registered.</summary>
    Task<bool> AddAsync(ScopeRecord scope, CancellationToken cancellationToken);

    Task<ScopeRecord?> FindAsync(string name, CancellationToken cancellationToken);

    /// <summary>In ordinal order of name.</summary>
    Task<IReadOnlyList<ScopeRecord>> ListAsync(int limit, string? after, CancellationToken cancellationToken);

    /// <summary>Stores the texts and the flag when the stored version is <paramref name="expectedVersion"/>.</summary>
    Task<bool> UpdateAsync(ScopeRecord scope, int expectedVersion, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken);

    /// <summary>Whether an application that is not deleted, or a resource, holds the name.</summary>
    Task<bool> IsInUseAsync(string name, CancellationToken cancellationToken);

    /// <summary>Which of <paramref name="names"/> are not registered. The registered ones are held against deletion until the unit of work ends.</summary>
    Task<IReadOnlyList<string>> UnregisteredAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken);
}

/// <summary>A scope must be registered before it is newly given to an application or a resource (AS-APP-32). Names already held are not asked about again.</summary>
internal static class ScopeRegistration
{
    public static async Task<bool> AllKnownAsync(IScopeStore store, IReadOnlyCollection<string>? given, IReadOnlyCollection<string> held, CancellationToken cancellationToken)
    {
        // A malformed name is left to the domain rules, which say what is wrong with it.
        var added = (given ?? []).Except(held, StringComparer.Ordinal).Where(n => ScopeNames.IsValid(n) && !ScopeRecord.NeedsNoRecord(n)).ToArray();
        return added.Length == 0 || (await store.UnregisteredAsync(added, cancellationToken)).Count == 0;
    }

    public static Error Unknown(string kind) =>
        Error.Validation($"{kind}.scope_unknown", "A scope must be registered in this organization before it can be used.");
}

internal static class ScopeMapper
{
    public static ScopeDto ToDto(ScopeRecord s) => new(s.Id, s.Name, s.DisplayName, s.Description, false, s.ConsentRequired, s.RowVersion);

    public static ScopeDto BuiltIn(string name) => new(null, name, null, null, true);

    public static Error NotFound() => Error.NotFound("scope.not_found", "No such scope.");

    public static Error IsBuiltIn() => Error.Validation("scope.built_in", "A built-in scope cannot be changed or deleted.");

    public static Error Stale() => Error.PreconditionFailed("scope.stale_version", "The scope was changed by someone else; reload and retry.");
}

/// <summary>FR-APP-005, AS-APP-31: register a scope.</summary>
public sealed record CreateScopeCommand(string? Name, string? DisplayName, string? Description, string? IdempotencyKey = null)
    : ICommand<ScopeDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ScopeDto>, IIdempotentCommand
{
    public bool ConsentRequired { get; init; }

    string IPermissionGuarded.Permission => "scope.create";

    string IAuditedCommand.AuditAction => "scope.create";

    AuditDetails IAuditedCommand<ScopeDto>.Audit(ScopeDto response, OrganizationId? organization) => AuditDetails.On("scope", response.Name);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateScopeHandler(IScopeStore store, IOrganizationContextAccessor context) : ICommandHandler<CreateScopeCommand, ScopeDto>
{
    public async Task<Result<ScopeDto>> HandleAsync(CreateScopeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var created = ScopeRecord.Create(AppMapper.Org(context), command.Name, command.DisplayName, command.Description, command.ConsentRequired);
        if (created.IsFailure)
        {
            return Result.Failure<ScopeDto>(created.Error);
        }

        return await store.AddAsync(created.Value, cancellationToken)
            ? Result.Success(ScopeMapper.ToDto(created.Value))
            : Result.Failure<ScopeDto>(Error.Conflict("scope.name_taken", "A scope with this name is already registered."));
    }
}

/// <summary>FR-APP-005, AS-APP-31: change the texts and the consent flag of a scope with the version read (<c>If-Match</c>). The name cannot change.</summary>
public sealed record UpdateScopeCommand(string Name, string? NewName, string? DisplayName, string? Description, int? IfMatch)
    : ICommand<ScopeDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ScopeDto>
{
    /// <summary>Null leaves the flag as it is.</summary>
    public bool? ConsentRequired { get; init; }

    string IPermissionGuarded.Permission => "scope.update";

    string IAuditedCommand.AuditAction => "scope.update";

    AuditDetails IAuditedCommand<ScopeDto>.Audit(ScopeDto response, OrganizationId? organization) => AuditDetails.On("scope", response.Name);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => ScopeNames.IsValid(Name) ? AuditDetails.On("scope", Name) : AuditDetails.NoTarget;
}

public sealed class UpdateScopeHandler(IScopeStore store) : ICommandHandler<UpdateScopeCommand, ScopeDto>
{
    public async Task<Result<ScopeDto>> HandleAsync(UpdateScopeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (ScopeRecord.BuiltIn.Contains(command.Name, StringComparer.Ordinal))
        {
            return Result.Failure<ScopeDto>(ScopeMapper.IsBuiltIn());
        }

        if (await store.FindAsync(command.Name, cancellationToken) is not { } scope)
        {
            return Result.Failure<ScopeDto>(ScopeMapper.NotFound());
        }

        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<ScopeDto>(Error.Validation("scope.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (scope.RowVersion != expected)
        {
            return Result.Failure<ScopeDto>(ScopeMapper.Stale());
        }

        if (command.NewName is { } name && !string.Equals(name, scope.Name, StringComparison.Ordinal))
        {
            return Result.Failure<ScopeDto>(Error.Validation("scope.name_immutable", "The name of a scope cannot be changed; register another scope."));
        }

        var changed = scope.Change(command.DisplayName, command.Description, command.ConsentRequired);
        if (changed.IsFailure)
        {
            return Result.Failure<ScopeDto>(changed.Error);
        }

        if (!await store.UpdateAsync(scope, expected, cancellationToken))
        {
            return Result.Failure<ScopeDto>(ScopeMapper.Stale());
        }

        scope.Saved(expected);
        return Result.Success(ScopeMapper.ToDto(scope));
    }
}

/// <summary>FR-APP-005, AS-APP-32: remove a scope that nothing holds.</summary>
public sealed record DeleteScopeCommand(string Name)
    : ICommand<DeletedScopeDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<DeletedScopeDto>
{
    string IPermissionGuarded.Permission => "scope.delete";

    string IAuditedCommand.AuditAction => "scope.delete";

    AuditDetails IAuditedCommand<DeletedScopeDto>.Audit(DeletedScopeDto response, OrganizationId? organization) => AuditDetails.On("scope", response.Name);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => ScopeNames.IsValid(Name) ? AuditDetails.On("scope", Name) : AuditDetails.NoTarget;
}

public sealed class DeleteScopeHandler(IScopeStore store) : ICommandHandler<DeleteScopeCommand, DeletedScopeDto>
{
    public async Task<Result<DeletedScopeDto>> HandleAsync(DeleteScopeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (ScopeRecord.BuiltIn.Contains(command.Name, StringComparer.Ordinal))
        {
            return Result.Failure<DeletedScopeDto>(ScopeMapper.IsBuiltIn());
        }

        // Delete first: the row lock waits for an assignment holding the name, and the check after it sees that assignment. A refusal rolls the delete back.
        if (!await store.DeleteAsync(command.Name, cancellationToken))
        {
            return Result.Failure<DeletedScopeDto>(ScopeMapper.NotFound());
        }

        return await store.IsInUseAsync(command.Name, cancellationToken)
            ? Result.Failure<DeletedScopeDto>(Error.Conflict("scope.in_use", "An application or a resource holds this scope; take it from them first."))
            : Result.Success(new DeletedScopeDto(command.Name));
    }
}

/// <summary>Read side of scopes (permission <c>scope.read</c>): the built-in ones and the organization's, by name.</summary>
public sealed class ScopeQueries(IScopeStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<ScopeDto>> GetAsync(string name, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("scope.read", cancellationToken))
        {
            return Result.Failure<ScopeDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (ScopeRecord.BuiltIn.Contains(name, StringComparer.Ordinal))
        {
            return Result.Success(ScopeMapper.BuiltIn(name));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(name, cancellationToken) is { } scope ? Result.Success(ScopeMapper.ToDto(scope)) : Result.Failure<ScopeDto>(ScopeMapper.NotFound());
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<ScopePage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("scope.read", cancellationToken))
        {
            return Result.Failure<ScopePage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        // The cursor is the last name returned.
        if (!string.IsNullOrEmpty(cursor) && !ScopeNames.IsValid(cursor))
        {
            return Result.Failure<ScopePage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var after = string.IsNullOrEmpty(cursor) ? null : cursor;
        var size = Math.Clamp(limit ?? 50, 1, ApplicationQueries.MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, cancellationToken);
            var all = rows.Select(ScopeMapper.ToDto)
                .Concat(ScopeRecord.BuiltIn.Where(n => after is null || string.CompareOrdinal(n, after) > 0).Select(ScopeMapper.BuiltIn))
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .Take(size + 1)
                .ToList();
            var items = all.Take(size).ToList();
            return Result.Success(new ScopePage(items, all.Count > size ? items[^1].Name : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
