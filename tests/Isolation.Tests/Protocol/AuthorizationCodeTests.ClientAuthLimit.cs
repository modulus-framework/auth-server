using System.Net;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>
/// Failed client authentication at the token, introspection and revocation endpoints is limited and audited (security baseline, "Abuse limits"; AB-10; owner decisions 2026-11-27, spec 007
/// section 9): per organization, 10 failures a minute and 30 in 10 minutes for one client id from one address, and 30 and 90 for one address whatever it names.
/// </summary>
public sealed partial class AuthorizationCodeTests
{
    private const string Home = "198.51.100.7";
    private const string Elsewhere = "198.51.100.8";
    private const string AddressHeader = "X-Test-Address";

    private HttpClient From(string address, string organization = "a")
    {
        var client = Client(organization);
        client.DefaultRequestHeaders.Add(AddressHeader, address);
        return client;
    }

    private static Task<HttpResponseMessage> AuthenticateAtAsync(HttpClient client, string endpoint, string clientId, string secret) =>
        endpoint == "/connect/token"
            ? client.PostAsync(endpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret, ["scope"] = "orders.read",
            }))
            : PostAsync(client, endpoint, "not-a-token", clientId, secret);

    private static Task<HttpResponseMessage> Right(HttpClient client, string endpoint = "/connect/token") => AuthenticateAtAsync(client, endpoint, "ops-bot", "bot-secret");

    private static Task<HttpResponseMessage> Wrong(HttpClient client, string endpoint = "/connect/token", string clientId = "ops-bot") =>
        AuthenticateAtAsync(client, endpoint, clientId, "guessed-secret-value");

    private static async Task FailAsync(HttpClient client, int times, string endpoint = "/connect/token", string clientId = "ops-bot")
    {
        for (var i = 0; i < times; i++)
        {
            var response = await Wrong(client, endpoint, clientId);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"failure {i + 1} at {endpoint} answered {(int)response.StatusCode}");
            Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
        }
    }

    private static async Task AssertLimitedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        var body = await JsonAsync(response);
        Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("access_token", out _));
        Assert.False(body.TryGetProperty("active", out _));
    }

    [Theory]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    [InlineData("/connect/token")]
    [InlineData("/connect/introspect")]
    [InlineData("/connect/revoke")]
    public async Task After_ten_failures_a_client_is_refused_from_that_address_even_with_the_right_secret(string endpoint)
    {
        await FailAsync(From(Home), 10, endpoint);

        await AssertLimitedAsync(await Wrong(From(Home), endpoint));
        await AssertLimitedAsync(await Right(From(Home), endpoint));

        // Nobody else is affected: the same client from another address, another client from this one, and the same address in another organization.
        Assert.True((await Right(From(Elsewhere), endpoint)).IsSuccessStatusCode);
        Assert.True((await AuthenticateAtAsync(From(Home), "/connect/introspect", "web-app", "web-secret")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Wrong(From(Home, "b"), endpoint)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    public async Task The_three_endpoints_share_one_allowance_and_successes_cost_nothing()
    {
        for (var i = 0; i < 40; i++)
        {
            Assert.True((await Right(From(Home))).IsSuccessStatusCode);
        }

        await FailAsync(From(Home), 4, "/connect/token");
        await FailAsync(From(Home), 3, "/connect/introspect");
        await FailAsync(From(Home), 3, "/connect/revoke");

        await AssertLimitedAsync(await Right(From(Home)));
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    public async Task An_address_naming_many_clients_is_refused_after_thirty_failures()
    {
        // Unknown client ids, which OpenIddict itself would turn away before the secret is looked at, count like any other.
        for (var i = 0; i < 30; i++)
        {
            await FailAsync(From(Home), 1, i % 2 == 0 ? "/connect/token" : "/connect/introspect", $"nobody-{i}");
        }

        await AssertLimitedAsync(await Wrong(From(Home), clientId: "nobody-30"));
        await AssertLimitedAsync(await Right(From(Home)));
        Assert.True((await Right(From(Elsewhere))).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    public async Task A_wrong_secret_on_a_refresh_counts_too()
    {
        var (_, refresh) = await WebTokensAsync();
        Task<HttpResponseMessage> RefreshAsync(string secret) => From(Home).PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = "web-app", ["client_secret"] = secret, ["refresh_token"] = refresh,
        }));

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync("guessed-secret-value")).StatusCode);
        }

        await AssertLimitedAsync(await RefreshAsync("web-secret"));
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    public async Task Requests_that_fail_on_our_side_keep_no_pending_place_and_count_nothing()
    {
        _apps.Broken = true;
        // More of them than there are pending places for one client.
        for (var i = 0; i < 60; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Right(From(Home)));
        }

        _apps.Broken = false;
        Assert.True((await Right(From(Home))).IsSuccessStatusCode);
        await FailAsync(From(Home), 10);
    }

    private async Task<List<Revocation>> AuthenticationsAfterAsync(long sequence)
    {
        await using var command = pg.Migrator.CreateCommand(
            "SELECT action, actor_type, actor_id, target_type, target_id, outcome FROM audit.audit_events WHERE organization_id = @o AND seq > @s AND action = 'client.authentication' ORDER BY seq");
        command.Parameters.AddWithValue("o", OrgA);
        command.Parameters.AddWithValue("s", sequence);
        await using var reader = await command.ExecuteReaderAsync();
        var records = new List<Revocation>();
        while (await reader.ReadAsync())
        {
            records.Add(new Revocation(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5)));
        }

        return records;
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task Each_checked_failure_is_audited_once_without_what_was_presented()
    {
        var before = await LastSequenceAsync();
        Assert.True((await Right(From(Home))).IsSuccessStatusCode);
        await FailAsync(From(Home), 1);
        // A secret typed into the client id field must not be kept either.
        await FailAsync(From(Home), 1, "/connect/introspect", "pasted-secret-as-client-id");

        var known = new Revocation("client.authentication", "anonymous", null, "application", Apps.BotApplication.ToString(), "failure");
        Assert.Equal([known, new Revocation("client.authentication", "anonymous", null, null, null, "failure")], await AuthenticationsAfterAsync(before));

        // What the limit turns away is not recorded, so a flood cannot grow the audit chain without end.
        await FailAsync(From(Home), 9);
        await AssertLimitedAsync(await Wrong(From(Home)));
        Assert.Equal(11, (await AuthenticationsAfterAsync(before)).Count);

        await using var command = pg.Migrator.CreateCommand(
            "SELECT (SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (strpos(payload::text, 'guessed-secret') > 0 OR strpos(payload::text, 'pasted-secret') > 0)) + (SELECT count(*) FROM audit.audit_events e WHERE organization_id = @o AND (strpos(e::text, 'guessed-secret') > 0 OR strpos(e::text, 'pasted-secret') > 0))");
        command.Parameters.AddWithValue("o", OrgA);
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AB-10")]
    public async Task A_failure_that_cannot_be_audited_is_still_counted()
    {
        await WhileFailingAsync(
            "CREATE TRIGGER {name} BEFORE INSERT ON core.outbox_messages FOR EACH ROW WHEN (NEW.organization_id = '{org}' AND NEW.payload ->> 'action' = 'client.authentication') EXECUTE FUNCTION public.{name}()",
            "core.outbox_messages",
            async () =>
            {
                for (var i = 0; i < 10; i++)
                {
                    // The test server hands an unhandled failure to the caller as an exception; a real host answers 500.
                    await Assert.ThrowsAnyAsync<Exception>(() => Wrong(From(Home)));
                }

                await AssertLimitedAsync(await Wrong(From(Home)));
            });
    }
}
