using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Synvro.Spikes.S4;

public sealed record Session(string Id, string Host, string Subject, string Csrf, string AccessToken, string RefreshToken, DateTimeOffset AccessExpires, long Version);

/// <summary>Shared session store (PostgreSQL or Valkey in production): compare-and-swap on a version, and a short refresh lease so only one instance refreshes.</summary>
public sealed class SharedSessionStore
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _leases = new();

    public void Put(Session s) => _sessions[s.Id] = s;

    public Session? Get(string id) => _sessions.TryGetValue(id, out var s) ? s : null;

    public void Delete(string id) => _sessions.TryRemove(id, out _);

    public bool TryUpdate(Session expected, Session next) => _sessions.TryUpdate(next.Id, next, expected);

    public bool TryAcquireRefreshLease(string id) => _leases.TryAdd(id, DateTimeOffset.UtcNow);

    public void ReleaseRefreshLease(string id) => _leases.TryRemove(id, out _);
}

/// <summary>Stub authorization server token endpoint: rotates the refresh token and flags reuse of an old one (security.refresh_reuse_detected).</summary>
public sealed class StubIdp
{
    private readonly object _gate = new();
    private string _currentRefresh = "refresh-0";
    private int _counter;

    public int Refreshes { get; private set; }

    public bool ReuseDetected { get; private set; }

    public (string Access, string Refresh, DateTimeOffset Expires) Issue()
    {
        lock (_gate)
        {
            _currentRefresh = "refresh-" + ++_counter;
            return ("access-" + _counter, _currentRefresh, DateTimeOffset.UtcNow.AddSeconds(2));
        }
    }

    public (string Access, string Refresh, DateTimeOffset Expires) Refresh(string refreshToken)
    {
        lock (_gate)
        {
            if (refreshToken != _currentRefresh)
            {
                ReuseDetected = true;
                throw new InvalidOperationException("refresh token reuse");
            }

            Refreshes++;
            _currentRefresh = "refresh-" + ++_counter;
            return ("access-" + _counter, _currentRefresh, DateTimeOffset.UtcNow.AddSeconds(2));
        }
    }

    public static bool AccessValid(string access) => access.StartsWith("access-", StringComparison.Ordinal);
}

public static class BffHost
{
    public const string Cookie = "__Host-sid";

    public static async Task<IHost> StartAsync(SharedSessionStore store, StubIdp idp, string allowedHost = "console.auth.localhost")
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s => s.AddRouting())
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        // Test hook standing in for the OIDC callback (code flow + PKCE as a confidential client): creates the server-side session.
                        e.MapPost("/bff/test-login", (HttpContext c) =>
                        {
                            var t = idp.Issue();
                            var s = new Session(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)), c.Request.Host.Host, "u1", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), t.Access, t.Refresh, t.Expires, 0);
                            store.Put(s);
                            c.Response.Headers.Append("Set-Cookie", $"{Cookie}={s.Id}; Path=/; Secure; HttpOnly; SameSite=Lax");
                            return Results.NoContent();
                        });
                        e.MapGet("/bff/user", (HttpContext c) => Authenticate(c, store) is { } s ? Results.Json(new { sub = s.Subject, csrfToken = s.Csrf }) : Results.Unauthorized());
                        e.MapMethods("/bff/api/{**path}", ["GET", "POST", "DELETE"], async (HttpContext c) =>
                        {
                            var s = Authenticate(c, store);
                            if (s is null)
                            {
                                return Results.Unauthorized();
                            }

                            if (!HttpMethods.IsGet(c.Request.Method) && !CsrfOk(c, s))
                            {
                                return Results.StatusCode(403);
                            }

                            s = await EnsureFreshAsync(store, idp, s);
                            return StubIdp.AccessValid(s.AccessToken) ? Results.Json(new { ok = true, path = c.Request.Path.Value }) : Results.Unauthorized(); // the API call itself uses the bearer token server-side
                        });
                        e.MapPost("/bff/logout", (HttpContext c) =>
                        {
                            var s = Authenticate(c, store);
                            if (s is null || !CsrfOk(c, s))
                            {
                                return Results.StatusCode(s is null ? 401 : 403);
                            }

                            store.Delete(s.Id);
                            c.Response.Headers.Append("Set-Cookie", $"{Cookie}=; Path=/; Secure; HttpOnly; SameSite=Lax; Max-Age=0");
                            return Results.NoContent();
                        });
                    });
                }))
            .StartAsync();
    }

    private static Session? Authenticate(HttpContext c, SharedSessionStore store)
    {
        var raw = c.Request.Headers.Cookie.ToString().Split(';', StringSplitOptions.TrimEntries).FirstOrDefault(p => p.StartsWith(Cookie + "=", StringComparison.Ordinal));
        if (raw is null)
        {
            return null;
        }

        var s = store.Get(raw[(Cookie.Length + 1)..]);
        // A session works only on the host it was created for: a Console session never works on a customer organization host and the reverse.
        return s is not null && string.Equals(s.Host, c.Request.Host.Host, StringComparison.OrdinalIgnoreCase) ? s : null;
    }

    private static bool CsrfOk(HttpContext c, Session s)
    {
        var site = c.Request.Headers["Sec-Fetch-Site"].ToString();
        var origin = c.Request.Headers.Origin.ToString();
        if (site is not ("" or "same-origin" or "none"))
        {
            return false;
        }

        if (origin.Length > 0 && !string.Equals(new Uri(origin).Host, c.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(c.Request.Headers["X-CSRF"].ToString()), System.Text.Encoding.UTF8.GetBytes(s.Csrf));
    }

    /// <summary>Single-flight refresh across instances: one instance wins the lease and refreshes; the others wait and re-read the stored session.</summary>
    private static async Task<Session> EnsureFreshAsync(SharedSessionStore store, StubIdp idp, Session s)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var current = store.Get(s.Id) ?? throw new InvalidOperationException("session gone");
            if (current.AccessExpires > DateTimeOffset.UtcNow.AddMilliseconds(200))
            {
                return current;
            }

            if (store.TryAcquireRefreshLease(s.Id))
            {
                try
                {
                    var latest = store.Get(s.Id)!;
                    if (latest.AccessExpires > DateTimeOffset.UtcNow.AddMilliseconds(200))
                    {
                        return latest;
                    }

                    var t = idp.Refresh(latest.RefreshToken);
                    var next = latest with { AccessToken = t.Access, RefreshToken = t.Refresh, AccessExpires = t.Expires, Version = latest.Version + 1 };
                    store.Put(next);
                    return next;
                }
                finally
                {
                    store.ReleaseRefreshLease(s.Id);
                }
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("refresh did not complete");
    }
}
