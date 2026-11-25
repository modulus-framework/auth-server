using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Spikes.S1;

/// <summary>Stub for IOrganizationContext (module 001): resolved from the request host only; an unknown host has no context.</summary>
public sealed class OrgDirectory(IEnumerable<string> hosts)
{
    private readonly HashSet<string> _hosts = new(hosts, StringComparer.OrdinalIgnoreCase);

    public bool Knows(string host) => _hosts.Contains(host);
}

public sealed class OrgContext(IHttpContextAccessor accessor, OrgDirectory directory)
{
    public string? OrganizationId => accessor.HttpContext is { } c && directory.Knows(c.Request.Host.Host)
        ? c.Request.Host.Host.Split('.')[0]
        : null;
}

/// <summary>Option (a), hypothesis 2(ii): an options monitor that returns a fully configured OpenIddictServerOptions per organization.
/// Each instance comes from the normal options factory (so all OpenIddict handlers are registered), then gets the organization's own keys.
/// Fails closed: no organization context means an exception, never another organization's options.</summary>
public sealed class OrgOptionsCache
{
    private readonly ConcurrentDictionary<string, Lazy<OpenIddictServerOptions>> _cache = new();

    private int _builds;

    public int Builds => _builds;

    public void CountBuild() => Interlocked.Increment(ref _builds);

    public OpenIddictServerOptions GetOrBuild(string organization, Func<string, OpenIddictServerOptions> build) =>
        _cache.GetOrAdd(organization, o => new Lazy<OpenIddictServerOptions>(() => build(o), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    /// <summary>Called when an organization's keys or settings change (rotation, suspension); the next request rebuilds.</summary>
    public void Invalidate(string organization) => _cache.TryRemove(organization, out _);
}

public sealed class OrgServerOptionsMonitor(IOptionsFactory<OpenIddictServerOptions> factory, OrgContext org, OrgKeyStore keys, OrgOptionsCache cache) : IOptionsMonitor<OpenIddictServerOptions>
{

    public OpenIddictServerOptions CurrentValue => Get(org.OrganizationId);

    public OpenIddictServerOptions Get(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new InvalidOperationException("No organization context: refusing to build OpenIddict options.");
        }

        return cache.GetOrBuild(name, n =>
        {
            cache.CountBuild();
            var options = factory.Create(Options.DefaultName);
            options.Issuer = new Uri($"https://{n}.auth.localhost/"); // from the organization, not from the Host header
            options.SigningCredentials.Clear();
            options.EncryptionCredentials.Clear();
            foreach (var c in keys.SigningCredentialsFor(n))
            {
                options.SigningCredentials.Add(c);
            }

            foreach (var c in keys.EncryptionCredentialsFor(n))
            {
                options.EncryptionCredentials.Add(c);
            }

            return options;
        });
    }

    public IDisposable? OnChange(Action<OpenIddictServerOptions, string?> listener) => null;
}

/// <summary>In-memory per-organization keys with the rotation states of docs/architecture/state-machines.md: published (in JWKS, not signing),
/// active (signs, first in the list), retired (removed). S2 replaces this with OpenBao-backed credentials; S1 tests the resolution mechanism.</summary>
public sealed class OrgKeyStore
{
    private sealed class OrgKeys
    {
        public List<SigningCredentials> Signing { get; } = [];

        public SecurityKey Enc { get; } = new RsaSecurityKey(RSA.Create(2048));
    }

    private readonly ConcurrentDictionary<string, OrgKeys> _keys = new();
    private readonly object _gate = new();

    public string? SameKidForAllOrganizations { get; set; }

    private OrgKeys For(string org)
    {
        lock (_gate)
        {
            return _keys.GetOrAdd(org, o =>
            {
                var k = new OrgKeys();
                k.Signing.Add(NewCredential(o));
                return k;
            });
        }
    }

    private SigningCredentials NewCredential(string org)
    {
        var key = new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = SameKidForAllOrganizations ?? $"{org}-{Guid.NewGuid():N}"[..24] };
        return new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256);
    }

    public IReadOnlyList<SigningCredentials> SigningCredentialsFor(string org)
    {
        var k = For(org);
        lock (_gate)
        {
            return [.. k.Signing];
        }
    }

    public IEnumerable<EncryptingCredentials> EncryptionCredentialsFor(string org) =>
        [new EncryptingCredentials(For(org).Enc, SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512)];

    public string KeyId(string org) => SigningCredentialsFor(org)[0].Kid;

    /// <summary>Adds a new key to the end of the list: published in JWKS, not yet used for signing.</summary>
    public string Publish(string org)
    {
        var k = For(org);
        lock (_gate)
        {
            var c = NewCredential(org);
            k.Signing.Add(c);
            return c.Kid;
        }
    }

    /// <summary>Moves the key to the front: new tokens are signed with it. The previous key stays published.</summary>
    public void Activate(string org, string kid)
    {
        var k = For(org);
        lock (_gate)
        {
            var c = k.Signing.Single(x => x.Kid == kid);
            k.Signing.Remove(c);
            k.Signing.Insert(0, c);
        }
    }

    public void Retire(string org, string kid)
    {
        var k = For(org);
        lock (_gate)
        {
            k.Signing.RemoveAll(x => x.Kid == kid);
        }
    }
}

public static class OrgHostFactory
{
    public static async Task<IHost> StartAsync(Action<OpenIddictServerBuilder>? extra = null, Action<OrgKeyStore>? keyConfig = null, string[]? hosts = null)
    {
        var directory = new OrgDirectory(hosts is null ? ["a.auth.localhost", "b.auth.localhost"] : hosts.Select(h => h + ".auth.localhost"));
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddHttpContextAccessor();
                    var keys = new OrgKeyStore();
                    keyConfig?.Invoke(keys);
                    s.AddSingleton(keys);
                    s.AddSingleton(directory);
                    s.AddSingleton<OrgClients>();
                    s.AddSingleton<OrgOptionsCache>();
                    s.AddScoped<OrgContext>();
                    s.AddOpenIddict().AddServer(o =>
                    {
                        o.SetConfigurationEndpointUris("/.well-known/openid-configuration")
                         .SetJsonWebKeySetEndpointUris("/connect/jwks")
                         .SetTokenEndpointUris("/connect/token");
                        o.AllowClientCredentialsFlow();
                        o.AddEphemeralSigningKey().AddEphemeralEncryptionKey(); // placeholders so OpenIddict's own validation passes; replaced per organization
                        o.DisableAccessTokenEncryption();
                        o.UseAspNetCore().DisableTransportSecurityRequirement();
                        o.EnableDegradedMode();
                        o.AddEventHandler<ValidateTokenRequestContext>(b => b.UseScopedHandler<ValidateTokenRequest>());
                        o.AddEventHandler<HandleTokenRequestContext>(b => b.UseScopedHandler<HandleTokenRequest>());
                        extra?.Invoke(o);
                    });
                    // Replace the monitor OpenIddict resolves options from.
                    s.AddScoped<OrgServerOptionsMonitor>();
                    s.AddScoped<IOptionsMonitor<OpenIddictServerOptions>>(sp => sp.GetRequiredService<OrgServerOptionsMonitor>());
                })
                .Configure(app =>
                {
                    app.Use(async (ctx, next) =>
                    {
                        if (!directory.Knows(ctx.Request.Host.Host))
                        {
                            ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                            return;
                        }

                        await next();
                    });
                    app.UseRouting();
                    app.UseEndpoints(_ => { });
                    app.UseAuthentication();
                }))
            .StartAsync();
    }

    public static HttpClient ClientFor(IHost host, string organization)
    {
        var c = host.GetTestClient();
        c.BaseAddress = new Uri($"https://{organization}.auth.localhost");
        return c;
    }
}
