using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>
/// The request limits of the security baseline at the token and authorization endpoints and on the admin API (gap G-33; owner decision 2026-11-28, spec 007 section 9). Token: 60 a minute
/// for a confidential client, counted once its secret is verified, and for a public client per client and address. Authorization: 120 a minute per address. Admin API: 600 a minute per
/// principal. All per organization.
/// </summary>
public sealed partial class AuthorizationCodeTests
{
    private static async Task AssertTooManyAsync(HttpResponseMessage response, string code, string field = "error")
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        var body = await JsonAsync(response);
        Assert.Equal(code, body.GetProperty(field).GetString());
        Assert.False(body.TryGetProperty("access_token", out _));
    }

    private static async Task SucceedAsync(Func<Task<HttpResponseMessage>> request, int times)
    {
        for (var i = 0; i < times; i++)
        {
            var response = await request();
            Assert.True(response.IsSuccessStatusCode, $"request {i + 1} answered {(int)response.StatusCode}");
        }
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-16")]
    public async Task A_confidential_client_gets_sixty_token_requests_a_minute_wherever_they_come_from()
    {
        // Wrong secrets, which anyone who knows the id can send, use up nothing of the client's own allowance.
        await FailAsync(From("198.51.100.99"), 10);

        await SucceedAsync(() => Right(From(Home)), 30);
        await SucceedAsync(() => Right(From(Elsewhere)), 30);

        await AssertTooManyAsync(await Right(From(Home)), "temporarily_unavailable");
        await AssertTooManyAsync(await Right(From("198.51.100.9")), "temporarily_unavailable");

        // Another client, and the other endpoints, still answer.
        await WebTokensAsync();
        Assert.True((await Right(From(Home), "/connect/introspect")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-16")]
    public async Task A_public_client_is_counted_for_each_address_and_a_refused_refresh_does_not_use_up_the_token()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "spa-app", "openid offline_access");
        var refresh = (await JsonAsync(await ExchangeAsync(From(Home), code, verifier))).GetProperty("refresh_token").GetString()!;

        async Task<HttpResponseMessage> RefreshAsync(string address)
        {
            var response = await From(address).PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = "spa-app", ["refresh_token"] = refresh,
            }));
            if (response.IsSuccessStatusCode)
            {
                refresh = (await JsonAsync(response)).GetProperty("refresh_token").GetString()!;
            }

            return response;
        }

        // The code exchange was the first of the sixty.
        await SucceedAsync(() => RefreshAsync(Home), 59);
        await AssertTooManyAsync(await RefreshAsync(Home), "temporarily_unavailable");

        // The same refresh token still works: the refusal came before it was redeemed. Somebody else at another address has an allowance of their own.
        Assert.True((await RefreshAsync(Elsewhere)).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-17")]
    public async Task One_address_gets_a_hundred_and_twenty_authorization_requests_a_minute()
    {
        var (_, challenge) = Pkce();
        var url = AuthorizeUrl(challenge: challenge);

        for (var i = 0; i < 120; i++)
        {
            // Valid and invalid requests count alike.
            var response = await GetAsync(From(Home), i % 2 == 0 ? url : AuthorizeUrl(clientId: "nobody", challenge: challenge), withSession: false);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        var refused = await GetAsync(From(Home), url, withSession: true);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.Null(refused.Headers.Location);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await GetAsync(From(Elsewhere), url, withSession: true)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await GetAsync(From(Home, "b"), url, withSession: false)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-22")]
    public async Task A_confidential_client_gets_six_hundred_introspections_a_minute_of_its_own_and_the_refusal_is_counted()
    {
        var refusals = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "synvro.rate_limit.refused.total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var labels = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            for (var i = 0; i < value; i++)
            {
                refusals.Enqueue($"{labels["limit"]} {labels["organization"]}");
            }
        });
        listener.Start();

        // Failures, which anyone who knows the id can cause, use up nothing of the client's allowance (AB-10 keeps its own, separate limit).
        await FailAsync(From("198.51.100.99"), 10, "/connect/introspect");

        await SucceedAsync(() => Right(From(Home), "/connect/introspect"), 300);
        await SucceedAsync(() => Right(From(Elsewhere), "/connect/introspect"), 300);

        // The allowance is the client's, not the address's.
        await AssertTooManyAsync(await Right(From(Home), "/connect/introspect"), "temporarily_unavailable");
        await AssertTooManyAsync(await Right(From("198.51.100.9"), "/connect/introspect"), "temporarily_unavailable");
        Assert.Contains($"introspection {OrgA}", refusals);

        // Separate from the token endpoint's sixty, from revocation, from other clients and from other organizations.
        Assert.True((await Right(From(Home))).IsSuccessStatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Right(From(Home), "/connect/revocation")).StatusCode);
        Assert.True((await AuthenticateAtAsync(From(Home), "/connect/introspect", "web-app", "web-secret")).IsSuccessStatusCode);

        // The refusal says nothing of the token or the secret, and is not an authentication failure.
        var refused = await Right(From(Home), "/connect/introspect");
        Assert.DoesNotContain("bot-secret", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-API-004")]
    [Trait("AS", "AS-API-05")]
    public async Task One_principal_gets_six_hundred_admin_requests_a_minute_and_the_refusal_is_counted_for_the_organization()
    {
        var refusals = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "synvro.rate_limit.refused.total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var labels = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            for (var i = 0; i < value; i++)
            {
                refusals.Enqueue($"{labels["limit"]} {labels["organization"]}");
            }
        });
        listener.Start();

        var bot = await JsonAsync(await From(Home).PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "ops-bot", ["client_secret"] = "bot-secret", ["scope"] = "admin",
        })));
        HttpClient WithToken(string address, string token)
        {
            var client = From(address);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        var token = bot.GetProperty("access_token").GetString()!;
        await SucceedAsync(() => WithToken(Home, token).GetAsync("/admin/v1/ping"), 600);

        // The allowance is the principal's, not the address's.
        await AssertTooManyAsync(await WithToken(Elsewhere, token).GetAsync("/admin/v1/ping"), "rate_limit.exceeded", "code");
        Assert.Contains($"admin {OrgA}", refusals);

        // Another principal at the same address still has theirs.
        var person = await AdminTokenAsync();
        Assert.True((await WithToken(Home, person).GetAsync("/admin/v1/ping")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-API-004")]
    [Trait("AS", "AS-API-10")]
    public async Task Principals_together_cannot_pass_the_organization_quota_and_the_refusal_is_counted()
    {
        var refusals = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "synvro.rate_limit.refused.total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var labels = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            for (var i = 0; i < value; i++)
            {
                refusals.Enqueue($"{labels["limit"]} {labels["organization"]}");
            }
        });
        listener.Start();

        var bot = await BotTokenAsync();
        var person = await AdminTokenAsync();

        // 400 and 300 are each far below one principal's 600 and together exactly the quota of these tests.
        await SucceedAsync(() => AdminCall(Home, bot).GetAsync("/admin/v1/ping"), 400);
        await SucceedAsync(() => AdminCall(Home, person).GetAsync("/admin/v1/ping"), 300);

        // Neither principal is over its own limit, yet whoever asks next is refused, from any address.
        await AssertTooManyAsync(await AdminCall(Home, bot).GetAsync("/admin/v1/ping"), "rate_limit.exceeded", "code");
        await AssertTooManyAsync(await AdminCall(Elsewhere, person).GetAsync("/admin/v1/ping"), "rate_limit.exceeded", "code");
        Assert.Contains($"admin_organization {OrgA}", refusals);
        Assert.DoesNotContain($"admin {OrgA}", refusals);
    }

    [Fact]
    [Trait("FR", "FR-API-004")]
    [Trait("AS", "AS-API-10")]
    public async Task A_request_refused_for_its_own_principals_limit_is_not_counted_against_the_organization()
    {
        var bot = await BotTokenAsync();
        var person = await AdminTokenAsync();

        await SucceedAsync(() => AdminCall(Home, bot).GetAsync("/admin/v1/ping"), 600);
        // One principal that keeps asking over its own limit must not use up what the others have.
        for (var i = 0; i < 80; i++)
        {
            await AssertTooManyAsync(await AdminCall(Home, bot).GetAsync("/admin/v1/ping"), "rate_limit.exceeded", "code");
        }

        // 600 were counted, so exactly 100 of the quota are left for another principal.
        await SucceedAsync(() => AdminCall(Home, person).GetAsync("/admin/v1/ping"), 100);
        await AssertTooManyAsync(await AdminCall(Home, person).GetAsync("/admin/v1/ping"), "rate_limit.exceeded", "code");
    }

    [Fact]
    [Trait("FR", "FR-API-004")]
    [Trait("AS", "AS-API-10")]
    public void The_quota_of_an_organization_is_3000_a_minute_unless_the_operator_sets_it()
    {
        Assert.Equal(3000, new ProtocolOptions().AdminOrganizationPerMinute);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddProtocolModule(new ProtocolOptions(AdminOrganizationPerMinute: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddProtocolModule(new ProtocolOptions(AdminOrganizationPerMinute: 1_000_001)));
    }

    private async Task<string> BotTokenAsync()
    {
        var response = await JsonAsync(await From(Home).PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "ops-bot", ["client_secret"] = "bot-secret", ["scope"] = "admin",
        })));
        return response.GetProperty("access_token").GetString()!;
    }

    private HttpClient AdminCall(string address, string token)
    {
        var client = From(address);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
