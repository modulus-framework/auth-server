using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Contracts;
using Synvro.Modules.OidcFederation.Domain;
using Synvro.Modules.OidcFederation.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Sign-in with an external provider on the real stack, against a provider that signs real tokens (FR-FED-002, FR-FED-003).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "xunit disposes the class through IAsyncLifetime, and the provider holds only keys in memory.")]
public sealed partial class LoginFlowEndToEndTests
{
    private const string ProviderSecret = "provider secret+/=";

    private readonly FakeProvider _idp = new();

    private void AddFederation(IServiceCollection services)
    {
        services.AddOidcFederationModule(allowPrivateNetworks: false, "secret");
        services.AddSingleton<ISecretResolver>(new Resolver());
        services.AddSingleton<IProviderSecrets, Secrets>();
        services.AddSingleton<IProviderDiscovery>(_idp);
        services.AddSingleton<IPlatformCaller, NotPlatform>();
        services.AddHttpClient(ProviderDiscovery.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _idp);
    }

    private sealed class Resolver : ISecretResolver
    {
        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(ProviderSecret);
    }

    private sealed class Secrets : IProviderSecrets
    {
        public bool Available => true;

        public Task<string> StoreAsync(Guid organizationId, Guid providerId, string secret, CancellationToken cancellationToken) => Task.FromResult($"bao://secret/{providerId:D}#client_secret");

        public Task RemoveAsync(Guid organizationId, Guid providerId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NotPlatform : IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>An identity provider in memory: its discovery answer, its token endpoint and its keys.</summary>
    private sealed class FakeProvider : HttpMessageHandler, IProviderDiscovery
    {
        private RSA _rsa = RSA.Create(2048);
        private string _kid = "k1";
        private readonly Dictionary<string, (string Nonce, string Challenge)> _codes = [];

        public string Subject { get; set; } = "sub-1";

        public string? Email { get; set; } = "ada@idp.example";

        public bool EmailVerified { get; set; } = true;

        /// <summary>Changes the claims of the next tokens; used to make them wrong.</summary>
        public Action<Dictionary<string, object>> Tamper { get; set; } = _ => { };

        public bool SignWithAnotherKey { get; set; }

        public int TokenRequests { get; private set; }

        public HashSet<string> Down { get; } = [];

        /// <summary>Every value of an exchange that must stay out of logs and records: PKCE verifiers, nonces and ID tokens.</summary>
        public List<string> Sensitive { get; } = [];

        public void Rotate() => (_rsa, _kid) = (RSA.Create(2048), _kid + "x");

        public Task<Result<ProviderMetadata>> FetchAsync(string discoveryUrl, CancellationToken cancellationToken)
        {
            var issuer = discoveryUrl.Replace("/.well-known/openid-configuration", string.Empty, StringComparison.Ordinal);
            return Task.FromResult(Result.Success(new ProviderMetadata(issuer, $"{issuer}/authorize", $"{issuer}/token", $"{issuer}/jwks", null, ["code"], ["S256"], ["RS256"], ["client_secret_basic"])));
        }

        /// <summary>What the provider's sign-in page does: remembers what the request asked and returns a code.</summary>
        public string Authorize(Uri request)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.Query);
            var code = Guid.NewGuid().ToString("N");
            _codes[code] = (query["nonce"]!, query["code_challenge"]!);
            return code;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down.Contains(request.RequestUri!.Host))
            {
                throw new HttpRequestException("no answer");
            }

            if (request.RequestUri.AbsolutePath == "/jwks")
            {
                var key = _rsa.ExportParameters(false);
                return Json(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = _kid, n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) } } });
            }

            TokenRequests++;
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            var basic = Encoding.ASCII.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Split(':');
            var verifier = form["code_verifier"]!;
            Sensitive.Add(verifier);
            if (Uri.UnescapeDataString(basic[1]) != ProviderSecret || !_codes.Remove(form["code"]!, out var asked)
                || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != asked.Challenge)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") };
            }

            var claims = new Dictionary<string, object>
            {
                ["iss"] = $"https://{request.RequestUri.Host}", ["aud"] = Uri.UnescapeDataString(basic[0]), ["sub"] = Subject, ["nonce"] = asked.Nonce,
                ["email_verified"] = EmailVerified, ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), ["name"] = "Ada",
            };
            if (Email is not null) { claims["email"] = Email; }
            Tamper(claims);
            var signing = new RsaSecurityKey(SignWithAnotherKey ? RSA.Create(2048) : _rsa) { KeyId = _kid };
            var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(signing, SecurityAlgorithms.RsaSha256));
            Sensitive.AddRange([asked.Nonce, token]);
            return Json(new { id_token = token, access_token = "provider-access-token-canary", token_type = "Bearer" });
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private async Task<string> AddProviderAsync(Guid organization, string policy = "link-existing-after-verified-email", bool enabled = true)
    {
        var alias = "p" + Guid.NewGuid().ToString("N")[..10];
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/")));
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateProviderCommand(
            new ProviderInput(alias, "Example ID", "oidc", $"https://{alias}.idp.example", null, "synvro", ProviderSecret, ["openid", "email", "profile"], enabled, policy), null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return alias;
    }

    [GeneratedRegex("name=\"link\" value=\"([^\"]+)\"")]
    private static partial Regex LinkField();

    private sealed record Return(HttpResponseMessage Response, string Html, Browser Browser, string ClientId, Uri Callback);

    /// <summary>authorize, the login page, out to the provider and back, in one browser.</summary>
    private async Task<Return> ViaProviderAsync(string alias, string organization = "a", string? clientId = null)
    {
        clientId ??= await CreateSpaAsync(organization == "a" ? OrgA : OrgB);
        var browser = new Browser(_host, organization);
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var returnUrl = System.Web.HttpUtility.ParseQueryString(new Uri(new Uri("https://x"), authorize.Headers.Location!.OriginalString).Query)["return_url"]!;
        var start = await browser.GetAsync($"/auth/federation/{alias}/start?return_url={Uri.EscapeDataString(returnUrl)}");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var sent = start.Headers.Location!;
        var callback = new Uri($"/auth/federation/{alias}/callback?code={_idp.Authorize(sent)}&state={Param(sent, "state")}", UriKind.Relative);
        var response = await browser.GetAsync(callback.OriginalString);
        return new Return(response, await response.Content.ReadAsStringAsync(), browser, clientId, callback);
    }

    private Task<string> LinksAsync(Guid userId) => ScalarAsync("SELECT count(*) FROM federation.external_accounts WHERE user_id = @u", ("u", userId));

    private Task<string> SessionMethodsAsync(Guid userId) => ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE user_id = @u ORDER BY created_at DESC LIMIT 1", ("u", userId));

    private static async Task<HttpResponseMessage> SubmitLinkFormAsync(Return back, string username)
    {
        var form = new Dictionary<string, string>
        {
            ["username"] = username, ["password"] = Password, ["csrf"] = CsrfField().Match(back.Html).Groups[1].Value,
            ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(back.Html).Groups[1].Value), ["link"] = LinkField().Match(back.Html).Groups[1].Value,
        };
        return await back.Browser.PostAsync("/auth/login", form);
    }

    private static string NewName() => "fed-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait("FR", "FR-FED-003")]
    [Trait("AS", "AS-FED-04")]
    public async Task An_unknown_provider_account_is_linked_only_after_signing_in_here_and_signs_in_from_then_on()
    {
        var username = NewName();
        var userId = await SeedUserAsync(OrgA, username);
        // The same address, verified here and at the provider: still no link by itself (AB-08).
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@id, @o, @u, @e, @e, true, now())",
            ("id", Guid.CreateVersion7()), ("o", OrgA), ("u", userId), ("e", username + "@idp.example"));
        _idp.Email = username + "@idp.example";
        _idp.Subject = username;
        var alias = await AddProviderAsync(OrgA, "create");
        var login = await new Browser(_host).GetAsync("/auth/login?return_url=%2Fconnect%2Fauthorize");
        Assert.Contains($"/auth/federation/{alias}/start", await login.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var back = await ViaProviderAsync(alias);

        Assert.Equal(HttpStatusCode.OK, back.Response.StatusCode);
        Assert.Contains("To connect your Example ID account", back.Html, StringComparison.Ordinal);
        Assert.Null(back.Browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await LinksAsync(userId));

        Assert.Equal(HttpStatusCode.Redirect, (await SubmitLinkFormAsync(back, username)).StatusCode);
        Assert.Equal("1", await LinksAsync(userId));
        Assert.Equal("pwd", await SessionMethodsAsync(userId));

        var again = await ViaProviderAsync(alias);
        Assert.Equal(HttpStatusCode.Redirect, again.Response.StatusCode);
        Assert.StartsWith("/connect/authorize", again.Response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("fed", await SessionMethodsAsync(userId));
        var code = await again.Browser.GetAsync(again.Response.Headers.Location.OriginalString);
        Assert.StartsWith(Redirect, code.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE action = 'federation.account_linked' AND target_id = @u", ("u", userId.ToString())));
    }

    [Theory]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-02")]
    [InlineData("iss")]
    [InlineData("aud")]
    [InlineData("exp")]
    [InlineData("nonce")]
    [InlineData("azp")]
    [InlineData("signature")]
    public async Task A_token_that_does_not_check_out_signs_nobody_in(string wrong)
    {
        var alias = await AddProviderAsync(OrgA, "create");
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        _idp.SignWithAnotherKey = wrong == "signature";
        _idp.Tamper = claims =>
        {
            if (wrong == "exp") { claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(); }
            else if (wrong != "signature") { claims[wrong] = "something-else"; }
        };

        var back = await ViaProviderAsync(alias);

        Assert.Contains("Signing in with that provider did not work", back.Html, StringComparison.Ordinal);
        Assert.Null(back.Browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.user_emails WHERE email_normalized = @e", ("e", _idp.Email)));
    }

    [Fact]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-03")]
    public async Task A_provider_that_replaced_its_key_is_still_accepted()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        Assert.Equal(HttpStatusCode.Redirect, (await ViaProviderAsync(alias)).Response.StatusCode);

        _idp.Rotate();

        Assert.Equal(HttpStatusCode.Redirect, (await ViaProviderAsync(alias)).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-02")]
    public async Task A_return_counts_once_and_only_in_the_browser_and_organization_that_left()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        var clientId = await CreateSpaAsync(OrgA);
        var browser = new Browser(_host);
        var returnUrl = AuthorizeUrl(clientId, Pkce().Challenge);
        var start = await browser.GetAsync($"/auth/federation/{alias}/start?return_url={Uri.EscapeDataString(returnUrl)}");
        var binder = browser.Cookie("__Host-synvro_fed")!;
        var sent = start.Headers.Location!;
        var query = System.Web.HttpUtility.ParseQueryString(sent.Query);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Null(query["prompt"]);
        var fresh = await new Browser(_host).GetAsync($"/auth/federation/{alias}/start?return_url={Uri.EscapeDataString(returnUrl + "&prompt=login")}");
        Assert.Equal("login", System.Web.HttpUtility.ParseQueryString(fresh.Headers.Location!.Query)["prompt"]);
        Assert.Equal($"https://a.auth.localhost/auth/federation/{alias}/callback", query["redirect_uri"]);
        var callback = $"/auth/federation/{alias}/callback?code={_idp.Authorize(sent)}&state={query["state"]}";

        // Another browser, with no cookie or its own, gets nothing and uses nothing up (AB-07).
        Assert.Null((await TryReturnAsync(new Browser(_host), callback)).Session);
        var other = new Browser(_host);
        other.SetCookie("__Host-synvro_fed", "another-browser");
        Assert.Null((await TryReturnAsync(other, callback)).Session);
        var elsewhere = new Browser(_host, "b");
        elsewhere.SetCookie("__Host-synvro_fed", binder);
        Assert.Null((await TryReturnAsync(elsewhere, callback)).Session);
        Assert.Equal(0, _idp.TokenRequests);

        Assert.NotNull((await TryReturnAsync(browser, callback)).Session);
        var replay = new Browser(_host);
        replay.SetCookie("__Host-synvro_fed", binder);
        Assert.Null((await TryReturnAsync(replay, callback)).Session);
        Assert.Equal(1, _idp.TokenRequests);

        static async Task<(string? Session, HttpStatusCode Status)> TryReturnAsync(Browser from, string url)
        {
            var response = await from.GetAsync(url);
            return (from.Cookie("__Host-synvro_session"), response.StatusCode);
        }
    }

    [Fact]
    [Trait("FR", "FR-FED-003")]
    [Trait("AS", "AS-FED-05")]
    public async Task An_account_is_made_only_for_a_verified_address_nobody_has_and_never_when_the_policy_says_deny()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        _idp.EmailVerified = false;
        Assert.Contains("name=\"link\"", (await ViaProviderAsync(alias)).Html, StringComparison.Ordinal);

        _idp.EmailVerified = true;
        Assert.Equal(HttpStatusCode.Redirect, (await ViaProviderAsync(alias)).Response.StatusCode);
        var made = Guid.Parse(await ScalarAsync("SELECT user_id FROM users.user_emails WHERE email_normalized = @e AND verified_at IS NOT NULL", ("e", _idp.Email)));
        Assert.Equal("1", await LinksAsync(made));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.password_credentials WHERE user_id = @u", ("u", made)));

        // Suspended here: the link stays, the sign-in does not.
        await ExecAsync("UPDATE users.users SET status = 'Suspended' WHERE id = @u", ("u", made));
        var refused = await ViaProviderAsync(alias);
        Assert.Contains("did not work", refused.Html, StringComparison.Ordinal);
        Assert.Null(refused.Browser.Cookie("__Host-synvro_session"));

        var closed = await AddProviderAsync(OrgA, "deny");
        _idp.Subject = NewName();
        var denied = await ViaProviderAsync(closed);
        Assert.Contains("did not work", denied.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"link\"", denied.Html, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FED-003")]
    public async Task A_person_with_a_second_step_takes_it_both_to_link_and_to_sign_in_with_the_provider()
    {
        var username = NewName();
        var userId = await SeedUserAsync(OrgA, username);
        _pinAuthenticator.Enrolled.Add(userId);
        _idp.Subject = username;
        var alias = await AddProviderAsync(OrgA);
        var back = await ViaProviderAsync(alias);

        var password = await SubmitLinkFormAsync(back, username);
        var challenge = await password.Content.ReadAsStringAsync();
        // The password alone links nothing.
        Assert.Equal("0", await LinksAsync(userId));
        var second = await back.Browser.PostAsync("/auth/login/mfa", new Dictionary<string, string>
        {
            ["code"] = PinAuthenticator.Pin, ["csrf"] = CsrfField().Match(challenge).Groups[1].Value, ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(challenge).Groups[1].Value),
        });
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Equal("1", await LinksAsync(userId));
        Assert.Equal("pwd,pin,mfa", await SessionMethodsAsync(userId));

        var again = await ViaProviderAsync(alias);
        Assert.Null(again.Browser.Cookie("__Host-synvro_session"));
        Assert.Contains("/auth/login/mfa", again.Html, StringComparison.Ordinal);
        var done = await again.Browser.PostAsync("/auth/login/mfa", new Dictionary<string, string>
        {
            ["code"] = PinAuthenticator.Pin, ["csrf"] = CsrfField().Match(again.Html).Groups[1].Value, ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(again.Html).Groups[1].Value),
        });
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal("fed,pin,mfa", await SessionMethodsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-09")]
    public async Task A_provider_that_does_not_answer_is_said_so_and_the_password_form_stays()
    {
        var alias = await AddProviderAsync(OrgA);
        _idp.Down.Add($"{alias}.idp.example");
        var browser = new Browser(_host);

        var start = await browser.GetAsync($"/auth/federation/{alias}/start?return_url=%2Fconnect%2Fauthorize");

        var html = await start.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Contains("Example ID is not available right now", html, StringComparison.Ordinal);
        Assert.Contains("name=\"password\"", html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_fed"));
    }

    [Fact]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-09")]
    public async Task A_provider_that_stops_answering_after_it_was_used_is_said_so_at_once()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        Assert.Equal(HttpStatusCode.Redirect, (await ViaProviderAsync(alias)).Response.StatusCode);

        // Its keys are still held from the sign-in just made; holding them says nothing about whether it answers now.
        _idp.Down.Add($"{alias}.idp.example");
        var browser = new Browser(_host);
        var start = await browser.GetAsync($"/auth/federation/{alias}/start?return_url=%2Fconnect%2Fauthorize");

        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Contains("Example ID is not available right now", await start.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_fed"));
    }

    private readonly CapturedLogs _logs = new();

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + " " + exception);

        public void Dispose()
        {
        }
    }

    // Constitution IV (security-baseline "Redaction"): what a sign-in with a provider exchanges appears in no log, record or page, whether it succeeds or fails.
    [Fact]
    [Trait("FR", "FR-FED-002")]
    [Trait("AS", "AS-FED-02")]
    public async Task Nothing_secret_of_a_provider_sign_in_reaches_logs_records_or_pages()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        var clientId = await CreateSpaAsync(OrgA);
        List<string> sensitive = [ProviderSecret, Uri.EscapeDataString(ProviderSecret), "provider-access-token-canary", "provider-error-canary",
            Convert.ToBase64String(Encoding.ASCII.GetBytes("synvro:" + Uri.EscapeDataString(ProviderSecret)))];
        List<string> pages = [];

        // Succeeds, then fails on the signature, on the token endpoint and at the provider itself.
        foreach (var outcome in new[] { "success", "signature", "token-endpoint", "error" })
        {
            _idp.Subject = NewName();
            _idp.Email = _idp.Subject + "@idp.example";
            _idp.SignWithAnotherKey = outcome == "signature";
            var browser = new Browser(_host);
            var start = await browser.GetAsync($"/auth/federation/{alias}/start?return_url={Uri.EscapeDataString(AuthorizeUrl(clientId, Pkce().Challenge))}");
            var sent = start.Headers.Location!;
            var code = outcome == "token-endpoint" ? "unknown-code-canary" : _idp.Authorize(sent);
            var answer = outcome == "error" ? "error=access_denied&error_description=provider-error-canary" : $"code={code}";
            sensitive.AddRange([code, Param(sent, "state"), Param(sent, "nonce"), browser.Cookie("__Host-synvro_fed")!]);

            var back = await browser.GetAsync($"/auth/federation/{alias}/callback?{answer}&state={Param(sent, "state")}");

            Assert.Equal(outcome == "success", back.StatusCode == HttpStatusCode.Redirect);
            pages.Add(await back.Content.ReadAsStringAsync());
        }

        sensitive.AddRange(_idp.Sensitive);
        var logs = _logs.Lines.ToArray();
        Assert.Contains(logs, l => l.Contains($"Sign-in with provider {alias} failed", StringComparison.Ordinal)); // the capture does see this module's lines
        foreach (var value in sensitive.Distinct())
        {
            Assert.DoesNotContain(logs, l => l.Contains(value, StringComparison.Ordinal));
            Assert.DoesNotContain(pages, p => p.Contains(value, StringComparison.Ordinal));
            foreach (var table in new[] { "audit.audit_events", "core.outbox_messages", "federation.identity_providers", "federation.external_accounts" })
            {
                Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM {table} x WHERE strpos(x::text, @c) > 0", ("c", value)));
            }
        }
    }

    [Fact]
    [Trait("FR", "FR-FED-001")]
    public async Task A_provider_that_is_switched_off_or_belongs_to_another_organization_cannot_be_used()
    {
        var off = await AddProviderAsync(OrgA, enabled: false);
        var theirs = await AddProviderAsync(OrgB);
        foreach (var alias in new[] { off, theirs, "no-such-provider" })
        {
            var start = await new Browser(_host).GetAsync($"/auth/federation/{alias}/start?return_url=%2Fconnect%2Fauthorize");
            Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await new Browser(_host).GetAsync($"/auth/federation/{off}/start?return_url=https%3A%2F%2Fevil.example")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-FED-004")]
    [Trait("AS", "AS-FED-06")]
    public async Task A_link_is_removed_by_its_owner_or_an_administrator_but_never_the_last_way_to_sign_in()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        var second = await AddProviderAsync(OrgA);
        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        await ViaProviderAsync(alias);
        var userId = Guid.Parse(await ScalarAsync("SELECT user_id FROM users.user_emails WHERE email_normalized = @e", ("e", _idp.Email)));
        var secondId = await ScalarAsync("SELECT id::text FROM federation.identity_providers WHERE organization_id = @o AND alias = @a", ("o", OrgA), ("a", second));
        var firstLink = Guid.Parse(await ScalarAsync("SELECT id::text FROM federation.external_accounts WHERE user_id = @u", ("u", userId)));

        // No password and one link: removing it would lock the person out.
        Assert.Equal((UnlinkOutcome.LastCredential, 1), await UnlinkAsync(OrgA, userId, firstLink));
        Assert.Equal("1", await LinksAsync(userId));

        await ExecAsync("INSERT INTO federation.external_accounts (id, organization_id, user_id, idp_id, subject) VALUES (gen_random_uuid(), @o, @u, @p, 'other')", ("o", OrgA), ("u", userId), ("p", Guid.Parse(secondId)));
        // Another organization, or another person, does not see it.
        Assert.Equal(UnlinkOutcome.NotFound, (await UnlinkAsync(OrgB, userId, firstLink)).Outcome);
        Assert.Equal(UnlinkOutcome.NotFound, (await UnlinkAsync(OrgA, Guid.CreateVersion7(), firstLink)).Outcome);

        Assert.Equal((UnlinkOutcome.Unlinked, 1), await UnlinkAsync(OrgA, userId, firstLink));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE action = 'federation.account_unlinked' AND target_id = @u", ("u", userId.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-FED-004")]
    [Trait("AS", "AS-FED-06")]
    public async Task The_account_portals_token_lists_and_removes_the_persons_own_links_only()
    {
        var username = NewName();
        var userId = await SeedUserAsync(OrgA, username);
        _idp.Subject = username;
        var alias = await AddProviderAsync(OrgA);
        await SubmitLinkFormAsync(await ViaProviderAsync(alias), username);
        var signed = await SignInThroughPortalAsync(username);
        var other = NewName();
        await SeedUserAsync(OrgA, other);
        var theirs = await SignInThroughPortalAsync(other);

        async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path, string? token)
        {
            using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
            using var request = new HttpRequestMessage(method, path);
            if (token is not null) { request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token); }
            var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var list = await SendAsync(HttpMethod.Get, "/account/v1/linked-accounts", signed.AccessToken);
        var link = Assert.Single(JsonDocument.Parse(list.Body).RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/account/v1/linked-accounts", null)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"/account/v1/linked-accounts/{link}", theirs.AccessToken)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/account/v1/linked-accounts/{link}", signed.AccessToken)).Status);
        Assert.Equal("0", await LinksAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-FED-006")]
    [Trait("AS", "AS-FED-05")]
    [Trait("AS", "AS-FED-08")]
    public async Task Only_mapped_claims_are_written_at_creation_and_only_synced_ones_later()
    {
        var alias = await AddProviderAsync(OrgA, "create");
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://x.auth.localhost/")));
            var put = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new PutMappersCommand(alias, [new("department", "department", "sync-on-login"), new("badge", "badge", "import")]));
            Assert.True(put.IsSuccess, put.IsFailure ? put.Error.Code : null);
        }

        _idp.Subject = NewName();
        _idp.Email = _idp.Subject + "@idp.example";
        _idp.Tamper = claims =>
        {
            claims["department"] = "Sales";
            claims["badge"] = 7;
            claims["username"] = "admin";
            claims["roles"] = "organization-owner";
        };
        await ViaProviderAsync(alias);
        var userId = Guid.Parse(await ScalarAsync("SELECT user_id FROM users.user_emails WHERE email_normalized = @e", ("e", _idp.Email)));
        Task<string> AttributesAsync() => ScalarAsync("SELECT attributes_jsonb::text FROM users.users WHERE id = @u", ("u", userId));
        Assert.Equal("""{"badge": 7, "department": "Sales"}""", await AttributesAsync());
        Assert.Equal(_idp.Email, await ScalarAsync("SELECT username FROM users.users WHERE id = @u", ("u", userId)));

        _idp.Tamper = claims =>
        {
            claims["department"] = "Legal";
            claims["badge"] = 8;
        };
        await ViaProviderAsync(alias);
        Assert.Equal("""{"badge": 7, "department": "Legal"}""", await AttributesAsync());
    }

    /// <summary>As the account API does it, in one organization; says how many links are left.</summary>
    private async Task<(UnlinkOutcome Outcome, int Left)> UnlinkAsync(Guid organization, Guid userId, Guid linkId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/")));
        var links = scope.ServiceProvider.GetRequiredService<IAccountLinks>();
        var outcome = await links.UnlinkAsync(organization, userId, linkId, CancellationToken.None);
        return (outcome, (await links.ListAsync(organization, userId, CancellationToken.None)).Count);
    }
}
