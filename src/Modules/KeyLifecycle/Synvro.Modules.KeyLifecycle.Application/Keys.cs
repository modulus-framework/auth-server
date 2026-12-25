using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.KeyLifecycle.Application;

/// <summary>Rotation policy (FR-KEY-003). Defaults of the data model: rotate after 90 days, keep the old key for validation 24 hours (must exceed the longest token lifetime plus skew).</summary>
public sealed record KeyPolicy(TimeSpan RotationAge, TimeSpan Overlap)
{
    public static KeyPolicy Default { get; } = new(TimeSpan.FromDays(90), TimeSpan.FromHours(24));
}

/// <summary>A key row as the service sees it.</summary>
public sealed record StoredKey(Guid Id, Guid OrganizationId, string Kid, string Algorithm, string State, string PublicJwk, string VaultRef, DateTimeOffset CreatedAt, DateTimeOffset? RetireAt, string Purpose = "signing", string? WrappedKey = null);

/// <summary>The private-key side, OpenBao Transit (ADR-006). Keys are created non-exportable; <c>Sign</c> returns the raw JWS signature.</summary>
public interface IKeyBackend
{
    /// <summary>Creates the key (idempotent) and returns its public JWK with the given <c>kid</c>.</summary>
    Task<string> CreateSigningKeyAsync(string vaultRef, string kid, string algorithm, CancellationToken cancellationToken);

    byte[] Sign(string vaultRef, string algorithm, ReadOnlySpan<byte> input);

    /// <summary>Creates the wrapping key (idempotent) and a fresh 256-bit data key; returns it wrapped. The plaintext is not returned: it is read again with <see cref="Unwrap"/>.</summary>
    Task<string> CreateWrappedDataKeyAsync(string vaultRef, CancellationToken cancellationToken);

    /// <summary>The 256-bit data key. Throws <see cref="KeysUnavailableException"/> when OpenBao cannot unwrap.</summary>
    byte[] Unwrap(string vaultRef, string wrappedKey);
}

public sealed record KeyStateRow(string Kid, string State, bool Revoked);

/// <summary>Persistence inside one organization (row-level security on <c>app.organization_id</c>). Every mutation runs under a per-organization advisory lock, so two instances never create two Active keys.</summary>
public interface IKeyStore
{
    /// <summary>Whether the organization's erasure has started (FR-RLM-010).</summary>
    Task<bool> IsUnderErasureAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>The requests to revoke a platform key that are Pending and not lapsed, oldest first (FR-KEY-004, AS-KEY-20).</summary>
    Task<IReadOnlyList<PlatformKeyApproval>> ListOpenRequestsAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Every key of the organization, of every purpose, as <c>kid</c>, state and whether it was ever revoked. One round trip: it runs on each request.</summary>
    Task<IReadOnlyList<KeyStateRow>> ListStatesAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Active and Retiring keys, Active first.</summary>
    IReadOnlyList<StoredKey> ListPublished(Guid organizationId, string purpose = KeyPurposes.Signing);

    /// <summary>Makes <paramref name="next"/> the Active key and the current Active one Retiring until <paramref name="retireAt"/>, atomically. <paramref name="onlyIfAgeExceeds"/> skips the change when the current Active key is younger (a concurrent rotation already happened) or, when there is none, always creates.</summary>
    Task<bool> ActivateAsync(Guid organizationId, StoredKey next, DateTimeOffset retireAt, TimeSpan? onlyIfAgeExceeds, string reason, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>All keys of the organization in every state, newest first (metadata only).</summary>
    Task<IReadOnlyList<KeyVersionDto>> ListAllAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Retiring keys whose <c>retire_at</c> has passed become Retired. Returns how many.</summary>
    Task<int> RetireExpiredAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The same change as <see cref="IKeyStore.ActivateAsync"/> inside the current command's unit of work, so the audit row and the key change commit or fail together (Constitution V).</summary>
public interface IKeyActivation
{
    Task<bool> ActivateAsync(StoredKey next, DateTimeOffset retireAt, TimeSpan? onlyIfAgeExceeds, string reason, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Marks an Active or Retiring key Revoked. For an Active key <paramref name="replacement"/> becomes Active in the same transaction, so issuance never stops. False when the key is not Active or Retiring.</summary>
    Task<bool> RevokeAsync(Guid organizationId, string kid, string reason, StoredKey? replacement, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Creates, rotates and retires the signing keys of one organization (FR-KEY-001, FR-KEY-003). Idempotent and resumable: a crash after the key was created in OpenBao leaves an unused key there, never a second Active one.</summary>
public static class KeyPurposes
{
    public const string Signing = "signing";
    public const string Encryption = "encryption";
}

/// <summary>The algorithms of signing keys (FR-KEY-001): every organization has an Active key of each. <c>ES256</c> signs access tokens and, unless an application chose <c>RS256</c>, ID and logout tokens.</summary>
public static class SigningAlgorithms
{
    public const string Es256 = "ES256";

    public const string Rs256 = "RS256";

    public static readonly IReadOnlyList<string> All = [Es256, Rs256];
}

public sealed class KeyService(IKeyStore store, IKeyBackend backend, KeyPolicy policy, TimeProvider time)
{
    public const string EncryptionAlgorithm = "A256KW";

    /// <summary>Creates the Active key of a purpose (for signing: of an algorithm) when there is none.</summary>
    public async Task<bool> EnsureAsync(Guid organizationId, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing, string algorithm = SigningAlgorithms.Es256)
    {
        if (store.ListPublished(organizationId, purpose).Any(k => k.State == KeyStates.Active && (purpose != KeyPurposes.Signing || k.Algorithm == algorithm)))
        {
            return false;
        }

        return await CreateAndActivateAsync(organizationId, purpose, algorithm, onlyIfAgeExceeds: null, "provisioned", cancellationToken);
    }

    /// <summary>Manual or scheduled rotation: the new key signs from now on and the old one stays published for the overlap.</summary>
    public Task<bool> RotateAsync(Guid organizationId, string reason, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing, string algorithm = SigningAlgorithms.Es256) =>
        CreateAndActivateAsync(organizationId, purpose, algorithm, onlyIfAgeExceeds: TimeSpan.Zero, reason, cancellationToken);

    /// <summary>The periodic job for one organization: first key, rotation by age, retirement after the overlap.</summary>
    public async Task MaintainAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var (purpose, algorithm) in new[] { (KeyPurposes.Signing, SigningAlgorithms.Es256), (KeyPurposes.Signing, SigningAlgorithms.Rs256), (KeyPurposes.Encryption, EncryptionAlgorithm) })
        {
            var keys = store.ListPublished(organizationId, purpose);
            if (keys.FirstOrDefault(k => k.State == KeyStates.Active && k.Algorithm == algorithm) is not { } active)
            {
                await CreateAndActivateAsync(organizationId, purpose, algorithm, null, "provisioned", cancellationToken);
            }
            else if (now - active.CreatedAt >= policy.RotationAge)
            {
                await CreateAndActivateAsync(organizationId, purpose, algorithm, policy.RotationAge, "scheduled", cancellationToken);
            }
        }

        await store.RetireExpiredAsync(organizationId, now, cancellationToken);
    }

    public TimeSpan Overlap => policy.Overlap;

    private async Task<bool> CreateAndActivateAsync(Guid organizationId, string purpose, string algorithm, TimeSpan? onlyIfAgeExceeds, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var next = await PrepareNextAsync(organizationId, now, cancellationToken, purpose, algorithm);
        return await store.ActivateAsync(organizationId, next, now + policy.Overlap, onlyIfAgeExceeds, reason, now, cancellationToken);
    }

    /// <summary>Creates the next key in OpenBao (idempotent by its random <c>kid</c>) without making it Active. An unused key left behind by a failed activation is harmless: it is never published.</summary>
    public async Task<StoredKey> PrepareNextAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing, string algorithm = SigningAlgorithms.Es256)
    {
        // Before OpenBao: the database would refuse the row, and the key made for it would stay there with no record.
        if (await store.IsUnderErasureAsync(organizationId, cancellationToken))
        {
            throw new KeysUnavailableException("The organization is being erased: no key is made for it.");
        }

        if (purpose == KeyPurposes.Encryption)
        {
            var dekKid = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var wrapRef = $"{organizationId:N}-{dekKid}";
            var wrapped = await backend.CreateWrappedDataKeyAsync(wrapRef, cancellationToken);
            return new StoredKey(Guid.CreateVersion7(), organizationId, dekKid, EncryptionAlgorithm, KeyStates.Active, "{}", wrapRef, now, null, KeyPurposes.Encryption, wrapped);
        }

        var kid = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        // One Transit key per kid; the name has a fixed-length organization id with no separator inside (ADR-006), so no name is a prefix of another.
        var vaultRef = $"{organizationId:N}-{kid}";
        var jwk = await backend.CreateSigningKeyAsync(vaultRef, kid, algorithm, cancellationToken);
        return new StoredKey(Guid.CreateVersion7(), organizationId, kid, algorithm, KeyStates.Active, jwk, vaultRef, now, null);
    }
}

/// <summary>FR-KEY-003: rotate on demand. The new key signs (or encrypts) from the next token; the old one stays published for the overlap. Audited in the same transaction.</summary>
public sealed record RotateKeysCommand(string? Reason, string? Purpose = null, string? Algorithm = null) : ICommand<KeyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<KeyVersionDto>
{
    string IPermissionGuarded.Permission => "key.rotate";

    string IAuditedCommand.AuditAction => "key.rotate";

    AuditDetails IAuditedCommand<KeyVersionDto>.Audit(KeyVersionDto response, OrganizationId? organization) => AuditDetails.On("key", response.Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RotateKeysHandler(
    KeyService keys,
    IKeyStore store,
    IKeyActivation activation,
    IKeyDirectory directory,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<RotateKeysCommand, KeyVersionDto>
{
    public const int MaxReasonLength = 200;

    public async Task<Result<KeyVersionDto>> HandleAsync(RotateKeysCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        if (command.Reason is { Length: > MaxReasonLength })
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.reason_too_long", $"The reason is at most {MaxReasonLength} characters."));
        }

        var purpose = command.Purpose ?? KeyPurposes.Signing;
        // Without an algorithm the ES256 key is rotated: the one that signs unless an application chose otherwise.
        var algorithm = command.Algorithm ?? (purpose == KeyPurposes.Encryption ? KeyService.EncryptionAlgorithm : SigningAlgorithms.Es256);
        var known = purpose switch
        {
            KeyPurposes.Signing => SigningAlgorithms.All.Contains(algorithm),
            KeyPurposes.Encryption => algorithm == KeyService.EncryptionAlgorithm,
            _ => false,
        };
        if (!known)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.purpose_unsupported", "Only ES256 and RS256 signing keys and A256KW encryption keys can be rotated."));
        }

        var now = clock.UtcNow;
        var previous = store.ListPublished(organization.Value, purpose).FirstOrDefault(k => k.State == KeyStates.Active && k.Algorithm == algorithm)?.Kid;
        StoredKey next;
        try
        {
            next = await keys.PrepareNextAsync(organization.Value, now, cancellationToken, purpose, algorithm);
        }
        catch (KeysUnavailableException)
        {
            return Result.Failure<KeyVersionDto>(Error.Unavailable("keys.unavailable", "The key store is not available. Try again shortly."));
        }

        var reason = string.IsNullOrWhiteSpace(command.Reason) ? "manual" : command.Reason.Trim();
        await activation.ActivateAsync(next, now + keys.Overlap, TimeSpan.Zero, reason, now, cancellationToken);
        directory.Invalidate(organization.Value);
        await outbox.EnqueueAsync(EventEnvelope.Create(KeyEventTypes.Rotated, organization, correlation.Id, actor.Actor, new KeyRotated(next.Kid, previous), clock), cancellationToken);
        return Result.Success(new KeyVersionDto(next.Kid, purpose, next.Algorithm, KeyStates.Active, now, null, null, now));
    }
}

/// <summary>
/// FR-KEY-004: emergency revocation of an organization's key. Needs step-up and a reason. The key is Revoked at once and leaves the JWKS; revoking the Active key activates a fresh one in the same transaction.
/// Keys of the Platform Organization are refused here: they need a request and a second approver (G-44). Audit and the security event commit with the change.
/// </summary>
public sealed record RevokeKeyCommand(string Kid, string? Reason, bool SignOutEveryone = false) : ICommand<KeyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<KeyVersionDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "key.revoke";

    string IAuditedCommand.AuditAction => "key.revoke";

    AuditDetails IAuditedCommand<KeyVersionDto>.Audit(KeyVersionDto response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RevokeKeyHandler(
    IPlatformCaller platform,
    IKeyStore store,
    KeyRevoker revoker,
    IOrganizationContextAccessor context,
    IPermissionAuthorizer authorizer) : ICommandHandler<RevokeKeyCommand, KeyVersionDto>
{
    public async Task<Result<KeyVersionDto>> HandleAsync(RevokeKeyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        if (await platform.IsPlatformCallerAsync(cancellationToken))
        {
            // G-44 (owner decision 2026-12-06): no single-person revocation of a platform key. The platform's own keys go through a request and a second approver.
            return Result.Failure<KeyVersionDto>(Error.Conflict("organization.platform_protected", "Keys of the Platform Organization are revoked by a request that a second platform owner approves."));
        }

        if (command.SignOutEveryone && !await authorizer.IsAllowedAsync("session.revoke_all", cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("authz.denied", "Signing everyone out needs the permission session.revoke_all."));
        }

        var reason = command.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > RotateKeysHandler.MaxReasonLength)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.reason_required", $"A reason of 1 to {RotateKeysHandler.MaxReasonLength} characters is required."));
        }

        var key = (await store.ListAllAsync(organization.Value, cancellationToken)).FirstOrDefault(k => k.Kid == command.Kid);
        return key is null
            ? Result.Failure<KeyVersionDto>(Error.NotFound("key.not_found", "No such key."))
            : await revoker.RevokeAsync(organization, key, reason, command.SignOutEveryone, cancellationToken);
    }
}

/// <summary>The revocation of one key of the current organization, shared by the ordinary route and by the approval of a platform key (FR-KEY-004). The caller has checked permission, reason and existence.</summary>
public sealed class KeyRevoker(
    KeyService keys,
    IKeyActivation activation,
    IKeyDirectory directory,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut sessions,
    Synvro.Modules.Protocol.Contracts.IOrganizationTokenRevoker tokens,
    ICorrelationContext correlation)
{
    public async Task<Result<KeyVersionDto>> RevokeAsync(OrganizationId organization, KeyVersionDto key, string reason, bool signOutEveryone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.State is not (KeyStates.Active or KeyStates.Retiring))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        var now = clock.UtcNow;
        StoredKey? replacement = null;
        if (key.State == KeyStates.Active)
        {
            try
            {
                replacement = await keys.PrepareNextAsync(organization.Value, now, cancellationToken, key.Purpose, key.Algorithm);
            }
            catch (KeysUnavailableException)
            {
                // Revoking the signing key without a successor would stop issuance: refuse and change nothing.
                return Result.Failure<KeyVersionDto>(Error.Unavailable("keys.unavailable", "The key store is not available. Try again shortly."));
            }
        }

        if (signOutEveryone)
        {
            // First, so a failure leaves the key as it was and the request can be repeated; signing out too much is the safe side of a race.
            await sessions.SignOutAllAsync(organization.Value, cancellationToken);
            await tokens.QueueSignOutAsync(organization.Value, cancellationToken);
        }

        if (!await activation.RevokeAsync(organization.Value, key.Kid, reason, replacement, now, cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        await outbox.EnqueueAsync(EventEnvelope.Create(KeyEventTypes.Revoked, organization, correlation.Id, actor.Actor, new KeyRevoked(key.Kid, reason, replacement?.Kid, signOutEveryone), clock), cancellationToken);
        directory.Invalidate(organization.Value);
        return Result.Success(key with { State = KeyStates.Revoked, RevokedAt = now, RevokedReason = reason });
    }
}

/// <summary>FR-KEY-002 metadata: key.read, the organization of the request, no private material.</summary>
public sealed class KeyQueries(IKeyStore store, IPermissionAuthorizer authorizer, IOrganizationContextAccessor context)
{
    public async Task<Result<IReadOnlyList<KeyVersionDto>>> ListAsync(CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("key.read", cancellationToken))
        {
            return Result.Failure<IReadOnlyList<KeyVersionDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        return Result.Success(await store.ListAllAsync(organization.Value, cancellationToken));
    }
}

/// <summary>Enters the audited platform scope (ADR-002) for a command that reads another organization's keys, so the pipeline's audit record for that organization's trail can be written (AS-KEY-21).</summary>
public interface IPlatformKeyAccess
{
    Task EnterAsync(string reason, CancellationToken cancellationToken);
}

/// <summary>The revocation of a key of another organization inside the current command's unit of work, with its security event (FR-KEY-004, AS-KEY-12). False when the key is not Active or Retiring.</summary>
public interface IPlatformKeyRevocation
{
    Task<bool> RevokeAsync(Guid organizationId, string kid, string reason, StoredKey? replacement, EventEnvelope securityEvent, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// FR-KEY-004, AS-KEY-12: a platform owner revokes a signing key of another organization, for an incident in a tenant whose own administrators cannot act. A platform command: the
/// target comes from the route. Same rules, reason and effect as <see cref="RevokeKeyCommand"/>; the record goes into the platform's trail and the tenant's. Keys of the Platform
/// Organization are refused: their second-approver rule is not built.
/// </summary>
public sealed record RevokeTenantKeyCommand(Guid TargetOrganizationId, string Kid, string? Reason, bool SignOutEveryone = false)
    : ICommand<KeyVersionDto>, IPermissionGuarded, IAuditedCommand<KeyVersionDto>, IRequiresStepUp, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "key.revoke_tenant";

    string IAuditedCommand.AuditAction => "key.revoke";

    AuditDetails IAuditedCommand<KeyVersionDto>.Audit(KeyVersionDto response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

/// <summary>The tenant's trail of it: only an administrator acting on the platform may write into it, and only for an organization that exists.</summary>
public sealed class RevokeTenantKeyTrail(ICurrentActor actor, Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence organizations) : ISecondAuditTrail<RevokeTenantKeyCommand>
{
    public async Task<OrganizationId?> FindAsync(RevokeTenantKeyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return actor.Actor.Type == "platform_admin" && await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken) ? new OrganizationId(command.TargetOrganizationId) : null;
    }
}

/// <summary>The permission alone is not enough: the caller must act on the platform and hold <c>platform-owner</c> now, read from the role itself and not from the token.</summary>
public sealed class RevokeTenantKeyHandler(
    IPlatformCaller platform,
    Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource platformRoles,
    Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence organizations,
    KeyService keys,
    IKeyStore store,
    IPlatformKeyRevocation revocation,
    IKeyDirectory directory,
    IOrganizationContextAccessor context,
    IClock clock,
    ICurrentActor actor,
    IPermissionAuthorizer authorizer,
    Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut sessions,
    Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut tokens,
    ICorrelationContext correlation) : ICommandHandler<RevokeTenantKeyCommand, KeyVersionDto>
{
    public async Task<Result<KeyVersionDto>> HandleAsync(RevokeTenantKeyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current
            || await platformRoles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) != "platform-owner")
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (command.SignOutEveryone && !await authorizer.IsAllowedAsync("session.revoke_tenant", cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("authz.denied", "Signing everyone out needs the permission session.revoke_tenant."));
        }

        var reason = command.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > RotateKeysHandler.MaxReasonLength)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.reason_required", $"A reason of 1 to {RotateKeysHandler.MaxReasonLength} characters is required."));
        }

        if (command.TargetOrganizationId == current.OrganizationId.Value)
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("organization.platform_protected", "Keys of the Platform Organization need a second approver, which is not built yet."));
        }

        if (!await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var key = (await store.ListAllAsync(command.TargetOrganizationId, cancellationToken)).FirstOrDefault(k => k.Kid == command.Kid);
        if (key is null)
        {
            return Result.Failure<KeyVersionDto>(Error.NotFound("key.not_found", "No such key."));
        }

        if (key.State is not (KeyStates.Active or KeyStates.Retiring))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        var now = clock.UtcNow;
        StoredKey? replacement = null;
        if (key.State == KeyStates.Active)
        {
            try
            {
                replacement = await keys.PrepareNextAsync(command.TargetOrganizationId, now, cancellationToken, key.Purpose, key.Algorithm);
            }
            catch (KeysUnavailableException)
            {
                return Result.Failure<KeyVersionDto>(Error.Unavailable("keys.unavailable", "The key store is not available. Try again shortly."));
            }
        }

        if (command.SignOutEveryone)
        {
            await sessions.SignOutAllAsync(command.TargetOrganizationId, cancellationToken);
            await tokens.QueueSignOutAsync(command.TargetOrganizationId, cancellationToken);
        }

        var securityEvent = EventEnvelope.Create(KeyEventTypes.Revoked, new OrganizationId(command.TargetOrganizationId), correlation.Id, actor.Actor, new KeyRevoked(command.Kid, reason, replacement?.Kid, command.SignOutEveryone), clock);
        if (!await revocation.RevokeAsync(command.TargetOrganizationId, command.Kid, reason, replacement, securityEvent, now, cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        directory.Invalidate(command.TargetOrganizationId);
        return Result.Success(key with { State = KeyStates.Revoked, RevokedAt = now, RevokedReason = reason });
    }
}

/// <summary>What a platform owner sees of another organization's key: no reason (free text of a tenant administrator), no vault reference, no key material (FR-KEY-004, AS-KEY-21).</summary>
public sealed record TenantKeyVersionDto(string Kid, string Purpose, string Algorithm, string State, DateTimeOffset? ActivateAt, DateTimeOffset? RetireAt, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

/// <summary>
/// FR-KEY-004, AS-KEY-21 (owner decision 2026-12-06): a platform owner lists the key versions of another organization. A command, though it only reads, so that every call, a refusal too, is audited by the pipeline
/// (platform trail and the target's). The permission <c>key.read_tenant</c> is its own: <c>key.revoke_tenant</c> and <c>key.read</c> do not imply it.
/// </summary>
public sealed record ListTenantKeysCommand(Guid TargetOrganizationId, string? Purpose, string? State)
    : ICommand<IReadOnlyList<TenantKeyVersionDto>>, IPermissionGuarded, IAuditedCommand<IReadOnlyList<TenantKeyVersionDto>>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "key.read_tenant";

    string IAuditedCommand.AuditAction => "key.tenant_list";

    AuditDetails IAuditedCommand<IReadOnlyList<TenantKeyVersionDto>>.Audit(IReadOnlyList<TenantKeyVersionDto> response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class ListTenantKeysTrail(ICurrentActor actor, Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence organizations) : ISecondAuditTrail<ListTenantKeysCommand>
{
    public async Task<OrganizationId?> FindAsync(ListTenantKeysCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return actor.Actor.Type == "platform_admin" && await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken) ? new OrganizationId(command.TargetOrganizationId) : null;
    }
}

public sealed class ListTenantKeysHandler(IPlatformCaller platform, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource platformRoles, Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence organizations, IKeyStore store,
    IPlatformKeyAccess access, IOrganizationContextAccessor context, ICurrentActor actor) : ICommandHandler<ListTenantKeysCommand, IReadOnlyList<TenantKeyVersionDto>>
{
    public async Task<Result<IReadOnlyList<TenantKeyVersionDto>>> HandleAsync(ListTenantKeysCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        // The permission alone is not enough: the caller must act on the platform and hold platform-owner now, read from the role and not from the token.
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current
            || await platformRoles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) != "platform-owner")
        {
            return Result.Failure<IReadOnlyList<TenantKeyVersionDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (command.Purpose is not (null or "signing" or "encryption"))
        {
            return Result.Failure<IReadOnlyList<TenantKeyVersionDto>>(Error.Validation("key.filter_invalid", "purpose must be signing or encryption."));
        }

        if (command.State is not (null or "Generated" or "Active" or "Retiring" or "Retired" or "Revoked" or "Destroyed"))
        {
            return Result.Failure<IReadOnlyList<TenantKeyVersionDto>>(Error.Validation("key.filter_invalid", "state is not a key state."));
        }

        if (!await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<TenantKeyVersionDto>>(Error.NotFound("organization.not_found", "No such organization."));
        }

        await access.EnterAsync("key list of another organization", cancellationToken);
        var all = await store.ListAllAsync(command.TargetOrganizationId, cancellationToken);
        return Result.Success<IReadOnlyList<TenantKeyVersionDto>>([.. all
            .Where(k => (command.Purpose is null || k.Purpose == command.Purpose) && (command.State is null || k.State == command.State))
            .Select(k => new TenantKeyVersionDto(k.Kid, k.Purpose, k.Algorithm, k.State, k.ActivateAt, k.RetireAt, k.CreatedAt, k.RevokedAt))]);
    }
}

/// <summary>An open or settled request to revoke a key of the Platform Organization (FR-KEY-004, AS-KEY-14..17).</summary>
public sealed record PlatformKeyApproval(Guid Id, Guid OrganizationId, string Kid, string Reason, bool SignOutEveryone, Guid RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, string Status, Guid? ApprovedBy);

/// <summary>What a request returns: the id the second platform owner repeats the call with, and when it lapses.</summary>
public sealed record PlatformKeyApprovalDto(Guid ApprovalId, string Kid, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt);

/// <summary>Storage of the requests, inside the running command's unit of work so a request, its approval, the revocation and the audit record commit or fail together.</summary>
public interface IPlatformKeyApprovals
{
    /// <summary>Opens a request; lapsed ones for the key are closed first. Null when one is still open for the key.</summary>
    Task<Guid?> RequestAsync(Guid organizationId, string kid, string reason, bool signOutEveryone, Guid requestedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task<PlatformKeyApproval?> FindAsync(Guid organizationId, Guid id, CancellationToken cancellationToken);

    /// <summary>Marks a Pending request Cancelled. False when it is not Pending any more.</summary>
    Task<bool> CancelAsync(Guid organizationId, Guid id, Guid by, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Marks a Pending, unexpired request Approved by someone other than the requester. False when it no longer is.</summary>
    Task<bool> ApproveAsync(Guid organizationId, Guid id, Guid approver, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The window in which the second platform owner must confirm (FR-KEY-004: 15 minutes).</summary>
public static class PlatformKeyApprovalPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
}

/// <summary>Who may ask for or approve a revocation of a platform key: a caller acting on the platform who holds <c>platform-owner</c> now, read from the role itself and not from the token.</summary>
public sealed class PlatformKeyOwnerCheck(IPlatformCaller platform, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource roles, IOrganizationContextAccessor context, ICurrentActor actor)
{
    /// <returns>The caller's user id when they are a platform owner acting on the platform; otherwise null.</returns>
    public async Task<Guid?> OwnerAsync(CancellationToken cancellationToken)
    {
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current)
        {
            return null;
        }

        return await roles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) == "platform-owner" ? caller : null;
    }
}

/// <summary>FR-KEY-004, AS-KEY-14: a platform owner asks to revoke a key of the Platform Organization. Nothing is revoked until a different platform owner approves.</summary>
public sealed record RequestPlatformKeyRevocationCommand(string Kid, string? Reason, bool SignOutEveryone = false)
    : ICommand<PlatformKeyApprovalDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<PlatformKeyApprovalDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "key.revoke";

    string IAuditedCommand.AuditAction => "key.revoke_request";

    AuditDetails IAuditedCommand<PlatformKeyApprovalDto>.Audit(PlatformKeyApprovalDto response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RequestPlatformKeyRevocationHandler(
    PlatformKeyOwnerCheck owners,
    IKeyStore store,
    IPlatformKeyApprovals approvals,
    Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory ownerDirectory,
    IEventOutbox outbox,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IOrganizationContextAccessor context,
    IPermissionAuthorizer authorizer,
    IClock clock) : ICommandHandler<RequestPlatformKeyRevocationCommand, PlatformKeyApprovalDto>
{
    public async Task<Result<PlatformKeyApprovalDto>> HandleAsync(RequestPlatformKeyRevocationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await owners.OwnerAsync(cancellationToken) is not { } caller)
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.Forbidden("authz.denied", "Only a platform owner may ask for this."));
        }

        if (command.SignOutEveryone && !await authorizer.IsAllowedAsync("session.revoke_all", cancellationToken))
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.Forbidden("authz.denied", "Signing everyone out needs the permission session.revoke_all."));
        }

        var reason = command.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > RotateKeysHandler.MaxReasonLength)
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.Validation("key.reason_required", $"A reason of 1 to {RotateKeysHandler.MaxReasonLength} characters is required."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var key = (await store.ListAllAsync(organization, cancellationToken)).FirstOrDefault(k => k.Kid == command.Kid);
        if (key is null)
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.NotFound("key.not_found", "No such key."));
        }

        if (key.State is not (KeyStates.Active or KeyStates.Retiring))
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        var now = clock.UtcNow;
        var expires = now + PlatformKeyApprovalPolicy.Window;
        if (await approvals.RequestAsync(organization, command.Kid, reason, command.SignOutEveryone, caller, now, expires, cancellationToken) is not { } id)
        {
            return Result.Failure<PlatformKeyApprovalDto>(Error.Conflict("approval.already_open", "A request for this key is already open."));
        }

        // The other owners are told in the same unit of work (AS-KEY-18); the requester is not.
        var others = (await ownerDirectory.OwnersAsync(organization, cancellationToken)).Where(o => o != caller).ToList();
        await outbox.EnqueueAsync(EventEnvelope.Create(KeyEventTypes.PlatformRevocationRequested, new OrganizationId(organization), correlation.Id, actor.Actor, new PlatformKeyRevocationRequested(id, command.Kid, expires, others), clock), cancellationToken);
        return Result.Success(new PlatformKeyApprovalDto(id, command.Kid, now, expires));
    }
}

/// <summary>FR-KEY-004, AS-KEY-15, AS-KEY-16: a different platform owner confirms with step-up; the key is revoked with the reason and the sign-out option of the request, in the same transaction.</summary>
public sealed record ApprovePlatformKeyRevocationCommand(string Kid, Guid ApprovalId)
    : ICommand<KeyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<KeyVersionDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "key.revoke";

    string IAuditedCommand.AuditAction => "key.revoke";

    AuditDetails IAuditedCommand<KeyVersionDto>.Audit(KeyVersionDto response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class ApprovePlatformKeyRevocationHandler(
    PlatformKeyOwnerCheck owners,
    IKeyStore store,
    IPlatformKeyApprovals approvals,
    KeyRevoker revoker,
    IOrganizationContextAccessor context,
    IPermissionAuthorizer authorizer,
    IClock clock) : ICommandHandler<ApprovePlatformKeyRevocationCommand, KeyVersionDto>
{
    public async Task<Result<KeyVersionDto>> HandleAsync(ApprovePlatformKeyRevocationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await owners.OwnerAsync(cancellationToken) is not { } caller)
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("authz.denied", "Only a platform owner may approve this."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        var request = await approvals.FindAsync(organization.Value, command.ApprovalId, cancellationToken);
        if (request is null || request.Kid != command.Kid)
        {
            return Result.Failure<KeyVersionDto>(Error.NotFound("approval.not_found", "No such request for this key."));
        }

        if (request.RequestedBy == caller)
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("approval.same_person", "A different platform owner must approve the request."));
        }

        var now = clock.UtcNow;
        if (request.Status != "Pending")
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("approval.not_pending", "The request was already used or closed."));
        }

        if (request.ExpiresAt <= now)
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("approval.expired", "The request has lapsed; ask again."));
        }

        if (request.SignOutEveryone && !await authorizer.IsAllowedAsync("session.revoke_all", cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Forbidden("authz.denied", "Signing everyone out needs the permission session.revoke_all."));
        }

        var key = (await store.ListAllAsync(organization.Value, cancellationToken)).FirstOrDefault(k => k.Kid == command.Kid);
        if (key is null)
        {
            return Result.Failure<KeyVersionDto>(Error.NotFound("key.not_found", "No such key."));
        }

        if (!await approvals.ApproveAsync(organization.Value, request.Id, caller, now, cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("approval.not_pending", "The request was already used or closed."));
        }

        // A failure here rolls the approval back with everything else.
        return await revoker.RevokeAsync(organization, key, request.Reason, request.SignOutEveryone, cancellationToken);
    }
}

/// <summary>What a cancellation returns to the audit and the route.</summary>
public sealed record CancelledPlatformKeyRequest(Guid ApprovalId, string Kid);

/// <summary>FR-KEY-004, AS-KEY-19: a platform owner, the requester or another, withdraws an open request to revoke a platform key.</summary>
public sealed record CancelPlatformKeyRevocationCommand(string Kid, Guid ApprovalId)
    : ICommand<CancelledPlatformKeyRequest>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<CancelledPlatformKeyRequest>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "key.revoke";

    string IAuditedCommand.AuditAction => "key.revoke_cancel";

    AuditDetails IAuditedCommand<CancelledPlatformKeyRequest>.Audit(CancelledPlatformKeyRequest response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CancelPlatformKeyRevocationHandler(
    PlatformKeyOwnerCheck owners,
    IPlatformKeyApprovals approvals,
    IOrganizationContextAccessor context,
    IClock clock) : ICommandHandler<CancelPlatformKeyRevocationCommand, CancelledPlatformKeyRequest>
{
    public async Task<Result<CancelledPlatformKeyRequest>> HandleAsync(CancelPlatformKeyRevocationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await owners.OwnerAsync(cancellationToken) is not { } caller)
        {
            return Result.Failure<CancelledPlatformKeyRequest>(Error.Forbidden("authz.denied", "Only a platform owner may cancel this."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var request = await approvals.FindAsync(organization, command.ApprovalId, cancellationToken);
        if (request is null || request.Kid != command.Kid)
        {
            return Result.Failure<CancelledPlatformKeyRequest>(Error.NotFound("approval.not_found", "No such request for this key."));
        }

        return await approvals.CancelAsync(organization, request.Id, caller, clock.UtcNow, cancellationToken)
            ? Result.Success(new CancelledPlatformKeyRequest(request.Id, request.Kid))
            : Result.Failure<CancelledPlatformKeyRequest>(Error.Conflict("approval.not_pending", "The request was already used or closed."));
    }
}

/// <summary>An open request as the list shows it: ids and times only.</summary>
public sealed record OpenPlatformKeyRequest(Guid ApprovalId, string Kid, Guid RequestedBy, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, bool SignOutEveryone);

/// <summary>FR-KEY-004, AS-KEY-20: the open requests to revoke a platform key, for a platform owner.</summary>
public sealed class PlatformKeyRequestQueries(PlatformKeyOwnerCheck owners, IKeyStore store, IOrganizationContextAccessor context, IPermissionAuthorizer authorizer, IClock clock)
{
    public async Task<Result<IReadOnlyList<OpenPlatformKeyRequest>>> ListOpenAsync(CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("key.revoke", cancellationToken) || await owners.OwnerAsync(cancellationToken) is not { } caller)
        {
            return Result.Failure<IReadOnlyList<OpenPlatformKeyRequest>>(Error.Forbidden("authz.denied", "Only a platform owner may see this."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var open = await store.ListOpenRequestsAsync(organization, clock.UtcNow, cancellationToken);
        // Only what this owner can approve: their own requests are left out (the requester cannot approve; owner decision 2026-12-06).
        return Result.Success<IReadOnlyList<OpenPlatformKeyRequest>>([.. open.Where(r => r.RequestedBy != caller).Select(r => new OpenPlatformKeyRequest(r.Id, r.Kid, r.RequestedBy, r.RequestedAt, r.ExpiresAt, r.SignOutEveryone))]);
    }
}
