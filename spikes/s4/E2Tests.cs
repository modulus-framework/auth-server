using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Synvro.Spikes.S4;

[Trait("Spike", "S4")]
public class E2Tests
{
    private static HttpClient ClientFor(IHost host, string hostName = "console.auth.localhost")
    {
        var c = host.GetTestClient();
        c.BaseAddress = new Uri($"https://{hostName}");
        return c;
    }

    private static async Task<(string Cookie, string Csrf, SharedSessionStore Store, StubIdp Idp, IHost[] Hosts)> StartAsync()
    {
        var store = new SharedSessionStore();
        var idp = new StubIdp();
        var hosts = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => BffHost.StartAsync(store, idp)));
        var login = await ClientFor(hosts[0]).PostAsync("/bff/test-login", null);
        var set = login.Headers.GetValues("Set-Cookie").Single();
        var cookie = set.Split(';')[0];
        using var me = JsonDocument.Parse(await Send(ClientFor(hosts[0]), HttpMethod.Get, "/bff/user", cookie).ContinueWith(t => t.Result.Content.ReadAsStringAsync()).Unwrap());
        return (cookie, me.RootElement.GetProperty("csrfToken").GetString()!, store, idp, hosts);
    }

    private static Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string path, string cookie, Dictionary<string, string>? headers = null)
    {
        var req = new HttpRequestMessage(m, path);
        req.Headers.Add("Cookie", cookie);
        foreach (var (k, v) in headers ?? [])
        {
            req.Headers.TryAddWithoutValidation(k, v);
        }

        return c.SendAsync(req);
    }

    [Fact]
    public async Task E2_cookie_attributes_and_no_token_in_any_browser_reachable_response()
    {
        var (cookie, csrf, store, idp, hosts) = await StartAsync();
        try
        {
            var login = await ClientFor(hosts[1]).PostAsync("/bff/test-login", null);
            var set = login.Headers.GetValues("Set-Cookie").Single();
            Assert.StartsWith("__Host-sid=", set);
            Assert.Contains("Secure", set);
            Assert.Contains("HttpOnly", set);
            Assert.Contains("SameSite=Lax", set);
            Assert.Contains("Path=/", set);
            Assert.DoesNotContain("Domain=", set);

            var bodies = new List<string>
            {
                await (await Send(ClientFor(hosts[0]), HttpMethod.Get, "/bff/user", cookie)).Content.ReadAsStringAsync(),
                await (await Send(ClientFor(hosts[1]), HttpMethod.Get, "/bff/api/things", cookie)).Content.ReadAsStringAsync(),
            };
            var session = store.Get(cookie.Split('=')[1])!;
            foreach (var body in bodies)
            {
                Assert.DoesNotContain(session.AccessToken, body);
                Assert.DoesNotContain(session.RefreshToken, body);
                Assert.DoesNotContain("access-", body);
                Assert.DoesNotContain("refresh-", body);
            }
        }
        finally
        {
            foreach (var h in hosts) { h.Dispose(); }
        }
    }

    [Fact]
    public async Task E2_csrf_cross_site_post_and_cross_origin_fetch_are_rejected()
    {
        var (cookie, csrf, _, _, hosts) = await StartAsync();
        try
        {
            var c = ClientFor(hosts[2]);
            // Cross-site form post: the browser sends the cookie (SameSite=Lax does not cover POST sub-requests from other sites, but test the server rule anyway).
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, HttpMethod.Post, "/bff/api/things", cookie, new() { ["Sec-Fetch-Site"] = "cross-site", ["Origin"] = "https://evil.example" })).StatusCode);
            // Cross-origin fetch with a stolen-looking token still fails on Origin / Sec-Fetch-Site.
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, HttpMethod.Post, "/bff/api/things", cookie, new() { ["Sec-Fetch-Site"] = "cross-site", ["Origin"] = "https://evil.example", ["X-CSRF"] = csrf })).StatusCode);
            // Same-origin without the antiforgery header, or with a wrong one, fails.
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, HttpMethod.Post, "/bff/api/things", cookie, new() { ["Sec-Fetch-Site"] = "same-origin" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, HttpMethod.Post, "/bff/api/things", cookie, new() { ["Sec-Fetch-Site"] = "same-origin", ["X-CSRF"] = "wrong" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(c, HttpMethod.Post, "/bff/logout", cookie, new() { ["Sec-Fetch-Site"] = "cross-site" })).StatusCode);
            // The legitimate same-origin call works.
            Assert.Equal(HttpStatusCode.OK, (await Send(c, HttpMethod.Post, "/bff/api/things", cookie, new() { ["Sec-Fetch-Site"] = "same-origin", ["Origin"] = "https://console.auth.localhost", ["X-CSRF"] = csrf })).StatusCode);
        }
        finally
        {
            foreach (var h in hosts) { h.Dispose(); }
        }
    }

    [Fact]
    public async Task E2_concurrent_requests_across_three_instances_cause_exactly_one_refresh_and_no_reuse_alarm()
    {
        var (cookie, _, _, idp, hosts) = await StartAsync();
        try
        {
            await Task.Delay(2300); // access token expires
            var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Send(ClientFor(hosts[i % 3]), HttpMethod.Get, "/bff/api/things", cookie)));
            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(1, idp.Refreshes);
            Assert.False(idp.ReuseDetected);
        }
        finally
        {
            foreach (var h in hosts) { h.Dispose(); }
        }
    }

    [Fact]
    public async Task E2_logout_on_one_instance_ends_the_session_on_all_and_sessions_are_host_bound()
    {
        var (cookie, csrf, _, _, hosts) = await StartAsync();
        try
        {
            // A Console session replayed on a customer organization host does not authenticate.
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(ClientFor(hosts[0], "acme.auth.localhost"), HttpMethod.Get, "/bff/user", cookie)).StatusCode);

            Assert.Equal(HttpStatusCode.NoContent, (await Send(ClientFor(hosts[0]), HttpMethod.Post, "/bff/logout", cookie, new() { ["Sec-Fetch-Site"] = "same-origin", ["X-CSRF"] = csrf })).StatusCode);
            foreach (var h in hosts)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await Send(ClientFor(h), HttpMethod.Get, "/bff/user", cookie)).StatusCode);
            }
        }
        finally
        {
            foreach (var h in hosts) { h.Dispose(); }
        }
    }

    // Negative control: without single-flight, a second refresh with the already-rotated token trips the reuse detector, so the test above could fail.
    [Fact]
    public void E2_control_refreshing_twice_with_the_same_token_is_detected_as_reuse()
    {
        var idp = new StubIdp();
        var t = idp.Issue();
        _ = idp.Refresh(t.Refresh);
        Assert.Throws<InvalidOperationException>(() => idp.Refresh(t.Refresh));
        Assert.True(idp.ReuseDetected);
    }
}
