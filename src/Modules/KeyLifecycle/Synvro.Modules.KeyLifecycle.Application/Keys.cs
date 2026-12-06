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

public sealed class KeyService(IKeyStore store, IKeyBackend backend, KeyPolicy policy, TimeProvider time)
{
    public const string Algorithm = "ES256";

    public const string EncryptionAlgorithm = "A256KW";

    public async Task<bool> EnsureAsync(Guid organizationId, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing)
    {
        if (store.ListPublished(organizationId, purpose).Any(k => k.State == KeyStates.Active))
        {
            return false;
        }

        return await CreateAndActivateAsync(organizationId, purpose, onlyIfAgeExceeds: null, "provisioned", cancellationToken);
    }

    /// <summary>Manual or scheduled rotation: the new key signs from now on and the old one stays published for the overlap.</summary>
    public Task<bool> RotateAsync(Guid organizationId, string reason, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing) =>
        CreateAndActivateAsync(organizationId, purpose, onlyIfAgeExceeds: TimeSpan.Zero, reason, cancellationToken);

    /// <summary>The periodic job for one organization: first key, rotation by age, retirement after the overlap.</summary>
    public async Task MaintainAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var purpose in new[] { KeyPurposes.Signing, KeyPurposes.Encryption })
        {
            var keys = store.ListPublished(organizationId, purpose);
            if (keys.FirstOrDefault(k => k.State == KeyStates.Active) is not { } active)
            {
                await CreateAndActivateAsync(organizationId, purpose, null, "provisioned", cancellationToken);
            }
            else if (now - active.CreatedAt >= policy.RotationAge)
            {
                await CreateAndActivateAsync(organizationId, purpose, policy.RotationAge, "scheduled", cancellationToken);
            }
        }

        await store.RetireExpiredAsync(organizationId, now, cancellationToken);
    }

    public TimeSpan Overlap => policy.Overlap;

    private async Task<bool> CreateAndActivateAsync(Guid organizationId, string purpose, TimeSpan? onlyIfAgeExceeds, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var next = await PrepareNextAsync(organizationId, now, cancellationToken, purpose);
        return await store.ActivateAsync(organizationId, next, now + policy.Overlap, onlyIfAgeExceeds, reason, now, cancellationToken);
    }

    /// <summary>Creates the next key in OpenBao (idempotent by its random <c>kid</c>) without making it Active. An unused key left behind by a failed activation is harmless: it is never published.</summary>
    public async Task<StoredKey> PrepareNextAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken, string purpose = KeyPurposes.Signing)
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
        var jwk = await backend.CreateSigningKeyAsync(vaultRef, kid, Algorithm, cancellationToken);
        return new StoredKey(Guid.CreateVersion7(), organizationId, kid, Algorithm, KeyStates.Active, jwk, vaultRef, now, null);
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
        var expectedAlgorithm = purpose == KeyPurposes.Encryption ? KeyService.EncryptionAlgorithm : KeyService.Algorithm;
        if (purpose is not (KeyPurposes.Signing or KeyPurposes.Encryption) || command.Algorithm is not (null or null) && command.Algorithm != expectedAlgorithm)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.purpose_unsupported", "Only ES256 signing keys and A256KW encryption keys can be rotated; RS256 is not built."));
        }

        var now = clock.UtcNow;
        var previous = store.ListPublished(organization.Value, purpose).FirstOrDefault(k => k.State == KeyStates.Active)?.Kid;
        StoredKey next;
        try
        {
            next = await keys.PrepareNextAsync(organization.Value, now, cancellationToken, purpose);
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
/// Platform-level keys (second approver) do not exist yet. Audit and the security event commit with the change.
/// </summary>
public sealed record RevokeKeyCommand(string Kid, string? Reason, bool SignOutEveryone = false) : ICommand<KeyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<KeyVersionDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "key.revoke";

    string IAuditedCommand.AuditAction => "key.revoke";

    AuditDetails IAuditedCommand<KeyVersionDto>.Audit(KeyVersionDto response, OrganizationId? organization) => AuditDetails.On("key", Kid);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RevokeKeyHandler(
    KeyService keys,
    IKeyStore store,
    IKeyActivation activation,
    IKeyDirectory directory,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    IPermissionAuthorizer authorizer,
    Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut sessions,
    Synvro.Modules.Protocol.Contracts.IOrganizationTokenRevoker tokens,
    ICorrelationContext correlation) : ICommandHandler<RevokeKeyCommand, KeyVersionDto>
{
    public async Task<Result<KeyVersionDto>> HandleAsync(RevokeKeyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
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
        if (key is null)
        {
            return Result.Failure<KeyVersionDto>(Error.NotFound("key.not_found", "No such key."));
        }

        if (key.State is not (KeyStates.Active or KeyStates.Retiring))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        if (key.Purpose != KeyPurposes.Signing)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.purpose_unsupported", "Only signing keys can be revoked yet."));
        }

        var now = clock.UtcNow;
        StoredKey? replacement = null;
        if (key.State == KeyStates.Active)
        {
            try
            {
                replacement = await keys.PrepareNextAsync(organization.Value, now, cancellationToken);
            }
            catch (KeysUnavailableException)
            {
                // Revoking the signing key without a successor would stop issuance: refuse and change nothing.
                return Result.Failure<KeyVersionDto>(Error.Unavailable("keys.unavailable", "The key store is not available. Try again shortly."));
            }
        }

        if (command.SignOutEveryone)
        {
            // First, so a failure leaves the key as it was and the request can be repeated; signing out too much is the safe side of a race.
            await sessions.SignOutAllAsync(organization.Value, cancellationToken);
            await tokens.RevokeForPersonsAsync(organization.Value, cancellationToken);
        }

        if (!await activation.RevokeAsync(organization.Value, command.Kid, reason, replacement, now, cancellationToken))
        {
            return Result.Failure<KeyVersionDto>(Error.Conflict("key.state_invalid", "Only an Active or Retiring key can be revoked."));
        }

        await outbox.EnqueueAsync(EventEnvelope.Create(KeyEventTypes.Revoked, organization, correlation.Id, actor.Actor, new KeyRevoked(command.Kid, reason, replacement?.Kid, command.SignOutEveryone), clock), cancellationToken);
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
    Synvro.Modules.Protocol.Contracts.IOrganizationTokenRevoker tokens,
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

        if (key.Purpose != KeyPurposes.Signing)
        {
            return Result.Failure<KeyVersionDto>(Error.Validation("key.purpose_unsupported", "Only signing keys can be revoked yet."));
        }

        var now = clock.UtcNow;
        StoredKey? replacement = null;
        if (key.State == KeyStates.Active)
        {
            try
            {
                replacement = await keys.PrepareNextAsync(command.TargetOrganizationId, now, cancellationToken);
            }
            catch (KeysUnavailableException)
            {
                return Result.Failure<KeyVersionDto>(Error.Unavailable("keys.unavailable", "The key store is not available. Try again shortly."));
            }
        }

        if (command.SignOutEveryone)
        {
            await sessions.SignOutAllAsync(command.TargetOrganizationId, cancellationToken);
            await tokens.RevokeForPersonsAsync(command.TargetOrganizationId, cancellationToken);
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
