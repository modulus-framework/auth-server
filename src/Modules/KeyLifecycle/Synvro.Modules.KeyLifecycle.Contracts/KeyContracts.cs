namespace Synvro.Modules.KeyLifecycle.Contracts;

/// <summary>States of a key (state-machines.md, verbatim). Only <c>Active</c> signs; <c>Active</c> and <c>Retiring</c> are published for validation.</summary>
public static class KeyStates
{
    public const string Active = "Active";
    public const string Retiring = "Retiring";
    public const string Retired = "Retired";
    public const string Revoked = "Revoked";
}

/// <summary>A signing key as the protocol layer needs it: public parameters only. The private key exists only inside OpenBao (ADR-006).</summary>
/// <summary>A data-encryption key for codes and refresh tokens, unwrapped in memory (envelope encryption, ADR-006). <c>Key</c> is 256 bits and never logged or returned by an API.</summary>
public sealed record EncryptionKeyMaterial(string Kid, string State, byte[] Key);

public sealed record PublishedKey(string Kid, string Algorithm, string State, string PublicJwk);

/// <summary>Issuance cannot proceed because the organization has no usable key or OpenBao cannot sign (outage, sealed, timeout). Callers answer 503 at once; there is no fallback to weaker crypto (AS-KEY-10).</summary>
public sealed class KeysUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// What module 007 needs from module 006. Synchronous because the JWT stack signs synchronously; implementations cache the public key list for a short time and sign with one remote call.
/// <see cref="GetPublishedKeys"/> lists the <c>Active</c> key first, then <c>Retiring</c> ones; it creates the first key of an organization that has none (fails closed with <see cref="KeysUnavailableException"/>).
/// </summary>
public interface IKeyDirectory
{
    IReadOnlyList<PublishedKey> GetPublishedKeys(Guid organizationId);

    /// <summary>The raw signature (ES256: 64 bytes R||S) of <paramref name="input"/> by the key. Throws <see cref="KeysUnavailableException"/> when the key cannot sign.</summary>
    byte[] Sign(Guid organizationId, string kid, ReadOnlySpan<byte> input);

    /// <summary>Raised on this instance when the key set of an organization changed (rotation, revocation) so caches built from it can be dropped.</summary>
    event Action<Guid>? KeysChanged;

    /// <summary>The organization's data-encryption keys, Active first (it encrypts) then Retiring (decrypt only). Creates the first one when missing; fails closed with <see cref="KeysUnavailableException"/>.</summary>
    IReadOnlyList<EncryptionKeyMaterial> GetEncryptionKeys(Guid organizationId);

    /// <summary>Drops the cached key list of the organization and raises <see cref="KeysChanged"/>.</summary>
    void Invalidate(Guid organizationId);

    /// <summary>
    /// Asks PostgreSQL, which decides <c>kid</c> state (ADR-005), what the organization's keys are now, so that a change made by another instance or the worker counts here at once
    /// (FR-OPS-005). Call it before an organization's request uses keys. A key seen revoked is never published or used by this instance again.
    /// </summary>
    Task RefreshAsync(Guid organizationId, CancellationToken cancellationToken);
}

public static class KeyEventTypes
{
    public const string Rotated = "key.rotated";
    public const string Revoked = "key.revoked";

    /// <summary>A request to revoke a key of the Platform Organization was opened (FR-KEY-004, AS-KEY-18).</summary>
    public const string PlatformRevocationRequested = "key.platform_revocation_requested";
}

/// <summary>Event data: ids only (Constitution IV).</summary>
public sealed record KeyRotated(string Kid, string? PreviousKid);

/// <summary>Security event of an emergency revocation (FR-KEY-004): ids and the administrator's reason; the notification of module 003 is built from it.</summary>
public sealed record KeyRevoked(string Kid, string Reason, string? ReplacementKid, bool SignedOutEveryone = false);

/// <summary>Event data of a request to revoke a platform key: ids and the expiry; the reason stays out. <c>OwnerUserIds</c> are the other active platform owners, who are to be told.</summary>
public sealed record PlatformKeyRevocationRequested(Guid ApprovalId, string Kid, DateTimeOffset ExpiresAt, IReadOnlyList<Guid> OwnerUserIds);

/// <summary>A key as the admin API shows it: metadata only, never private material and no vault reference.</summary>
public sealed record KeyVersionDto(string Kid, string Purpose, string Algorithm, string State, DateTimeOffset? ActivateAt, DateTimeOffset? RetireAt, DateTimeOffset? RetiredAt, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt = null, string? RevokedReason = null);
