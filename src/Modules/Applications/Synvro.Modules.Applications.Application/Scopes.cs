using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Applications.Application;

public enum ClaimsStored
{
    Stored,

    /// <summary>Another scope of the organization holds one of the claim names.</summary>
    Taken,

    /// <summary>The organization would have more mappings than it may.</summary>
    OverLimit,
}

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

    /// <summary>Replaces the stored claim mappings of a stored scope with those it has now.</summary>
    Task<ClaimsStored> SetClaimsAsync(ScopeRecord scope, CancellationToken cancellationToken);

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
    public static ScopeDto ToDto(ScopeRecord s) => new(s.Id, s.Name, s.DisplayName, s.Description, false, s.ConsentRequired, s.RowVersion)
    {
        Claims = [.. s.Claims.Select(ToDto)],
        RequiredPermissions = s.RequiredPermissions,
    };

    private static ScopeClaimDto ToDto(ScopeClaim c) =>
        new(c.Claim, c.Kind, c.Attribute, c.ValueJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(c.ValueJson));

    /// <summary>Gives the scope the mappings asked for and stores them; the scope itself must be stored already.</summary>
    public static async Task<Error?> StoreClaimsAsync(IScopeStore store, ScopeRecord scope, IReadOnlyList<ScopeClaimDto> requested, CancellationToken cancellationToken)
    {
        var claims = new List<ScopeClaim>(requested.Count);
        foreach (var r in requested)
        {
            var claim = ScopeClaim.Create(r?.Claim, r?.Kind, r?.Attribute, r?.Value);
            if (claim.IsFailure)
            {
                return claim.Error;
            }

            claims.Add(claim.Value);
        }

        var set = scope.SetClaims(claims);
        if (set.IsFailure)
        {
            return set.Error;
        }

        return await store.SetClaimsAsync(scope, cancellationToken) switch
        {
            ClaimsStored.Taken => Error.Conflict("scope.claim_taken", "Another scope of this organization already sets one of these claims."),
            ClaimsStored.OverLimit => ScopeClaim.OverLimit(),
            _ => null,
        };
    }

    /// <summary>
    /// Gives the scope the list asked for. A key that is newly named must be a permission the organization registered; without module 013 none is (deny by default).
    /// </summary>
    public static async Task<Error?> RequireAsync(IScopePermissionCheck? permissions, ScopeRecord scope, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        var held = scope.RequiredPermissions;
        var set = scope.SetRequiredPermissions(keys);
        if (set.IsFailure)
        {
            return set.Error;
        }

        var added = scope.RequiredPermissions.Except(held, StringComparer.Ordinal).ToArray();
        return added.Length == 0 || (permissions is not null && (await permissions.UnregisteredAsync(scope.OrganizationId, added, cancellationToken)).Count == 0)
            ? null
            : Error.Validation("scope.permission_unknown", "A required permission must be registered in this organization.");
    }

    /// <summary>What the audit record keeps of mappings (AS-APP-37): claim and attribute names, never values.</summary>
    public static IReadOnlyList<string> ForAudit(IReadOnlyList<ScopeClaimDto> claims) =>
        [.. claims.Select(c => c.Kind == ScopeClaim.AttributeKind ? $"{c.Claim}={c.Kind}:{c.Attribute}" : $"{c.Claim}={c.Kind}")];

    public static ScopeDto BuiltIn(string name) => new(null, name, null, null, true);

    public static Error NotFound() => Error.NotFound("scope.not_found", "No such scope.");

    public static Error IsBuiltIn() => Error.Validation("scope.built_in", "A built-in scope cannot be changed or deleted.");

    public static Error Stale() => Error.PreconditionFailed("scope.stale_version", "The scope was changed by someone else; reload and retry.");
}

/// <summary>FR-APP-005, AS-APP-31: register a scope.</summary>
public sealed record CreateScopeCommand(string? Name, string? DisplayName, string? Description, string? IdempotencyKey = null)
    : ICommand<ScopeDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUpWhen, IAuditedCommand<ScopeDto>, IIdempotentCommand
{
    public bool ConsentRequired { get; init; }

    /// <summary>Claim mappings; giving any needs a recent sign-in, because they release data to applications (AS-APP-37).</summary>
    public IReadOnlyList<ScopeClaimDto>? Claims { get; init; }

    /// <summary>Permissions of which a person must hold one to be granted the scope.</summary>
    public IReadOnlyList<string>? RequiredPermissions { get; init; }

    bool IRequiresStepUpWhen.RequiresStepUp => Claims is { Count: > 0 };

    string IPermissionGuarded.Permission => "scope.create";

    string IAuditedCommand.AuditAction => "scope.create";

    AuditDetails IAuditedCommand<ScopeDto>.Audit(ScopeDto response, OrganizationId? organization) =>
        AuditDetails.On("scope", response.Name) with { Claims = response.Claims.Count > 0 ? ScopeMapper.ForAudit(response.Claims) : null };

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateScopeHandler(IScopeStore store, IOrganizationContextAccessor context, IScopePermissionCheck? permissions = null) : ICommandHandler<CreateScopeCommand, ScopeDto>
{
    public async Task<Result<ScopeDto>> HandleAsync(CreateScopeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var created = ScopeRecord.Create(AppMapper.Org(context), command.Name, command.DisplayName, command.Description, command.ConsentRequired);
        if (created.IsFailure)
        {
            return Result.Failure<ScopeDto>(created.Error);
        }

        if (command.RequiredPermissions is { } required && await ScopeMapper.RequireAsync(permissions, created.Value, required, cancellationToken) is { } unknown)
        {
            return Result.Failure<ScopeDto>(unknown);
        }

        if (!await store.AddAsync(created.Value, cancellationToken))
        {
            return Result.Failure<ScopeDto>(Error.Conflict("scope.name_taken", "A scope with this name is already registered."));
        }

        return command.Claims is { Count: > 0 } claims && await ScopeMapper.StoreClaimsAsync(store, created.Value, claims, cancellationToken) is { } refused
            ? Result.Failure<ScopeDto>(refused)
            : Result.Success(ScopeMapper.ToDto(created.Value));
    }
}

/// <summary>FR-APP-005, AS-APP-31: change the texts, the consent flag and the claim mappings of a scope with the version read (<c>If-Match</c>). The name cannot change.</summary>
public sealed record UpdateScopeCommand(string Name, string? NewName, string? DisplayName, string? Description, int? IfMatch)
    : ICommand<ScopeDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUpWhen, IAuditedCommand<ScopeDto>
{
    /// <summary>Null leaves the flag as it is.</summary>
    public bool? ConsentRequired { get; init; }

    /// <summary>Null leaves the mappings as they are; a list replaces them, which needs a recent sign-in (AS-APP-37).</summary>
    public IReadOnlyList<ScopeClaimDto>? Claims { get; init; }

    /// <summary>Null leaves the list as it is; a list replaces it.</summary>
    public IReadOnlyList<string>? RequiredPermissions { get; init; }

    bool IRequiresStepUpWhen.RequiresStepUp => Claims is not null;

    string IPermissionGuarded.Permission => "scope.update";

    string IAuditedCommand.AuditAction => "scope.update";

    AuditDetails IAuditedCommand<ScopeDto>.Audit(ScopeDto response, OrganizationId? organization) =>
        AuditDetails.On("scope", response.Name) with { Claims = Claims is null ? null : ScopeMapper.ForAudit(response.Claims) };

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => ScopeNames.IsValid(Name) ? AuditDetails.On("scope", Name) : AuditDetails.NoTarget;
}

public sealed class UpdateScopeHandler(IScopeStore store, IScopePermissionCheck? permissions = null) : ICommandHandler<UpdateScopeCommand, ScopeDto>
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

        if (command.RequiredPermissions is { } required && await ScopeMapper.RequireAsync(permissions, scope, required, cancellationToken) is { } unknown)
        {
            return Result.Failure<ScopeDto>(unknown);
        }

        if (!await store.UpdateAsync(scope, expected, cancellationToken))
        {
            return Result.Failure<ScopeDto>(ScopeMapper.Stale());
        }

        // After the versioned write, which holds the row: a stale request changes no mapping.
        if (command.Claims is { } claims && await ScopeMapper.StoreClaimsAsync(store, scope, claims, cancellationToken) is { } refused)
        {
            return Result.Failure<ScopeDto>(refused);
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
