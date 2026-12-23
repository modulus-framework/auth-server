using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-AUT-004, AS-AUT-05: ending an SSO session queues a signed logout token per application with a back-channel endpoint, and the worker delivers it with retry and dead-letter.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FixedOrganizations(params Guid[] ids) : IOrganizationLister
    {
        public Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

    private sealed class Receiver(Func<Uri, int, HttpStatusCode> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(Uri Url, string Token)> Calls { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Equal("application/x-www-form-urlencoded", request.Content.Headers.ContentType!.MediaType);
            var token = System.Web.HttpUtility.ParseQueryString(form)["logout_token"]!;
            Calls.Add((request.RequestUri!, token));
            return new HttpResponseMessage(respond(request.RequestUri!, Calls.Count(c => c.Url == request.RequestUri)));
        }
    }

    private async Task<(string ClientId, Guid ApplicationId)> CreateWebAppAsync(Guid org, string? backchannelUri)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/")));
        var bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
        var created = await bus.SendAsync(new CreateApplicationCommand("SPA", "spa", [Redirect], ["openid", "profile"], null, false, null, FirstParty: true));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        if (backchannelUri is not null)
        {
            var set = await bus.SendAsync(new SetBackchannelLogoutCommand(created.Value.Application.Id, backchannelUri, true));
            Assert.True(set.IsSuccess, set.IsFailure ? set.Error.Code : null);
        }

        return (created.Value.Application.ClientId, created.Value.Application.Id);
    }

    /// <summary>A second application's silent sign-in in the browser that already has a session (no login page).</summary>
    private static async Task SignInSilentlyAsync(Browser browser, string clientId)
    {
        var back = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        Assert.StartsWith(Redirect, back.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(string.Empty, Param(back.Headers.Location, "code"));
    }

    private static async Task LogoutAsync(Browser browser)
    {
        var page = await (await browser.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString("/connect/authorize?client_id=x"))).Content.ReadAsStringAsync();
        await browser.PostAsync("/auth/logout", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value });
    }

    private BackchannelLogoutDelivery Delivery(Receiver receiver, TimeProvider time) =>
        new(pg.App, new FixedOrganizations(OrgA, OrgB), receiver, time, NullLogger<BackchannelLogoutDelivery>.Instance);

    /// <summary>The tests share one database: rows queued by other tests must not be delivered (and counted) in this one.</summary>
    private Task SetAsideOthersAsync(params string[] mine) =>
        ExecAsync("UPDATE protocol.backchannel_logout_deliveries SET status = 'Dead', logout_token = NULL WHERE status = 'Pending' AND NOT (client_id = ANY(@mine))", ("mine", mine));

    private static readonly BackchannelLogoutOptions Options = new() { PollSeconds = 1 };

    private async Task<string> RowAsync(string column, Guid org, string clientId) =>
        await ScalarAsync($"SELECT {column} FROM protocol.backchannel_logout_deliveries WHERE organization_id = @o AND client_id = @c", ("o", org), ("c", clientId));

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("AS", "AS-AUT-05")]
    public async Task A_session_shared_by_two_applications_sends_a_logout_token_to_each_endpoint_that_is_registered()
    {
        var username = "ivy-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var (first, _) = await CreateWebAppAsync(OrgA, "https://rp1.example.com/bcl");
        var (second, _) = await CreateWebAppAsync(OrgA, "https://rp2.example.com/bcl");
        var (silent, _) = await CreateWebAppAsync(OrgA, null);
        var (_, browser) = await SignInAsync(first, username, Pkce().Challenge);
        await SignInSilentlyAsync(browser, second);
        await SignInSilentlyAsync(browser, silent);
        var sessionId = await ScalarAsync("SELECT id FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId));

        await LogoutAsync(browser);

        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM protocol.backchannel_logout_deliveries WHERE organization_id = @o AND session_id = @s", ("o", OrgA), ("s", Guid.Parse(sessionId))));
        var receiver = new Receiver((_, _) => HttpStatusCode.NoContent);
        await SetAsideOthersAsync(first, second, silent);
        var result = await Delivery(receiver, TimeProvider.System).RunOnceAsync(Options, CancellationToken.None);

        Assert.Equal(new DeliveryRunResult(2, 0, 0), result);
        Assert.Equal(["https://rp1.example.com/bcl", "https://rp2.example.com/bcl"], receiver.Calls.Select(c => c.Url.AbsoluteUri).Order().ToArray());
        var key = _host.Services.GetRequiredService<IOrganizationKeyProvider>().SigningCredentials(OrgA)[0].Key;
        foreach (var (url, token) in receiver.Calls)
        {
            var expectedAudience = url.Host == "rp1.example.com" ? first : second;
            var validated = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters { ValidIssuer = "https://a.auth.localhost/", ValidAudience = expectedAudience, IssuerSigningKey = key, ValidTypes = ["logout+jwt"] });
            Assert.True(validated.IsValid, validated.Exception?.Message);
            var jwt = (JsonWebToken)validated.SecurityToken;
            Assert.Equal(userId.ToString(), jwt.Subject);
            Assert.Equal(sessionId, jwt.GetClaim("sid").Value);
            Assert.False(string.IsNullOrEmpty(jwt.Id));
            Assert.False(jwt.TryGetClaim("nonce", out _));
            Assert.True(JsonDocument.Parse(jwt.GetClaim("events").Value).RootElement.TryGetProperty(LogoutTokenFactory.EventName, out _));
            Assert.True(jwt.ValidTo - jwt.ValidFrom <= TimeSpan.FromMinutes(5));
        }

        // Delivered rows keep no token.
        Assert.Equal("Delivered", await RowAsync("status", OrgA, first));
        Assert.Equal(string.Empty, await RowAsync("coalesce(logout_token, '')", OrgA, first));
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("AS", "AS-AUT-05")]
    public async Task A_failed_delivery_is_retried_after_the_backoff_and_not_before()
    {
        var username = "jon-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var (client, _) = await CreateWebAppAsync(OrgA, "https://rp3.example.com/bcl");
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);
        await LogoutAsync(browser);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var receiver = new Receiver((_, n) => n == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        var delivery = Delivery(receiver, time);
        await SetAsideOthersAsync(client);

        Assert.Equal(new DeliveryRunResult(0, 1, 0), await delivery.RunOnceAsync(Options, CancellationToken.None));
        Assert.Equal("http_500", await RowAsync("last_error", OrgA, client));
        Assert.Equal(default, await delivery.RunOnceAsync(Options, CancellationToken.None)); // not due yet
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(new DeliveryRunResult(1, 0, 0), await delivery.RunOnceAsync(Options, CancellationToken.None));

        Assert.Equal("2", await RowAsync("attempts", OrgA, client));
        Assert.Equal("Delivered", await RowAsync("status", OrgA, client));
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("AS", "AS-AUT-05")]
    public async Task A_delivery_that_keeps_failing_is_dead_lettered_before_the_token_expires_and_the_token_is_cleared()
    {
        var username = "kit-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var (client, _) = await CreateWebAppAsync(OrgA, "https://rp4.example.com/bcl");
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);
        await LogoutAsync(browser);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var receiver = new Receiver((_, _) => HttpStatusCode.BadGateway);
        var delivery = Delivery(receiver, time);
        await SetAsideOthersAsync(client);

        var dead = 0;
        for (var i = 0; i < 10 && dead == 0; i++)
        {
            dead = (await delivery.RunOnceAsync(Options, CancellationToken.None)).Dead;
            time.Advance(TimeSpan.FromSeconds(250));
        }

        Assert.Equal(1, dead);
        Assert.Equal("Dead", await RowAsync("status", OrgA, client));
        Assert.Equal("http_502", await RowAsync("last_error", OrgA, client));
        Assert.Equal(string.Empty, await RowAsync("coalesce(logout_token, '')", OrgA, client));
        var calls = receiver.Calls.Count;
        time.Advance(TimeSpan.FromMinutes(10));
        await delivery.RunOnceAsync(Options, CancellationToken.None);
        Assert.Equal(calls, receiver.Calls.Count); // nothing more is sent
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task The_id_token_carries_the_session_id_that_the_logout_token_repeats()
    {
        var username = "lee-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var (client, _) = await CreateWebAppAsync(OrgA, "https://rp5.example.com/bcl");
        var (verifier, challenge) = Pkce();
        var (code, browser) = await SignInAsync(client, username, challenge);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = client, ["redirect_uri"] = Redirect });
        var idToken = new JsonWebToken(JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement.GetProperty("id_token").GetString()!);
        var sessionId = await ScalarAsync("SELECT id FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId));

        Assert.Equal(sessionId, idToken.GetClaim("sid").Value);

        // RP-initiated logout goes through the same path as the login page's logout.
        var logout = await browser.GetAsync($"/connect/logout?client_id={client}&id_token_hint={idToken.EncodedToken}");
        Assert.True(logout.IsSuccessStatusCode, await logout.Content.ReadAsStringAsync());
        Assert.Equal("Pending", await RowAsync("status", OrgA, client));
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("Category", "Isolation")]
    public async Task Queued_logout_tokens_are_invisible_to_another_organization()
    {
        var username = "meg-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var (client, _) = await CreateWebAppAsync(OrgA, "https://rp6.example.com/bcl");
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);
        await LogoutAsync(browser);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            scope.Parameters.AddWithValue("org", OrgB.ToString());
            await scope.ExecuteNonQueryAsync();
        }

        await using var count = new NpgsqlCommand("SELECT count(*) FROM protocol.backchannel_logout_deliveries WHERE client_id = @c", connection, transaction);
        count.Parameters.AddWithValue("c", client);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task Suspending_a_user_queues_a_logout_token_for_each_application_of_the_ended_session()
    {
        var username = "nat-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var (client, _) = await CreateWebAppAsync(OrgA, "https://rp7.example.com/bcl");
        await SignInAsync(client, username, Pkce().Challenge);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://x.auth.localhost/")));
            var suspended = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new SuspendUserCommand(userId, "test"));
            Assert.True(suspended.IsSuccess, suspended.IsFailure ? suspended.Error.Code : null);
        }

        Assert.Equal("Pending", await RowAsync("status", OrgA, client));
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task Discovery_announces_back_channel_logout_with_session_support()
    {
        var browser = new Browser(_host);
        var json = JsonDocument.Parse(await (await browser.GetAsync("/.well-known/openid-configuration")).Content.ReadAsStringAsync()).RootElement;

        Assert.True(json.GetProperty("backchannel_logout_supported").GetBoolean());
        Assert.True(json.GetProperty("backchannel_logout_session_supported").GetBoolean());
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    [Trait("FR", "FR-AUT-004")]
    [Trait("Category", "Security")]
    public void The_outbound_guard_refuses_private_and_loopback_addresses(string address, bool allowed) =>
        Assert.Equal(allowed, SsrfGuard.IsPublic(IPAddress.Parse(address)));
}
