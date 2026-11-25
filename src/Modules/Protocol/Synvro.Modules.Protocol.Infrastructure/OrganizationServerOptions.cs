using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Built options per (organization, issuer). Invalidate when an organization's keys, issuer or token settings change; the next request rebuilds (spike S1, E1 and E4).</summary>
public sealed class OrganizationOptionsCache
{
    /// <summary>Built options are rebuilt after this long, so a key rotation by the worker (another process) is seen without a restart (keys are cached 60 s on top, JWKS max-age is at most 5 minutes).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private sealed record Entry(DateTimeOffset BuiltAt, Lazy<OpenIddictServerOptions> Options);

    private readonly ConcurrentDictionary<(Guid Organization, string Issuer), Entry> _cache = new();

    public OpenIddictServerOptions GetOrBuild(Guid organization, Uri issuer, Func<OpenIddictServerOptions> build)
    {
        var key = (organization, issuer.AbsoluteUri);
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var entry) && now - entry.BuiltAt < Lifetime)
        {
            return entry.Options.Value;
        }

        var fresh = new Entry(now, new Lazy<OpenIddictServerOptions>(build, LazyThreadSafetyMode.ExecutionAndPublication));
        _cache[key] = fresh;
        var built = fresh.Options.Value;
        if (built.EncryptionCredentials.Any(c => c.Key is UnavailableEncryptionKey))
        {
            // Built while OpenBao was unreachable: serve it, but rebuild on the next request so recovery is immediate.
            _cache.TryRemove(key, out _);
        }

        return built;
    }

    public void Invalidate(Guid organization)
    {
        foreach (var key in _cache.Keys.Where(k => k.Organization == organization))
        {
            _cache.TryRemove(key, out _);
        }
    }
}

/// <summary>
/// ADR-003 option (a): OpenIddict reads its server options from this monitor, which returns a fully configured instance per organization: the normal options (so every OpenIddict
/// handler is registered), plus the issuer taken from the organization (never from the Host header) and the organization's own keys. No organization context throws: it never
/// falls back to another organization's options (Constitution I).
/// </summary>
public sealed class OrganizationServerOptionsMonitor(
    IOptionsFactory<OpenIddictServerOptions> factory,
    IOrganizationContextAccessor context,
    IOrganizationKeyProvider keys,
    OrganizationOptionsCache cache) : IOptionsMonitor<OpenIddictServerOptions>
{
    public OpenIddictServerOptions CurrentValue => Get(Options.DefaultName);

    public OpenIddictServerOptions Get(string? name)
    {
        var current = context.Current ?? throw new OrganizationContextMissingException();
        var organization = current.OrganizationId.Value;
        return cache.GetOrBuild(organization, current.Issuer, () =>
        {
            var options = factory.Create(Options.DefaultName);
            options.Issuer = current.Issuer;
            options.SigningCredentials.Clear();
            options.EncryptionCredentials.Clear();
            foreach (var credential in keys.SigningCredentials(organization))
            {
                options.SigningCredentials.Add(credential);
            }

            foreach (var credential in keys.EncryptionCredentials(organization))
            {
                options.EncryptionCredentials.Add(credential);
            }

            return options;
        });
    }

    public IDisposable? OnChange(Action<OpenIddictServerOptions, string?> listener) => null;
}
