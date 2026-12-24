using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Application;

/// <summary>A provider as the API shows it (FR-FED-001). <see cref="SecretRef"/> says where the client secret is kept; the secret itself is never returned.</summary>
public sealed record IdentityProviderDto(string Alias, string DisplayName, string Type, string Issuer, string ClientId, string? SecretRef, IReadOnlyList<string> Scopes, bool Enabled,
    string FirstLoginPolicy, int RowVersion = 1)
{
    public static IdentityProviderDto Of(StoredProvider stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var p = stored.Provider;
        return new(p.Alias, p.DisplayName, p.Type, p.Issuer, p.ClientId, stored.SecretRef, p.Scopes, p.Enabled, p.FirstLoginPolicy, stored.RowVersion);
    }
}

public sealed record IdentityProviderPage(IReadOnlyList<IdentityProviderDto> Items, string? NextCursor);

public sealed record DiscoverResultDto(string Issuer, IReadOnlyDictionary<string, string> Endpoints, IReadOnlyList<string> Warnings);

public sealed record StoredProvider(IdentityProvider Provider, ProviderMetadata Metadata, string? SecretRef, int RowVersion);

/// <summary>Persistence port. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IProviderStore
{
    Task<IReadOnlyList<ClaimMapper>> MappersAsync(Guid providerId, CancellationToken cancellationToken);

    Task ReplaceMappersAsync(Guid organizationId, Guid providerId, IReadOnlyList<ClaimMapper> mappers, CancellationToken cancellationToken);

    /// <summary>False when the organization already has a provider with this alias.</summary>
    Task<bool> AddAsync(Guid organizationId, StoredProvider provider, CancellationToken cancellationToken);

    Task<StoredProvider?> FindAsync(string alias, bool forUpdate, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredProvider>> ListAsync(int limit, string? afterAlias, CancellationToken cancellationToken);

    Task<int> CountAsync(CancellationToken cancellationToken);

    Task UpdateAsync(StoredProvider provider, CancellationToken cancellationToken);

    Task DeleteAsync(Guid providerId, CancellationToken cancellationToken);
}

/// <summary>Reads a provider's discovery document through the guarded outbound path (FR-FED-005).</summary>
public interface IProviderDiscovery
{
    Task<Result<ProviderMetadata>> FetchAsync(string discoveryUrl, CancellationToken cancellationToken);
}

/// <summary>Where client secrets are kept (Constitution IV). The database holds the reference only.</summary>
public interface IProviderSecrets
{
    /// <summary>False where no secret store is configured: a provider with a secret cannot be registered then.</summary>
    bool Available { get; }

    Task<string> StoreAsync(Guid organizationId, Guid providerId, string secret, CancellationToken cancellationToken);

    Task RemoveAsync(Guid organizationId, Guid providerId, CancellationToken cancellationToken);
}

internal static class ProviderErrors
{
    public static Error NotFound => Error.NotFound("idp.not_found", "No such identity provider.");

    public static Error Platform => Error.Validation("idp.not_for_platform", "The Platform Organization has no external identity providers.");

    public static Error SecretStore => Error.Unavailable("idp.secret_store_unavailable", "No secret store is configured, so a client secret cannot be kept.");

    public static Error SecretInvalid => Error.Validation("idp.client_secret_invalid", "The client secret the provider gave is required, at most 1024 characters.");

    public static bool ValidSecret(string? secret) => secret is { Length: > 0 and <= 1024 } && !secret.Any(char.IsControl);
}

/// <summary>What a request may say about a provider. On an update a field that is absent stays.</summary>
public sealed record ProviderInput(string? Alias, string? DisplayName, string? Type, string? Issuer, string? DiscoveryUrl, string? ClientId, string? ClientSecret, IReadOnlyList<string>? Scopes,
    bool? Enabled, string? FirstLoginPolicy)
{
    // Never printed: a command is a record, and a log of it must not hold the secret.
    public override string ToString() => $"ProviderInput {{ Alias = {Alias}, Type = {Type} }}";
}

public sealed record CreateProviderCommand(ProviderInput Input, string? IdempotencyKey)
    : ICommand<IdentityProviderDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<IdentityProviderDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "idp.manage";

    string IAuditedCommand.AuditAction => "idp.create";

    AuditDetails IAuditedCommand<IdentityProviderDto>.Audit(IdentityProviderDto response, OrganizationId? organization) => AuditDetails.On("identity-provider", response.Alias);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateProviderHandler(IProviderStore providers, IProviderDiscovery discovery, IProviderSecrets secrets, IPlatformCaller platform, IOrganizationContextAccessor context)
    : ICommandHandler<CreateProviderCommand, IdentityProviderDto>
{
    /// <summary>More than any sign-in page can offer, and a bound on what one organization can make the server call.</summary>
    public const int MaxProviders = 20;

    public async Task<Result<IdentityProviderDto>> HandleAsync(CreateProviderCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<IdentityProviderDto>(ProviderErrors.Platform);
        }

        var input = command.Input;
        var id = Guid.CreateVersion7();
        var created = IdentityProvider.Create(id, new ProviderDefinition(input.Alias, input.DisplayName, input.Type, input.Issuer, input.ClientId, input.Scopes, input.FirstLoginPolicy,
            input.Enabled ?? true, input.DiscoveryUrl));
        if (created.IsFailure)
        {
            return Result.Failure<IdentityProviderDto>(created.Error);
        }

        if (!ProviderErrors.ValidSecret(input.ClientSecret))
        {
            return Result.Failure<IdentityProviderDto>(ProviderErrors.SecretInvalid);
        }

        if (!secrets.Available)
        {
            return Result.Failure<IdentityProviderDto>(ProviderErrors.SecretStore);
        }

        if (await providers.CountAsync(cancellationToken) >= MaxProviders)
        {
            return Result.Failure<IdentityProviderDto>(Error.Conflict("idp.too_many", $"An organization has at most {MaxProviders} identity providers."));
        }

        var provider = created.Value;
        var metadata = await discovery.FetchAsync(provider.DiscoveryUrl, cancellationToken);
        if (metadata.IsFailure)
        {
            return Result.Failure<IdentityProviderDto>(metadata.Error);
        }

        if (provider.Check(metadata.Value) is { IsFailure: true } unusable)
        {
            return Result.Failure<IdentityProviderDto>(unusable.Error);
        }

        if (await providers.FindAsync(provider.Alias, forUpdate: false, cancellationToken) is not null)
        {
            return Result.Failure<IdentityProviderDto>(Error.Conflict("idp.alias_taken", "A provider with this alias already exists."));
        }

        // Written before the commit: if the row is not stored, the sign-in has nothing to use the secret with, and erasing the organization removes it.
        var reference = await secrets.StoreAsync(organization, id, input.ClientSecret!, cancellationToken);
        var stored = new StoredProvider(provider, metadata.Value, reference, 1);
        return await providers.AddAsync(organization, stored, cancellationToken)
            ? Result.Success(IdentityProviderDto.Of(stored))
            : Result.Failure<IdentityProviderDto>(Error.Conflict("idp.alias_taken", "A provider with this alias already exists."));
    }
}

public sealed record UpdateProviderCommand(string Alias, int? IfMatch, ProviderInput Input)
    : ICommand<IdentityProviderDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<IdentityProviderDto>
{
    string IPermissionGuarded.Permission => "idp.manage";

    string IAuditedCommand.AuditAction => "idp.update";

    AuditDetails IAuditedCommand<IdentityProviderDto>.Audit(IdentityProviderDto response, OrganizationId? organization) => AuditDetails.On("identity-provider", response.Alias);

    // The alias of the address is text a person typed: a refusal names nothing.
    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class UpdateProviderHandler(IProviderStore providers, IProviderDiscovery discovery, IProviderSecrets secrets, IOrganizationContextAccessor context)
    : ICommandHandler<UpdateProviderCommand, IdentityProviderDto>
{
    public async Task<Result<IdentityProviderDto>> HandleAsync(UpdateProviderCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (command.IfMatch is null)
        {
            return Result.Failure<IdentityProviderDto>(Error.Validation("request.if_match_required", "If-Match with the ETag of the provider is required."));
        }

        if (await providers.FindAsync(command.Alias, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<IdentityProviderDto>(ProviderErrors.NotFound);
        }

        if (current.RowVersion != command.IfMatch)
        {
            return Result.Failure<IdentityProviderDto>(Error.PreconditionFailed("idp.stale_version", "The provider was changed by someone else; reload and retry."));
        }

        var input = command.Input;
        var old = current.Provider;
        // The alias is in the address the provider calls back, and the type and issuer say whose subjects the links name: none of them changes.
        if ((input.Alias is not null && input.Alias != old.Alias) || (input.Type is not null && input.Type != old.Type) || (input.Issuer is not null && input.Issuer != old.Issuer))
        {
            return Result.Failure<IdentityProviderDto>(Error.Validation("idp.immutable", "The alias, type and issuer of a provider cannot change; register another one."));
        }

        var discoveryUrl = input.DiscoveryUrl ?? old.DiscoveryUrl;
        var changed = IdentityProvider.Create(old.Id, new ProviderDefinition(old.Alias, input.DisplayName ?? old.DisplayName, old.Type, old.Issuer, input.ClientId ?? old.ClientId,
            input.Scopes ?? old.Scopes, input.FirstLoginPolicy ?? old.FirstLoginPolicy, input.Enabled ?? old.Enabled, discoveryUrl));
        if (changed.IsFailure)
        {
            return Result.Failure<IdentityProviderDto>(changed.Error);
        }

        var metadata = current.Metadata;
        if (discoveryUrl != old.DiscoveryUrl)
        {
            var fetched = await discovery.FetchAsync(discoveryUrl, cancellationToken);
            if (fetched.IsFailure || changed.Value.Check(fetched.Value).IsFailure)
            {
                return Result.Failure<IdentityProviderDto>(fetched.IsFailure ? fetched.Error : changed.Value.Check(fetched.Value).Error);
            }

            metadata = fetched.Value;
        }

        // A new token address would be sent the secret that is already stored, so the secret has to be typed again.
        var redirected = metadata.TokenEndpoint != current.Metadata.TokenEndpoint;
        if (redirected && input.ClientSecret is null)
        {
            return Result.Failure<IdentityProviderDto>(Error.Validation("idp.client_secret_required", "The token address changes: enter the client secret again."));
        }

        var reference = current.SecretRef;
        if (input.ClientSecret is { } secret)
        {
            if (!ProviderErrors.ValidSecret(secret))
            {
                return Result.Failure<IdentityProviderDto>(ProviderErrors.SecretInvalid);
            }

            if (!secrets.Available)
            {
                return Result.Failure<IdentityProviderDto>(ProviderErrors.SecretStore);
            }

            reference = await secrets.StoreAsync(organization, old.Id, secret, cancellationToken);
        }

        var stored = new StoredProvider(changed.Value, metadata, reference, current.RowVersion + 1);
        await providers.UpdateAsync(stored, cancellationToken);
        return Result.Success(IdentityProviderDto.Of(stored));
    }
}

public sealed record DeleteProviderCommand(string Alias)
    : ICommand<IdentityProviderDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<IdentityProviderDto>
{
    string IPermissionGuarded.Permission => "idp.manage";

    string IAuditedCommand.AuditAction => "idp.delete";

    AuditDetails IAuditedCommand<IdentityProviderDto>.Audit(IdentityProviderDto response, OrganizationId? organization) => AuditDetails.On("identity-provider", response.Alias);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class DeleteProviderHandler(IProviderStore providers, IProviderSecrets secrets, IOrganizationContextAccessor context) : ICommandHandler<DeleteProviderCommand, IdentityProviderDto>
{
    public async Task<Result<IdentityProviderDto>> HandleAsync(DeleteProviderCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await providers.FindAsync(command.Alias, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<IdentityProviderDto>(ProviderErrors.NotFound);
        }

        await providers.DeleteAsync(current.Provider.Id, cancellationToken);
        if (current.SecretRef is not null && secrets.Available)
        {
            await secrets.RemoveAsync(organization, current.Provider.Id, cancellationToken);
        }

        return Result.Success(IdentityProviderDto.Of(current));
    }
}

/// <summary>Reads the provider's metadata again, as after it moved an endpoint. The stored secret would follow a new token address, so that change is refused here: update with the secret.</summary>
public sealed record DiscoverProviderCommand(string Alias)
    : ICommand<DiscoverResultDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<DiscoverResultDto>
{
    string IPermissionGuarded.Permission => "idp.manage";

    string IAuditedCommand.AuditAction => "idp.discover";

    AuditDetails IAuditedCommand<DiscoverResultDto>.Audit(DiscoverResultDto response, OrganizationId? organization) => AuditDetails.On("identity-provider", Alias);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class DiscoverProviderHandler(IProviderStore providers, IProviderDiscovery discovery) : ICommandHandler<DiscoverProviderCommand, DiscoverResultDto>
{
    public async Task<Result<DiscoverResultDto>> HandleAsync(DiscoverProviderCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await providers.FindAsync(command.Alias, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<DiscoverResultDto>(ProviderErrors.NotFound);
        }

        var fetched = await discovery.FetchAsync(current.Provider.DiscoveryUrl, cancellationToken);
        if (fetched.IsFailure)
        {
            return Result.Failure<DiscoverResultDto>(fetched.Error);
        }

        var metadata = fetched.Value;
        if (current.Provider.Check(metadata) is { IsFailure: true } unusable)
        {
            return Result.Failure<DiscoverResultDto>(unusable.Error);
        }

        List<string> warnings = [];
        if (metadata.TokenEndpoint != current.Metadata.TokenEndpoint)
        {
            warnings.Add("The token address changed. Nothing was saved: update the provider and enter the client secret again.");
        }
        else
        {
            await providers.UpdateAsync(current with { Metadata = metadata, RowVersion = current.RowVersion + 1 }, cancellationToken);
        }

        if (metadata.CodeChallengeMethods is null)
        {
            warnings.Add("The provider does not say that it supports PKCE.");
        }

        var endpoints = new Dictionary<string, string>
        {
            ["authorization"] = metadata.AuthorizationEndpoint!,
            ["token"] = metadata.TokenEndpoint!,
            ["jwks"] = metadata.JwksUri!,
        };
        return Result.Success(new DiscoverResultDto(metadata.Issuer!, endpoints, warnings));
    }
}

/// <summary>Reads, behind <c>idp.read</c>.</summary>
public sealed class ProviderQueries(IProviderStore providers, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<IdentityProviderPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("idp.read", cancellationToken))
        {
            return Result.Failure<IdentityProviderPage>(Denied);
        }

        var size = Math.Clamp(limit ?? 50, 1, 100);
        var rows = await InTransactionAsync(() => providers.ListAsync(size + 1, cursor, cancellationToken), cancellationToken);
        var page = rows.Take(size).ToList();
        return Result.Success(new IdentityProviderPage([.. page.Select(IdentityProviderDto.Of)], rows.Count > size ? page[^1].Provider.Alias : null));
    }

    public async Task<Result<IdentityProviderDto>> GetAsync(string alias, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("idp.read", cancellationToken))
        {
            return Result.Failure<IdentityProviderDto>(Denied);
        }

        var found = await InTransactionAsync(() => providers.FindAsync(alias, forUpdate: false, cancellationToken), cancellationToken);
        return found is null ? Result.Failure<IdentityProviderDto>(ProviderErrors.NotFound) : Result.Success(IdentityProviderDto.Of(found));
    }

    public async Task<Result<MappersDto>> MappersAsync(string alias, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("idp.read", cancellationToken))
        {
            return Result.Failure<MappersDto>(Denied);
        }

        var mappers = await InTransactionAsync(
            async () => await providers.FindAsync(alias, forUpdate: false, cancellationToken) is { } found ? await providers.MappersAsync(found.Provider.Id, cancellationToken) : null,
            cancellationToken);
        return mappers is null ? Result.Failure<MappersDto>(ProviderErrors.NotFound) : Result.Success(new MappersDto(mappers));
    }

    private static Error Denied => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    private async Task<T> InTransactionAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await read();
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
