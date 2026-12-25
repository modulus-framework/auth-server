using System.Collections.Concurrent;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// The synchronous view module 007 uses. The published key list is cached per organization for a short time; <see cref="RefreshAsync"/> drops it as soon as PostgreSQL says the keys changed.
/// A missing first key is created once, under the database lock. Public data only: validation and JWKS never call OpenBao.
/// </summary>
public sealed class KeyDirectory(IKeyStore store, KeyService service, IKeyBackend backend, TimeProvider time) : IKeyDirectory
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private sealed record Entry(DateTimeOffset LoadedAt, IReadOnlyList<StoredKey> Keys);

    private readonly ConcurrentDictionary<Guid, Entry> _cache = new();

    // What PostgreSQL last said, and every kid it ever called revoked. The second only grows: a list cached around a revocation cannot bring a revoked key back.
    private readonly ConcurrentDictionary<Guid, string> _states = new();
    private readonly ConcurrentDictionary<(Guid Organization, string Kid), byte> _revoked = new();

    public event Action<Guid>? KeysChanged;

    public async Task RefreshAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var rows = await store.ListStatesAsync(organizationId, cancellationToken);
        foreach (var row in rows.Where(r => r.Revoked))
        {
            _revoked.TryAdd((organizationId, row.Kid), 0);
        }

        var states = string.Join(';', rows.Select(r => $"{r.Kid}:{r.State}"));
        if (_states.TryGetValue(organizationId, out var known) && string.Equals(known, states, StringComparison.Ordinal))
        {
            return;
        }

        Invalidate(organizationId);
        _states[organizationId] = states;
    }

    public void Invalidate(Guid organizationId)
    {
        _cache.TryRemove(organizationId, out _);
        _encryption.TryRemove(organizationId, out _);
        KeysChanged?.Invoke(organizationId);
    }

    public IReadOnlyList<PublishedKey> GetPublishedKeys(Guid organizationId) =>
        [.. Load(organizationId).Select(k => new PublishedKey(k.Kid, k.Algorithm, k.State, k.PublicJwk))];

    private sealed record EncryptionEntry(DateTimeOffset LoadedAt, IReadOnlyList<EncryptionKeyMaterial> Keys);

    private readonly ConcurrentDictionary<Guid, EncryptionEntry> _encryption = new();

    /// <summary>Unwrapped data keys live in this process's memory (envelope encryption) for the cache lifetime; each is unwrapped by OpenBao once per load.</summary>
    public IReadOnlyList<EncryptionKeyMaterial> GetEncryptionKeys(Guid organizationId)
    {
        var now = time.GetUtcNow();
        if (_encryption.TryGetValue(organizationId, out var entry) && now - entry.LoadedAt < CacheLifetime)
        {
            return entry.Keys;
        }

        var stored = store.ListPublished(organizationId, KeyPurposes.Encryption);
        if (!stored.Any(k => k.State == KeyStates.Active))
        {
            try
            {
                service.EnsureAsync(organizationId, CancellationToken.None, KeyPurposes.Encryption).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not KeysUnavailableException)
            {
                throw new KeysUnavailableException("The organization has no encryption key yet.", ex);
            }

            stored = store.ListPublished(organizationId, KeyPurposes.Encryption);
        }

        if (!stored.Any(k => k.State == KeyStates.Active))
        {
            throw new KeysUnavailableException("The organization has no encryption key.");
        }

        var keys = stored.Select(k => new EncryptionKeyMaterial(k.Kid, k.State, backend.Unwrap(k.VaultRef, k.WrappedKey ?? throw new KeysUnavailableException("The data key is missing.")))).ToList();
        _encryption[organizationId] = new EncryptionEntry(now, keys);
        return keys;
    }

    public byte[] Sign(Guid organizationId, string kid, ReadOnlySpan<byte> input)
    {
        // Only the Active key signs; a Retiring key exists for validation only.
        var key = Load(organizationId).FirstOrDefault(k => k.Kid == kid && k.State == KeyStates.Active)
            ?? throw new KeysUnavailableException("The key cannot sign.");
        return backend.Sign(key.VaultRef, key.Algorithm, input);
    }

    private IReadOnlyList<StoredKey> Load(Guid organizationId)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(organizationId, out var entry) && now - entry.LoadedAt < CacheLifetime)
        {
            return NotRevoked(organizationId, entry.Keys);
        }

        var keys = store.ListPublished(organizationId);
        if (!HasActive(keys, SigningAlgorithms.Es256))
        {
            // Sync over async only on this rare path: the organization's first key. A failure is a 503, never a fallback key.
            try
            {
                service.EnsureAsync(organizationId, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not KeysUnavailableException)
            {
                throw new KeysUnavailableException("The organization has no signing key yet.", ex);
            }

            keys = store.ListPublished(organizationId);
        }

        if (!HasActive(keys, SigningAlgorithms.Es256))
        {
            throw new KeysUnavailableException("The organization has no signing key.");
        }

        if (!HasActive(keys, SigningAlgorithms.Rs256))
        {
            // Without it only the applications that chose RS256 cannot be served; validation, the JWKS and everyone else go on (AS-KEY-10).
            try
            {
                service.EnsureAsync(organizationId, CancellationToken.None, algorithm: SigningAlgorithms.Rs256).GetAwaiter().GetResult();
                keys = store.ListPublished(organizationId);
            }
            catch (Exception ex) when (ex is KeysUnavailableException or Npgsql.NpgsqlException)
            {
            }
        }

        _cache[organizationId] = new Entry(now, keys);
        return NotRevoked(organizationId, keys);
    }

    private static bool HasActive(IReadOnlyList<StoredKey> keys, string algorithm) => keys.Any(k => k.State == KeyStates.Active && k.Algorithm == algorithm);

    private IReadOnlyList<StoredKey> NotRevoked(Guid organizationId, IReadOnlyList<StoredKey> keys) =>
        _revoked.IsEmpty ? keys : [.. keys.Where(k => !_revoked.ContainsKey((organizationId, k.Kid)))];
}
