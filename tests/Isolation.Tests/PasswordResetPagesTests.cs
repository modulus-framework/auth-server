using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>Forgot and reset password pages (FR-AUT-005, FR-USR-003): CSRF, uniform answer, policy message, generic invalid link. The port is faked; the service has its own tests.</summary>
public partial class PasswordResetPagesTests
{
    private sealed class Port : IPasswordResetPort
    {
        public List<string?> Requested { get; } = [];

        public Result Outcome { get; set; } = Result.Success();

        public Task RequestAsync(Guid organizationId, Uri organizationBaseUri, string? email, CancellationToken cancellationToken)
        {
            lock (Requested)
            {
                Requested.Add(email);
            }

            return Task.CompletedTask;
        }

        public Task<Result> CompleteAsync(Guid organizationId, string? token, string? newPassword, CancellationToken cancellationToken) => Task.FromResult(Outcome);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private static async Task<(IHost Host, Port Port)> StartAsync(int? rateLimit = null, int? burstPermits = null)
    {
        var port = new Port();
        var organization = Guid.CreateVersion7();
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<IPasswordResetPort>(port);
                if (rateLimit is { } permits)
                {
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddAuthPageRateLimit(permits, TimeSpan.FromMinutes(10), burstPermits ?? 1000);
                }
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(context.Request.Headers.TryGetValue("X-Test-Organization", out var other) ? Guid.Parse(other.ToString()) : organization), "t", new Uri("https://t.auth.localhost/")));
                    await next();
                });
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Ip", out var ip))
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                    }

                    await next();
                });
                app.UseRouting();
                if (rateLimit is not null)
                {
                    app.UseRateLimiter();
                }

                app.UseEndpoints(e => e.MapPasswordResetEndpoints());
            })).StartAsync();
        return (host, port);
    }

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    private static async Task<(string Csrf, string Cookie)> GetFormAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {html}");
        var cookie = response.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        return (CsrfField().Match(html).Groups[1].Value, cookie);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string cookie, Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-07")]
    public async Task Forgot_password_answers_the_same_for_any_address_and_rejects_a_missing_csrf()
    {
        var (host, port) = await StartAsync();
        using var _ = host;
        var client = host.GetTestClient();
        var (csrf, cookie) = await GetFormAsync(client, "/auth/forgot-password");

        var known = await (await PostAsync(client, "/auth/forgot-password", cookie, new() { ["csrf"] = csrf, ["email"] = "ada@mail.example" })).Content.ReadAsStringAsync();
        var unknown = await (await PostAsync(client, "/auth/forgot-password", cookie, new() { ["csrf"] = csrf, ["email"] = "nobody@mail.example" })).Content.ReadAsStringAsync();
        Assert.Contains(PasswordResetEndpoints.Accepted, known, StringComparison.Ordinal);
        Assert.Contains(PasswordResetEndpoints.Accepted, unknown, StringComparison.Ordinal);

        var bad = await PostAsync(client, "/auth/forgot-password", cookie, new() { ["csrf"] = "wrong", ["email"] = "ada@mail.example" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        for (var i = 0; i < 50 && port.Requested.Count < 2; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(2, port.Requested.Count);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-06")]
    public async Task Reset_page_changes_the_password_shows_policy_text_and_hides_token_problems()
    {
        var (host, port) = await StartAsync();
        using var _ = host;
        var client = host.GetTestClient();
        var (csrf, cookie) = await GetFormAsync(client, "/auth/reset-password?token=abc");
        Dictionary<string, string> Form(string confirm = "same-password-12345") => new() { ["csrf"] = csrf, ["token"] = "abc", ["password"] = "same-password-12345", ["confirm"] = confirm };

        Assert.Contains("do not match", await (await PostAsync(client, "/auth/reset-password", cookie, Form("other"))).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        port.Outcome = Result.Failure(Error.Validation("user.password_too_short", "Use at least 12 characters."));
        Assert.Contains("at least 12 characters", await (await PostAsync(client, "/auth/reset-password", cookie, Form())).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        port.Outcome = Result.Failure(Error.Validation("password_reset.invalid_token", "internal detail"));
        var invalid = await (await PostAsync(client, "/auth/reset-password", cookie, Form())).Content.ReadAsStringAsync();
        Assert.Contains("invalid or has expired", invalid, StringComparison.Ordinal);
        Assert.DoesNotContain("internal detail", invalid, StringComparison.Ordinal);

        port.Outcome = Result.Success();
        Assert.Contains("Password changed", await (await PostAsync(client, "/auth/reset-password", cookie, Form())).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var noCsrf = Form();
        noCsrf["csrf"] = "wrong";
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/auth/reset-password", cookie, noCsrf)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(new Uri("/auth/reset-password", UriKind.Relative))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AB-09")]
    public async Task One_address_posting_too_often_is_limited_while_another_address_and_page_views_are_not()
    {
        var (host, _) = await StartAsync(rateLimit: 3);
        using var _ = host;
        var client = host.GetTestClient();
        var (csrf, cookie) = await GetFormAsync(client, "/auth/forgot-password");

        async Task<HttpResponseMessage> Post(string ip, Guid? organization = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/forgot-password") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["email"] = "a@mail.example" }) };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("X-Test-Ip", ip);
            if (organization is { } id)
            {
                request.Headers.Add("X-Test-Organization", id.ToString());
            }

            return await client.SendAsync(request);
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post("203.0.113.5")).StatusCode);
        }

        var limited = await Post("203.0.113.5");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.Contains("rate_limited", await limited.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await Post("203.0.113.6")).StatusCode); // another address has its own allowance
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Post("203.0.113.5", Guid.CreateVersion7())).StatusCode); // and so has the same address in another organization
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/auth/forgot-password", UriKind.Relative))).StatusCode); // viewing the page is not limited
    }

    // Owner decision 2026-11-27: ten a minute as well as thirty in ten minutes.
    [Fact]
    [Trait("AS", "AB-09")]
    public async Task By_default_the_short_limit_stops_a_burst_and_says_how_long_to_wait()
    {
        var (host, _) = await StartAsync(rateLimit: AuthPageRateLimit.DefaultPermits, burstPermits: AuthPageRateLimit.DefaultBurstPermits);
        using var _ = host;
        var client = host.GetTestClient();
        var (csrf, cookie) = await GetFormAsync(client, "/auth/forgot-password");
        HttpResponseMessage? last = null;
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < AuthPageRateLimit.DefaultBurstPermits + 1; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/auth/forgot-password") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["email"] = "a@mail.example" }) };
            request.Headers.Add("Cookie", cookie);
            last = await client.SendAsync(request);
            statuses.Add(last.StatusCode);
        }

        Assert.Equal((10, 30), (AuthPageRateLimit.DefaultBurstPermits, AuthPageRateLimit.DefaultPermits));
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(10));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.InRange(last!.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
    }
}
