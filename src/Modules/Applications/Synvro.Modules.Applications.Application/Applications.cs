using System.Security.Cryptography;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Application;

/// <summary>A secret key used to key the hash of client secrets (security-baseline: HMAC-SHA-256 with a pepper).</summary>
public sealed record Pepper(short Id, byte[] Key);

/// <summary>Source of peppers. Module 006/OpenBao provides the production one; until then it is configured. No pepper means no secret can be issued or verified (fail closed).</summary>
public interface IClientSecretPepperSource
{
    Pepper? Current { get; }

    Pepper? Find(short id);
}

/// <summary>Generates and verifies client secrets: 256-bit random values, stored only as HMAC-SHA-256(pepper, secret), compared in constant time.</summary>
public sealed class ClientSecrets(IClientSecretPepperSource peppers)
{
    public bool IsAvailable => peppers.Current is not null;

    /// <summary>A new secret and its credential, or null without a pepper.</summary>
    public (string Secret, ClientCredential Credential)? Issue(DateTimeOffset now)
    {
        if (peppers.Current is not { } pepper)
        {
            return null;
        }

        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (secret, new ClientCredential(Guid.CreateVersion7(), Hash(secret, pepper), pepper.Id, CredentialState.Active, null, now));
    }

    public bool Verify(string presented, ClientCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return peppers.Find(credential.PepperId) is { } pepper && CryptographicOperations.FixedTimeEquals(Hash(presented, pepper), credential.SecretHash);
    }

    private static byte[] Hash(string secret, Pepper pepper) => HMACSHA256.HashData(pepper.Key, System.Text.Encoding.UTF8.GetBytes(secret));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Authenticates a client: the application must be Active and one usable credential must match. Every usable credential is checked so timing does not reveal which one matched.</summary>
public static class ClientAuthenticator
{
    public static bool Authenticate(OAuthApplication application, string? secret, DateTimeOffset now, ClientSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(secrets);
        if (application.Status != ApplicationStatus.Active || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        var matched = false;
        foreach (var credential in application.Credentials.Where(c => c.IsUsableAt(now)))
        {
            matched |= secrets.Verify(secret, credential);
        }

        return matched;
    }
}

public interface IApplicationStore
{
    /// <summary>Adds the application with its redirect URIs, scopes and credentials. False when the <c>client_id</c> is taken in this organization.</summary>
    Task<bool> AddAsync(OAuthApplication application, CancellationToken cancellationToken);

    /// <summary>The application, unless it is deleted: a deleted one is not found.</summary>
    Task<OAuthApplication?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The name, of a deleted application too, so that records about it stay readable.</summary>
    async Task<string?> FindNameAsync(Guid id, CancellationToken cancellationToken) => (await FindAsync(id, cancellationToken))?.Name;

    /// <summary>The current organization's client the platform manages for this purpose, if any (at most one).</summary>
    Task<OAuthApplication?> FindBySystemPurposeAsync(string purpose, CancellationToken cancellationToken);

    /// <summary>Applications of the current organization in id order, after <paramref name="after"/> when given.</summary>
    Task<IReadOnlyList<OAuthApplication>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Persists status and credential changes.</summary>
    Task<bool> UpdateAsync(OAuthApplication application, CancellationToken cancellationToken, int? expectedVersion = null);
}

internal static class AppMapper
{
    public static ApplicationDto ToDto(OAuthApplication a) =>
        new(a.Id, a.ClientId, a.Name, ApplicationTypes.ToWire(a.Type), a.Status.ToString(), a.GrantTypes, a.RedirectUris, a.AllowedScopes, a.FirstParty, a.BackchannelLogoutUri, a.MfaRequired, a.RowVersion) { ConsentMode = a.ConsentMode, PostLogoutUris = a.PostLogoutUris, AllowedOrigins = a.AllowedOrigins, BackchannelLogoutSessionRequired = a.BackchannelLogoutSessionRequired, AssignmentRequired = a.AssignmentRequired, RequirePkce = a.RequirePkce, IdTokenSigningAlg = a.IdTokenSigningAlg, TokenLifetimes = ToDto(a.Lifetimes), JwksUri = a.JwksUri };

    public static TokenLifetimesDto ToDto(TokenLifetimes l) => new(l.AccessTokenMinutes, l.IdTokenMinutes, l.RefreshTokenMinutes);

    public static Guid Org(IOrganizationContextAccessor context) => (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;

    public static Task PublishAsync(IEventOutbox outbox, string type, object data, Guid organization, ICorrelationContext correlation, ICurrentActor actor, IClock clock, CancellationToken ct) =>
        outbox.EnqueueAsync(EventEnvelope.Create(type, new OrganizationId(organization), correlation.Id, actor.Actor, data, clock), ct);

    public static Error PepperUnavailable() => Error.Unavailable("application.pepper_unavailable", "Client secrets cannot be issued: no secret pepper is configured.");
}

/// <summary>FR-APP-001/002/003: register an application. The client secret, when one is generated, is returned in this response only. <c>GenerateSecret</c> null means: a secret for the types that can keep one, none for public clients.</summary>
public sealed record CreateApplicationCommand(string? Name, string? Type, IReadOnlyList<string>? RedirectUris, IReadOnlyList<string>? AllowedScopes, IReadOnlyList<string>? GrantTypes, bool? GenerateSecret, string? IdempotencyKey, bool FirstParty = false, IReadOnlyList<string>? PostLogoutUris = null, string? ConsentMode = null, string? ClientId = null, IReadOnlyList<string>? AllowedOrigins = null, bool? RequirePkce = null, string? IdTokenSigningAlg = null)
    : ICommand<CreatedApplicationDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<CreatedApplicationDto>, IIdempotentCommand, IReplaysWithoutSecrets<CreatedApplicationDto>
{
    CreatedApplicationDto IReplaysWithoutSecrets<CreatedApplicationDto>.ForReplay(CreatedApplicationDto response) => response with { ClientSecret = null };

    string IPermissionGuarded.Permission => "app.create";

    string IAuditedCommand.AuditAction => "application.create";

    AuditDetails IAuditedCommand<CreatedApplicationDto>.Audit(CreatedApplicationDto response, OrganizationId? organization) => AuditDetails.On("application", response.Application.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateApplicationHandler(
    IApplicationStore store,
    ClientSecrets secrets,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IScopeStore scopes) : ICommandHandler<CreateApplicationCommand, CreatedApplicationDto>
{
    public async Task<Result<CreatedApplicationDto>> HandleAsync(CreateApplicationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!ApplicationTypes.TryParse(command.Type, out var type))
        {
            return Result.Failure<CreatedApplicationDto>(Error.Validation("application.type_invalid", "Unknown application type."));
        }

        if (command.GenerateSecret == true && !ApplicationTypes.AllowsSecret(type))
        {
            return Result.Failure<CreatedApplicationDto>(Error.Validation("application.secret_not_allowed", "This application type cannot have a client secret."));
        }

        var organization = AppMapper.Org(context);
        if (!string.IsNullOrEmpty(command.ClientId) && ClientIds.Check(command.ClientId) is { } refused)
        {
            return Result.Failure<CreatedApplicationDto>(refused);
        }

        var clientId = string.IsNullOrEmpty(command.ClientId) ? NewClientId() : command.ClientId;
        var created = OAuthApplication.Create(organization, clientId, command.Name, type, command.GrantTypes, command.RedirectUris, command.AllowedScopes, command.FirstParty, command.PostLogoutUris, consentMode: command.ConsentMode);
        if (created.IsFailure)
        {
            return Result.Failure<CreatedApplicationDto>(created.Error);
        }

        var application = created.Value;
        if (application.Choose(command.RequirePkce, command.IdTokenSigningAlg) is { IsFailure: true } refusedChoice)
        {
            return Result.Failure<CreatedApplicationDto>(refusedChoice.Error);
        }

        if (command.AllowedOrigins is { Count: > 0 })
        {
            if (command.AllowedOrigins.Count > ReplaceApplicationUrisHandler.MaxUris)
            {
                return Result.Failure<CreatedApplicationDto>(Error.Validation("application.uris_invalid", $"A list of at most {ReplaceApplicationUrisHandler.MaxUris} origins is required."));
            }

            if (application.ReplaceAllowedOrigins(command.AllowedOrigins) is { IsFailure: true } refusedOrigins)
            {
                return Result.Failure<CreatedApplicationDto>(refusedOrigins.Error);
            }
        }

        if (!await ScopeRegistration.AllKnownAsync(scopes, application.AllowedScopes, [], cancellationToken))
        {
            return Result.Failure<CreatedApplicationDto>(ScopeRegistration.Unknown("application"));
        }

        string? secret = null;
        if (command.GenerateSecret ?? ApplicationTypes.AllowsSecret(type))
        {
            if (secrets.Issue(clock.UtcNow) is not { } issued)
            {
                return Result.Failure<CreatedApplicationDto>(AppMapper.PepperUnavailable());
            }

            secret = issued.Secret;
            application.AddCredential(issued.Credential);
        }

        if (!await store.AddAsync(application, cancellationToken))
        {
            return Result.Failure<CreatedApplicationDto>(Error.Conflict("application.client_id_taken", "An application with this client id already exists."));
        }

        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationCreated, new ApplicationCreated(application.Id, application.ClientId, ApplicationTypes.ToWire(type)), organization, correlation, actor, clock, cancellationToken);
        return Result.Success(new CreatedApplicationDto(AppMapper.ToDto(application), secret));
    }

    /// <summary>Drawn again in the rare case that it has a reserved form.</summary>
    private static string NewClientId()
    {
        string id;
        do
        {
            id = ClientSecrets.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
        }
        while (ClientIds.Check(id) is not null);

        return id;
    }
}

/// <summary>FR-APP-002: rotate the client secret. The old secret keeps working for the overlap (0 to 168 hours), then only the new one. With <c>CredentialId</c> only that credential is ended; without, every active one.</summary>
public sealed record RotateClientSecretCommand(Guid ApplicationId, int OverlapHours, Guid? CredentialId = null, string? IdempotencyKey = null)
    : ICommand<RotatedSecretDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RotatedSecretDto>, IIdempotentCommand, IReplaysWithoutSecrets<RotatedSecretDto>
{
    RotatedSecretDto IReplaysWithoutSecrets<RotatedSecretDto>.ForReplay(RotatedSecretDto response) => response with { ClientSecret = string.Empty };

    string IPermissionGuarded.Permission => "app.secret.rotate";

    string IAuditedCommand.AuditAction => "application.secret.rotate";

    AuditDetails IAuditedCommand<RotatedSecretDto>.Audit(RotatedSecretDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class RotateClientSecretHandler(
    IApplicationStore store,
    ClientSecrets secrets,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<RotateClientSecretCommand, RotatedSecretDto>
{
    public async Task<Result<RotatedSecretDto>> HandleAsync(RotateClientSecretCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var application = await store.FindAsync(command.ApplicationId, cancellationToken);
        if (application is null)
        {
            return Result.Failure<RotatedSecretDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (secrets.Issue(clock.UtcNow) is not { } issued)
        {
            return Result.Failure<RotatedSecretDto>(AppMapper.PepperUnavailable());
        }

        var rotated = command.CredentialId is { } named
            ? application.RotateCredential(named, issued.Credential, TimeSpan.FromHours(command.OverlapHours), clock.UtcNow)
            : application.RotateSecret(issued.Credential, TimeSpan.FromHours(command.OverlapHours), clock.UtcNow);
        if (rotated.IsFailure)
        {
            return Result.Failure<RotatedSecretDto>(rotated.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ClientSecretRotated, new ClientSecretRotated(application.Id, issued.Credential.Id), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(new RotatedSecretDto(application.Id, issued.Secret, rotated.Value, issued.Credential.Id));
    }
}

/// <summary>FR-APP-002: register a public key the client signs its assertions with (<c>private_key_jwt</c>). It proves who the client is, so it is guarded like a secret.</summary>
public sealed record RegisterClientKeyCommand(Guid ApplicationId, string? Jwk)
    : ICommand<CredentialInfoDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<CredentialInfoDto>
{
    string IPermissionGuarded.Permission => "app.secret.rotate";

    string IAuditedCommand.AuditAction => "application.key.register";

    AuditDetails IAuditedCommand<CredentialInfoDto>.Audit(CredentialInfoDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class RegisterClientKeyHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<RegisterClientKeyCommand, CredentialInfoDto>
{
    public async Task<Result<CredentialInfoDto>> HandleAsync(RegisterClientKeyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<CredentialInfoDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (application.AddKey(command.Jwk, clock.UtcNow) is var added && added.IsFailure)
        {
            return Result.Failure<CredentialInfoDto>(added.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString(), ["keys"]), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        var key = added.Value;
        return Result.Success(new CredentialInfoDto(key.Id, CredentialKinds.PrivateKeyJwt, key.State.ToString(), key.ExpiresAt, key.CreatedAt));
    }
}

/// <summary>The public keys a client publishes at an address (FR-APP-002, AS-APP-04). The fetch is guarded against private and reserved addresses (AB-16).</summary>
public interface IClientKeySource
{
    /// <summary>The usable public keys found there now, or why there are none to use.</summary>
    Task<Result<IReadOnlyList<string>>> FetchAsync(string uri, CancellationToken cancellationToken);
}

/// <summary>FR-APP-002: set or remove the address the client publishes its keys at. It decides who can authenticate as the client, so it is guarded like a secret.</summary>
public sealed record SetClientJwksUriCommand(Guid ApplicationId, string? JwksUri)
    : ICommand<ClientJwksUriDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<ClientJwksUriDto>
{
    string IPermissionGuarded.Permission => "app.secret.rotate";

    string IAuditedCommand.AuditAction => "application.jwks_uri.set";

    AuditDetails IAuditedCommand<ClientJwksUriDto>.Audit(ClientJwksUriDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetClientJwksUriHandler(
    IApplicationStore store,
    IClientKeySource keys,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<SetClientJwksUriCommand, ClientJwksUriDto>
{
    public async Task<Result<ClientJwksUriDto>> HandleAsync(SetClientJwksUriCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<ClientJwksUriDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (application.SetJwksUri(command.JwksUri) is { IsFailure: true } refused)
        {
            return Result.Failure<ClientJwksUriDto>(refused.Error);
        }

        if (application.JwksUri is { } uri && await keys.FetchAsync(uri, cancellationToken) is { IsFailure: true } unusable)
        {
            return Result.Failure<ClientJwksUriDto>(unusable.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString(), ["jwksUri"]), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(new ClientJwksUriDto(application.JwksUri));
    }
}

/// <summary>FR-APP-002: end one client secret at once (a leaked secret). Existing tokens stay valid; disable the application to end them.</summary>
public sealed record RevokeCredentialCommand(Guid ApplicationId, Guid CredentialId)
    : ICommand<CredentialInfoDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<CredentialInfoDto>
{
    string IPermissionGuarded.Permission => "app.secret.rotate";

    string IAuditedCommand.AuditAction => "application.secret.revoke";

    AuditDetails IAuditedCommand<CredentialInfoDto>.Audit(CredentialInfoDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class RevokeCredentialHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<RevokeCredentialCommand, CredentialInfoDto>
{
    public async Task<Result<CredentialInfoDto>> HandleAsync(RevokeCredentialCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var application = await store.FindAsync(command.ApplicationId, cancellationToken);
        if (application is null)
        {
            return Result.Failure<CredentialInfoDto>(Error.NotFound("application.not_found", "No such application."));
        }

        var revoked = application.RevokeCredential(command.CredentialId);
        if (revoked.IsFailure)
        {
            return Result.Failure<CredentialInfoDto>(revoked.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ClientSecretRevoked, new ClientSecretRevoked(application.Id, command.CredentialId), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        if (application.Keys.FirstOrDefault(x => x.Id == command.CredentialId) is { } key)
        {
            return Result.Success(new CredentialInfoDto(key.Id, CredentialKinds.PrivateKeyJwt, key.State.ToString(), key.ExpiresAt, key.CreatedAt));
        }

        var c = application.Credentials.First(x => x.Id == command.CredentialId);
        return Result.Success(new CredentialInfoDto(c.Id, CredentialKinds.Secret, c.State.ToString(), c.ExpiresAt, c.CreatedAt));
    }
}

/// <summary>FR-APP-003: replace the redirect URIs or the post-logout URIs of an application (exact match, no wildcards). The new list applies to the next request.</summary>
public sealed record ReplaceApplicationUrisCommand(Guid ApplicationId, bool PostLogout, IReadOnlyList<string>? Values)
    : ICommand<UriListDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UriListDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => PostLogout ? "application.post_logout_uris.replace" : "application.redirect_uris.replace";

    AuditDetails IAuditedCommand<UriListDto>.Audit(UriListDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class ReplaceApplicationUrisHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<ReplaceApplicationUrisCommand, UriListDto>
{
    public const int MaxUris = 50;

    public async Task<Result<UriListDto>> HandleAsync(ReplaceApplicationUrisCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Values is null || command.Values.Count > MaxUris)
        {
            return Result.Failure<UriListDto>(Error.Validation("application.uris_invalid", $"A list of at most {MaxUris} URIs is required."));
        }

        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<UriListDto>(Error.NotFound("application.not_found", "No such application."));
        }

        var changed = command.PostLogout ? application.ReplacePostLogoutUris(command.Values) : application.ReplaceRedirectUris(command.Values);
        if (changed.IsFailure)
        {
            return Result.Failure<UriListDto>(changed.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(
            outbox,
            ApplicationEventTypes.ApplicationUpdated,
            new ApplicationUpdated(application.Id, application.Status.ToString(), [command.PostLogout ? "postLogoutUris" : "redirectUris"]),
            AppMapper.Org(context),
            correlation,
            actor,
            clock,
            cancellationToken);
        return Result.Success(new UriListDto(command.PostLogout ? application.PostLogoutUris : application.RedirectUris));
    }
}

/// <summary>FR-APP-003, AS-APP-06 (gap G-47): replace the CORS origins of an application (exact, canonical, no wildcards). The new list applies to the next request.</summary>
public sealed record ReplaceApplicationOriginsCommand(Guid ApplicationId, IReadOnlyList<string>? Values)
    : ICommand<UriListDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UriListDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => "application.allowed_origins.replace";

    AuditDetails IAuditedCommand<UriListDto>.Audit(UriListDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class ReplaceApplicationOriginsHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<ReplaceApplicationOriginsCommand, UriListDto>
{
    public async Task<Result<UriListDto>> HandleAsync(ReplaceApplicationOriginsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Values is null || command.Values.Count > ReplaceApplicationUrisHandler.MaxUris)
        {
            return Result.Failure<UriListDto>(Error.Validation("application.uris_invalid", $"A list of at most {ReplaceApplicationUrisHandler.MaxUris} origins is required."));
        }

        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<UriListDto>(Error.NotFound("application.not_found", "No such application."));
        }

        var changed = application.ReplaceAllowedOrigins(command.Values);
        if (changed.IsFailure)
        {
            return Result.Failure<UriListDto>(changed.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString(), ["allowedOrigins"]), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(new UriListDto(application.AllowedOrigins));
    }
}

/// <summary>FR-APP-003, FR-AUT-004: set (or, with a null URI, clear) the back-channel logout endpoint of an application. Applies to the next session that ends.</summary>
public sealed record SetBackchannelLogoutCommand(Guid ApplicationId, string? Uri, bool SessionRequired)
    : ICommand<BackchannelLogoutDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<BackchannelLogoutDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => "application.backchannel_logout.set";

    AuditDetails IAuditedCommand<BackchannelLogoutDto>.Audit(BackchannelLogoutDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetBackchannelLogoutHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<SetBackchannelLogoutCommand, BackchannelLogoutDto>
{
    public async Task<Result<BackchannelLogoutDto>> HandleAsync(SetBackchannelLogoutCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<BackchannelLogoutDto>(Error.NotFound("application.not_found", "No such application."));
        }

        var changed = application.SetBackchannelLogout(command.Uri, command.SessionRequired);
        if (changed.IsFailure)
        {
            return Result.Failure<BackchannelLogoutDto>(changed.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(
            outbox,
            ApplicationEventTypes.ApplicationUpdated,
            new ApplicationUpdated(application.Id, application.Status.ToString(), ["backchannelLogout"]),
            AppMapper.Org(context),
            correlation,
            actor,
            clock,
            cancellationToken);
        return Result.Success(new BackchannelLogoutDto(application.BackchannelLogoutUri, application.BackchannelLogoutSessionRequired));
    }
}

/// <summary>FR-MFA-004: require (or stop requiring) a second factor of everyone who signs in to the application. Applies to the next authorization request.</summary>
public sealed record SetApplicationMfaPolicyCommand(Guid ApplicationId, bool Required)
    : ICommand<MfaPolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<MfaPolicyDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => "application.mfa_policy.set";

    AuditDetails IAuditedCommand<MfaPolicyDto>.Audit(MfaPolicyDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetApplicationMfaPolicyHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<SetApplicationMfaPolicyCommand, MfaPolicyDto>
{
    public async Task<Result<MfaPolicyDto>> HandleAsync(SetApplicationMfaPolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<MfaPolicyDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (application.SetMfaRequired(command.Required) is { IsFailure: true } refused)
        {
            return Result.Failure<MfaPolicyDto>(refused.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(
            outbox,
            ApplicationEventTypes.ApplicationUpdated,
            new ApplicationUpdated(application.Id, application.Status.ToString(), ["mfaRequired"]),
            AppMapper.Org(context),
            correlation,
            actor,
            clock,
            cancellationToken);
        return Result.Success(new MfaPolicyDto(application.MfaRequired));
    }
}

/// <summary>FR-APP-004, AS-APP-08: limit an application to the people assigned to it, or open it to everyone of the organization. Applies to the next authorization and token request.</summary>
public sealed record SetApplicationAssignmentPolicyCommand(Guid ApplicationId, bool Required)
    : ICommand<AssignmentPolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<AssignmentPolicyDto>
{
    string IPermissionGuarded.Permission => "app.assign";

    string IAuditedCommand.AuditAction => "application.assignment_policy.set";

    AuditDetails IAuditedCommand<AssignmentPolicyDto>.Audit(AssignmentPolicyDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetApplicationAssignmentPolicyHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<SetApplicationAssignmentPolicyCommand, AssignmentPolicyDto>
{
    public async Task<Result<AssignmentPolicyDto>> HandleAsync(SetApplicationAssignmentPolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<AssignmentPolicyDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (application.SetAssignmentRequired(command.Required) is { IsFailure: true } refused)
        {
            return Result.Failure<AssignmentPolicyDto>(refused.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(
            outbox,
            ApplicationEventTypes.ApplicationUpdated,
            new ApplicationUpdated(application.Id, application.Status.ToString(), ["assignmentRequired"]),
            AppMapper.Org(context),
            correlation,
            actor,
            clock,
            cancellationToken);
        return Result.Success(new AssignmentPolicyDto(application.AssignmentRequired));
    }
}

/// <summary>FR-APP-001: change an application (merge semantics: an absent field is unchanged). Last write wins; the application type cannot change.</summary>
public sealed record PatchApplicationCommand(Guid ApplicationId, string? Name, IReadOnlyList<string>? GrantTypes, IReadOnlyList<string>? Scopes, bool? FirstParty, int? IfMatch = null, string? ConsentMode = null, bool? RequirePkce = null, string? IdTokenSigningAlg = null)
    : ICommand<ApplicationDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ApplicationDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => "application.update";

    AuditDetails IAuditedCommand<ApplicationDto>.Audit(ApplicationDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class PatchApplicationHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IScopeStore scopes) : ICommandHandler<PatchApplicationCommand, ApplicationDto>
{
    public async Task<Result<ApplicationDto>> HandleAsync(PatchApplicationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<ApplicationDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<ApplicationDto>(Error.Validation("application.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.Name is null && command.GrantTypes is null && command.Scopes is null && command.FirstParty is null && command.ConsentMode is null && command.RequirePkce is null && command.IdTokenSigningAlg is null)
        {
            return Result.Failure<ApplicationDto>(Error.Validation("application.patch_empty", "At least one field to change is required."));
        }

        if (application.RowVersion != expected)
        {
            return Result.Failure<ApplicationDto>(Error.Conflict("application.stale_version", "The application was changed by someone else; reload and retry."));
        }

        string[] held = [.. application.AllowedScopes];
        var changed = application.Update(command.Name, command.GrantTypes, command.Scopes, command.FirstParty, command.ConsentMode);
        if (changed.IsFailure)
        {
            return Result.Failure<ApplicationDto>(changed.Error);
        }

        if (application.Choose(command.RequirePkce, command.IdTokenSigningAlg) is { IsFailure: true } refusedChoice)
        {
            return Result.Failure<ApplicationDto>(refusedChoice.Error);
        }

        if (!await ScopeRegistration.AllKnownAsync(scopes, command.Scopes, held, cancellationToken))
        {
            return Result.Failure<ApplicationDto>(ScopeRegistration.Unknown("application"));
        }

        if (!await store.UpdateAsync(application, cancellationToken, expected))
        {
            return Result.Failure<ApplicationDto>(Error.Conflict("application.stale_version", "The application was changed by someone else; reload and retry."));
        }

        var fields = new List<string>();
        if (command.Name is not null) { fields.Add("name"); }
        if (command.GrantTypes is not null) { fields.Add("grantTypes"); }
        if (command.Scopes is not null) { fields.Add("scopes"); }
        if (command.FirstParty is not null) { fields.Add("firstParty"); }
        if (command.ConsentMode is not null) { fields.Add("consentMode"); }
        if (command.RequirePkce is not null) { fields.Add("requirePkce"); }
        if (command.IdTokenSigningAlg is not null) { fields.Add("idTokenSigningAlg"); }
        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString(), fields), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(AppMapper.ToDto(application) with { RowVersion = expected + 1 });
    }
}

/// <summary>FR-OID-005, FR-APP-004, AS-OID-07: the token lifetimes of one application; an absent value is the organization's.</summary>
public sealed record SetApplicationTokenPolicyCommand(Guid ApplicationId, TokenLifetimesDto Lifetimes)
    : ICommand<TokenLifetimesDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<TokenLifetimesDto>
{
    string IPermissionGuarded.Permission => "app.policy.manage";

    string IAuditedCommand.AuditAction => "application.token_policy.set";

    AuditDetails IAuditedCommand<TokenLifetimesDto>.Audit(TokenLifetimesDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetApplicationTokenPolicyHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IOrganizationTokenPolicy? organizationPolicy = null) : ICommandHandler<SetApplicationTokenPolicyCommand, TokenLifetimesDto>
{
    public async Task<Result<TokenLifetimesDto>> HandleAsync(SetApplicationTokenPolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.ApplicationId, cancellationToken) is not { } application)
        {
            return Result.Failure<TokenLifetimesDto>(Error.NotFound("application.not_found", "No such application."));
        }

        var asked = command.Lifetimes;
        var ceiling = organizationPolicy is null ? TokenLifetimes.None : await organizationPolicy.ReadAsync(AppMapper.Org(context), cancellationToken);
        if (application.SetLifetimes(new TokenLifetimes(asked.AccessTokenMinutes, asked.IdTokenMinutes, asked.RefreshTokenMinutes), ceiling) is { IsFailure: true } refused)
        {
            return Result.Failure<TokenLifetimesDto>(refused.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        await AppMapper.PublishAsync(
            outbox,
            ApplicationEventTypes.ApplicationUpdated,
            new ApplicationUpdated(application.Id, application.Status.ToString(), ["tokenLifetimes"]),
            AppMapper.Org(context),
            correlation,
            actor,
            clock,
            cancellationToken);
        return Result.Success(AppMapper.ToDto(application.Lifetimes));
    }
}

/// <summary>FR-APP-001 / BR-011: activate or deactivate an application. A disabled application cannot authenticate.</summary>
public sealed record SetApplicationStatusCommand(Guid ApplicationId, bool Active)
    : ICommand<ApplicationDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ApplicationDto>
{
    string IPermissionGuarded.Permission => "app.update";

    string IAuditedCommand.AuditAction => Active ? "application.activate" : "application.deactivate";

    AuditDetails IAuditedCommand<ApplicationDto>.Audit(ApplicationDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

public sealed class SetApplicationStatusHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IClientTokenRevoker? tokens = null) : ICommandHandler<SetApplicationStatusCommand, ApplicationDto>
{
    public async Task<Result<ApplicationDto>> HandleAsync(SetApplicationStatusCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var application = await store.FindAsync(command.ApplicationId, cancellationToken);
        if (application is null)
        {
            return Result.Failure<ApplicationDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (!command.Active && application.SystemPurpose == SystemPurposes.AdminSignIn)
        {
            return Result.Failure<ApplicationDto>(Error.Conflict("application.system_managed", "Administrators sign in through this client, so it cannot be deactivated."));
        }

        if (command.Active)
        {
            application.Activate();
        }
        else
        {
            application.Disable();
        }

        await store.UpdateAsync(application, cancellationToken);
        if (!command.Active && tokens is not null)
        {
            // BR-011: a disabled application's tokens stop working now, not when they expire (FR-OID-007).
            await tokens.RevokeForClientAsync(application.OrganizationId, application.ClientId, cancellationToken);
        }

        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString()), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(AppMapper.ToDto(application));
    }
}


public sealed record DeleteApplicationCommand(Guid ApplicationId)
    : ICommand<ApplicationDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<ApplicationDto>
{
    string IPermissionGuarded.Permission => "app.delete";

    string IAuditedCommand.AuditAction => "application.delete";

    AuditDetails IAuditedCommand<ApplicationDto>.Audit(ApplicationDto response, OrganizationId? organization) => AuditDetails.On("application", ApplicationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("application", ApplicationId);
}

/// <summary>FR-APP-001: deletes a disabled application by marking it; the row stays, so its client id is never used again.</summary>
public sealed class DeleteApplicationHandler(
    IApplicationStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IClientTokenRevoker? tokens = null) : ICommandHandler<DeleteApplicationCommand, ApplicationDto>
{
    public async Task<Result<ApplicationDto>> HandleAsync(DeleteApplicationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var application = await store.FindAsync(command.ApplicationId, cancellationToken);
        if (application is null)
        {
            return Result.Failure<ApplicationDto>(Error.NotFound("application.not_found", "No such application."));
        }

        if (application.SystemPurpose is not null)
        {
            return Result.Failure<ApplicationDto>(Error.Conflict("application.system_managed", "The platform manages this client, so it cannot be deleted."));
        }

        var deleted = application.Delete();
        if (deleted.IsFailure)
        {
            return Result.Failure<ApplicationDto>(deleted.Error);
        }

        await store.UpdateAsync(application, cancellationToken);
        if (tokens is not null)
        {
            await tokens.RevokeForClientAsync(application.OrganizationId, application.ClientId, cancellationToken);
        }

        await AppMapper.PublishAsync(outbox, ApplicationEventTypes.ApplicationUpdated, new ApplicationUpdated(application.Id, application.Status.ToString()), AppMapper.Org(context), correlation, actor, clock, cancellationToken);
        return Result.Success(AppMapper.ToDto(application));
    }
}

/// <summary>Read side of module 008 (permission <c>app.read</c>). Never returns a secret or a hash.</summary>
public sealed class ApplicationQueries(IApplicationStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 200;

    public async Task<Result<ApplicationDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("app.read", cancellationToken))
        {
            return Result.Failure<ApplicationDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(id, cancellationToken) is { } application
                ? Result.Success(AppMapper.ToDto(application))
                : Result.Failure<ApplicationDto>(Error.NotFound("application.not_found", "No such application."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<IReadOnlyList<CredentialInfoDto>>> ListCredentialsAsync(Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("app.read", cancellationToken))
        {
            return Result.Failure<IReadOnlyList<CredentialInfoDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            if (await store.FindAsync(applicationId, cancellationToken) is not { } application)
            {
                return Result.Failure<IReadOnlyList<CredentialInfoDto>>(Error.NotFound("application.not_found", "No such application."));
            }

            string Shown(CredentialState state, DateTimeOffset? expires) => state != CredentialState.Revoked && expires is { } e && e <= now ? nameof(CredentialState.Expired) : state.ToString();
            IReadOnlyList<CredentialInfoDto> items = [.. application.Credentials
                .Select(c => new CredentialInfoDto(c.Id, CredentialKinds.Secret, Shown(c.State, c.ExpiresAt), c.ExpiresAt, c.CreatedAt))
                .Concat(application.Keys.Select(k => new CredentialInfoDto(k.Id, CredentialKinds.PrivateKeyJwt, Shown(k.State, k.ExpiresAt), k.ExpiresAt, k.CreatedAt)))
                .OrderByDescending(c => c.CreatedAt)];
            return Result.Success(items);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<ApplicationPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("app.read", cancellationToken))
        {
            return Result.Failure<ApplicationPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var decoded))
            {
                return Result.Failure<ApplicationPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = decoded;
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, cancellationToken);
            var items = rows.Take(size).Select(AppMapper.ToDto).ToList();
            return Result.Success(new ApplicationPage(items, rows.Count > size ? Encode(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static string Encode(Guid id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string cursor, out Guid id)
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
