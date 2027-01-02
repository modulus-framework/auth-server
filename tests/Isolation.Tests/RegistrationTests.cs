using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Self-registration (FR-USR-002, FR-AUT-005, AS-USR-03/04/05/21/22): the pages, the real service and PostgreSQL store, the delivery worker with the real system template, and the real password
/// login. The mail channel is a capturing fake; delivery through SMTP is covered by the Compose check.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed partial class RegistrationTests(PostgresFixture pg)
{
    private const string Password = "a-long-chosen-password-42";
    private static readonly Pbkdf2PasswordHasher Hasher = new(new Pbkdf2Options(1000));
    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)(i + 3)).ToArray());

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("token=([A-Za-z0-9_\\-]+)")]
    private static partial Regex TokenInLink();

    private sealed class Policy : IOrganizationRegistrationPolicy
    {
        public bool Enabled { get; set; } = true;

        public bool Approval { get; set; }

        public Task<bool> RequiresApprovalAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Approval);

        public Task<bool> SelfRegistrationAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Enabled);
    }

    private sealed class Capture : INotificationChannel
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.FromResult(ChannelResult.Success);
        }
    }

    private sealed class DefaultLocale : IOrganizationDefaultLocale
    {
        public Task<string?> GetAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    /// <summary>One organization's pages, with its own policy, clock and mailbox.</summary>
    private sealed class Site(IHost host, PostgresFixture pg, Guid organization, Policy policy, TestPasswordPolicy passwords, TestBreachedPasswords breached, Clock clock, Capture mail) : IDisposable
    {
        public TestPasswordPolicy Passwords => passwords;

        public TestBreachedPasswords Breached => breached;

        public Guid Organization => organization;

        public Policy Policy => policy;

        public Clock Clock => clock;

        public Capture Mail => mail;

        private readonly HttpClient _client = host.GetTestClient();

        public void Dispose()
        {
            _client.Dispose();
            host.Dispose();
        }

        public async Task<(HttpStatusCode Status, string Body, string Csrf, string Cookie)> GetAsync(string url)
        {
            var response = await _client.GetAsync(new Uri(url, UriKind.Relative));
            var html = await response.Content.ReadAsStringAsync();
            var cookie = response.Headers.TryGetValues("Set-Cookie", out var set) ? set.First().Split(';')[0] : string.Empty;
            return (response.StatusCode, html, CsrfField().Match(html).Groups[1].Value, cookie);
        }

        public async Task<(HttpStatusCode Status, string Body)> PostAsync(string url, string cookie, Dictionary<string, string> form)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("X-Correlation-Id", "corr-registration-0001");
            var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        /// <summary>Submits the registration form and lets the background work and the delivery worker finish. Returns the answer page.</summary>
        public async Task<(HttpStatusCode Status, string Body)> RegisterAsync(string email, string name = "Ada")
        {
            var page = await GetAsync("/auth/register");
            var before = await ActivityAsync();
            var answer = await PostAsync("/auth/register", page.Cookie, new() { ["csrf"] = page.Csrf, ["email"] = email, ["display_name"] = name });
            // The work runs after the answer: wait for it, or long enough to see that there was none.
            for (var i = 0; i < 40 && await ActivityAsync() == before; i++)
            {
                await Task.Delay(50);
            }

            await new DeliveryProcessor(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new TemplateMessageRenderer(new PostgresTemplateRepository(pg.App), new DefaultLocale()), mail, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeliveryProcessor>.Instance)
                .RunOrganizationAsync(organization, 20, default);
            return answer;
        }

        private async Task<string> ActivityAsync() => await ScalarAsync(pg, "SELECT (SELECT count(*) FROM notify.deliveries WHERE organization_id = @o)::text", ("o", organization));

        public string LinkToken(int index) => TokenInLink().Match(mail.Sent[index].BodyHtml).Groups[1].Value;

        public async Task<(HttpStatusCode Status, string Body)> ConfirmAsync(string token, string password)
        {
            var page = await GetAsync("/auth/verify-email?token=" + token);
            return await PostAsync("/auth/verify-email", page.Cookie, new() { ["csrf"] = page.Csrf, ["token"] = token, ["password"] = password, ["confirm"] = password });
        }

        public Task<Synvro.BuildingBlocks.Domain.Result<AuthenticatedUser>> SignInAsync(string email, string password) =>
            new PasswordAuthenticator(new PostgresLoginStore(pg.App), Hasher, TimeProvider.System).AuthenticateAsync(organization, email, password, null, default);

        public Task<string> UsersAsync(string email) =>
            ScalarAsync(pg, "SELECT coalesce(string_agg(u.status || ':' || coalesce(u.display_name, '') || ':' || (e.verified_at IS NOT NULL)::text, ',' ORDER BY u.id), '') FROM users.users u JOIN users.user_emails e ON e.user_id = u.id WHERE u.organization_id = @o AND e.email_normalized = @m", ("o", organization), ("m", email.ToLowerInvariant()));
    }

    private static async Task<string> ScalarAsync(PostgresFixture pg, string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private async Task<Site> StartAsync()
    {
        var organization = Guid.CreateVersion7();
        var (policy, passwords, clock, mail) = (new Policy(), new TestPasswordPolicy(), new Clock(), new Capture());
        var breached = new TestBreachedPasswords();
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                s.AddAuthPageRateLimit(1000, burstPermits: 1000);
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<INotificationSender>(new NotificationSender(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new byte[16], TimeProvider.System));
                s.AddSingleton<IRegistrationStore>(new PostgresRegistrationStore(pg.App));
                s.AddSingleton<IOrganizationRegistrationPolicy>(policy);
                s.AddSingleton<IOrganizationPasswordPolicy>(passwords);
                s.AddSingleton<IBreachedPasswords>(breached);
                s.AddScoped<NewPasswordPolicy>();
                s.AddSingleton<IPasswordHasher>(Hasher);
                s.AddSingleton<TimeProvider>(clock);
                s.AddScoped<IRegistrationPort, RegistrationService>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "t", new Uri("https://t.auth.localhost/")));
                    await next();
                });
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(e => e.MapRegistrationEndpoints());
            })).StartAsync();
        return new Site(host, pg, organization, policy, passwords, breached, clock, mail);
    }

    private static string NewEmail() => $"Visitor-{Guid.NewGuid():N}@Mail.Example";

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-03")]
    public async Task With_approval_required_a_confirmed_registration_stays_pending_and_is_not_taken_over()
    {
        using var site = await StartAsync();
        site.Policy.Approval = true;
        var email = NewEmail();
        await site.RegisterAsync(email);

        var done = await site.ConfirmAsync(site.LinkToken(0), Password);
        var mails = site.Mail.Sent.Count;
        await site.RegisterAsync(email); // a second request for the same address changes nothing

        Assert.Contains("once an administrator has approved", done.Body, StringComparison.Ordinal);
        Assert.StartsWith("Pending", await site.UsersAsync(email), StringComparison.Ordinal);
        Assert.Equal(mails, site.Mail.Sent.Count);
        // Told by the Worker, from an event written with the confirmation (the id only).
        Assert.Equal("1", await ScalarAsync(pg, "SELECT count(*)::text FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.registration_waiting'", ("o", site.Organization)));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-34")]
    public async Task Confirming_a_registration_refuses_the_organizations_name_without_spending_the_link()
    {
        using var site = await StartAsync();
        site.Passwords.Names = ["acme-bank"];
        var email = NewEmail();
        await site.RegisterAsync(email);
        var token = site.LinkToken(0);

        var refused = await site.ConfirmAsync(token, "welcome-to-Acme-Bank-1");
        var stillPending = await site.UsersAsync(email);
        await site.ConfirmAsync(token, Password);

        Assert.Contains("name of your organization", refused.Body, StringComparison.Ordinal);
        Assert.StartsWith("Pending", stillPending, StringComparison.Ordinal);
        Assert.StartsWith("Active", await site.UsersAsync(email), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-23")]
    public async Task Confirming_a_registration_applies_and_states_the_organizations_minimum_length()
    {
        using var site = await StartAsync();
        site.Passwords.Minimum = 30;
        var email = NewEmail();
        await site.RegisterAsync(email);
        var token = site.LinkToken(0);

        var form = await site.GetAsync("/auth/verify-email?token=" + token);
        var refused = await site.ConfirmAsync(token, Password); // 26 characters
        var stillPending = await site.UsersAsync(email);
        await site.ConfirmAsync(token, Password + "-and-longer");

        Assert.Contains("at least 30 characters", form.Body, StringComparison.Ordinal);
        Assert.Contains("minlength=\"30\"", form.Body, StringComparison.Ordinal);
        Assert.Contains("must have at least 30 characters", refused.Body, StringComparison.Ordinal);
        Assert.Contains("minlength=\"30\"", refused.Body, StringComparison.Ordinal);
        Assert.StartsWith("Pending", stillPending, StringComparison.Ordinal);
        Assert.StartsWith("Active", await site.UsersAsync(email), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-30")]
    [Trait("AS", "AS-USR-31")]
    public async Task Confirming_a_registration_refuses_a_breached_password_and_one_it_cannot_check_without_spending_the_link()
    {
        using var site = await StartAsync();
        var email = NewEmail();
        await site.RegisterAsync(email);
        var token = site.LinkToken(0);
        site.Breached.Listed.Add(Password);

        var listed = await site.ConfirmAsync(token, Password);
        site.Breached.Unavailable = true;
        var unchecked_ = await site.ConfirmAsync(token, Password + "-other");
        var stillPending = await site.UsersAsync(email);
        site.Breached.Unavailable = false;
        await site.ConfirmAsync(token, Password + "-other");

        Assert.Contains("data breaches", listed.Body, StringComparison.Ordinal);
        Assert.Contains("could not be checked", unchecked_.Body, StringComparison.Ordinal);
        Assert.StartsWith("Pending", stillPending, StringComparison.Ordinal);
        Assert.StartsWith("Active", await site.UsersAsync(email), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("FR", "FR-AUT-005")]
    [Trait("AS", "AS-USR-03")]
    public async Task A_visitor_registers_confirms_the_address_chooses_a_password_and_can_sign_in()
    {
        using var site = await StartAsync();
        var email = NewEmail();
        var form = await site.GetAsync("/auth/register");
        Assert.Equal(HttpStatusCode.OK, form.Status);
        Assert.DoesNotContain("type=\"password\"", form.Body, StringComparison.Ordinal); // no password before the address is proven

        var answer = await site.RegisterAsync(email, "Ada Lovelace");

        Assert.Contains(RegistrationEndpoints.Accepted, answer.Body, StringComparison.Ordinal);
        Assert.Equal("Pending:Ada Lovelace:false", await site.UsersAsync(email));
        var mail = Assert.Single(site.Mail.Sent);
        Assert.Equal(email, mail.Recipient);
        Assert.Contains("https://t.auth.localhost/auth/verify-email?token=", mail.BodyText, StringComparison.Ordinal);
        var token = site.LinkToken(0);
        // Nothing a stranger typed reaches a mailbox: the form must not be a way to send text of one's choice to any address.
        Assert.DoesNotContain("Lovelace", mail.Subject + mail.BodyHtml + mail.BodyText, StringComparison.Ordinal);
        Assert.True((await site.SignInAsync(email, Password)).IsFailure);

        // Opening the link changes nothing (mail scanners do); a weak password keeps the link; mismatching ones too.
        Assert.Contains("type=\"password\"", (await site.GetAsync("/auth/verify-email?token=" + token)).Body, StringComparison.Ordinal);
        Assert.Contains("class=\"error\"", (await site.ConfirmAsync(token, "short")).Body, StringComparison.Ordinal);
        Assert.Equal("Pending:Ada Lovelace:false", await site.UsersAsync(email));

        Assert.Contains("Account ready", (await site.ConfirmAsync(token, Password)).Body, StringComparison.Ordinal);

        Assert.Equal("Active:Ada Lovelace:true", await site.UsersAsync(email));
        var signedIn = await site.SignInAsync(email.ToLowerInvariant(), Password);
        Assert.True(signedIn.IsSuccess);
        Assert.Equal(email.ToLowerInvariant(), signedIn.Value.Username);
        Assert.Equal("user.register,user.register.verify", await ScalarAsync(pg, "SELECT string_agg(payload->>'action', ',' ORDER BY created_at, id) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' LIKE 'user.register%'", ("o", site.Organization)));
        // The audit records carry the id of the request that caused them, also for the work done after the answer (FR-FND-004).
        Assert.Equal("corr-registration-0001", await ScalarAsync(pg, "SELECT string_agg(DISTINCT correlation_id, ',') FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' LIKE 'user.register%'", ("o", site.Organization)));
        // Both name the account they are about (FR-AUD-001).
        Assert.Equal("2", await ScalarAsync(pg, "SELECT count(*)::text FROM audit.audit_events WHERE organization_id = @o AND action LIKE 'user.register%' AND target_type = 'user' AND target_id = actor_id::text", ("o", site.Organization)));
        var leaked = "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (position(@t in payload::text) > 0 OR position(@p in payload::text) > 0 OR position(lower(@m) in lower(payload::text)) > 0)";
        Assert.Equal("0", await ScalarAsync(pg, leaked, ("o", site.Organization), ("t", token), ("p", Password), ("m", email)));
        Assert.Equal("0", await ScalarAsync(pg, "SELECT count(*) FROM users.registration_tokens WHERE organization_id = @o AND position(@t in encode(token_hash, 'escape')) > 0", ("o", site.Organization), ("t", token)));
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-04")]
    public async Task A_used_expired_or_unknown_link_gives_one_answer_and_changes_nothing()
    {
        using var site = await StartAsync();
        var (used, expired) = (NewEmail(), NewEmail());
        await site.RegisterAsync(used);
        await site.ConfirmAsync(site.LinkToken(0), Password);
        await site.RegisterAsync(expired);
        var oldToken = site.LinkToken(1);

        var again = await site.ConfirmAsync(site.LinkToken(0), "another-password-987654");
        var unknown = await site.ConfirmAsync("no-such-token", Password);
        site.Clock.Ahead = TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1);
        var late = await site.ConfirmAsync(oldToken, Password);

        foreach (var answer in new[] { again, unknown, late })
        {
            Assert.Contains(RegistrationEndpoints.InvalidLink, answer.Body, StringComparison.Ordinal);
        }

        Assert.Equal("Pending:Ada:false", await site.UsersAsync(expired));
        Assert.True((await site.SignInAsync(used, Password)).IsSuccess);
        Assert.True((await site.SignInAsync(used, "another-password-987654")).IsFailure);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-22")]
    [Trait("AS", "AB-09")]
    public async Task Every_address_gets_the_same_answer_and_only_a_new_or_unfinished_registration_gets_mail()
    {
        using var site = await StartAsync();
        var (member, invited, fresh) = (NewEmail(), NewEmail(), NewEmail());
        await site.RegisterAsync(member, "Real Member");
        await site.ConfirmAsync(site.LinkToken(0), Password);
        var admin = Guid.CreateVersion7();
        await ScalarAsync(pg, "INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @o, 'invited-by-admin', 'Pending', 'Invited') RETURNING 1", ("id", admin), ("o", site.Organization));
        await ScalarAsync(pg, "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@e, @o, @id, @m, @m, true) RETURNING 1", ("e", Guid.CreateVersion7()), ("o", site.Organization), ("id", admin), ("m", invited.ToLowerInvariant()));
        site.Mail.Sent.Clear();

        var forFresh = await site.RegisterAsync(fresh);
        var forMember = await site.RegisterAsync(member.ToUpperInvariant(), "Impostor");
        var forInvited = await site.RegisterAsync(invited, "Impostor");

        foreach (var answer in new[] { forFresh, forMember, forInvited })
        {
            Assert.Equal(HttpStatusCode.OK, answer.Status);
        }

        // The same bytes apart from the page's one-time nonce.
        static string Plain(string body) => Regex.Replace(body, "nonce=\"[^\"]+\"", "nonce=\"\"");
        Assert.Equal(Plain(forFresh.Body), Plain(forMember.Body));
        Assert.Equal(Plain(forFresh.Body), Plain(forInvited.Body));
        Assert.Equal(fresh, Assert.Single(site.Mail.Sent).Recipient);
        Assert.Equal("Active:Real Member:true", await site.UsersAsync(member));
        Assert.Equal("Pending:Invited:false", await site.UsersAsync(invited));
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-22")]
    public async Task Registering_again_replaces_the_link_and_only_three_mails_go_out_in_an_hour()
    {
        using var site = await StartAsync();
        var email = NewEmail();
        await site.RegisterAsync(email, "First");
        await site.RegisterAsync(email, "Second");
        await site.RegisterAsync(email, "Third");
        await site.RegisterAsync(email, "Fourth");

        Assert.Equal(3, site.Mail.Sent.Count);
        Assert.Equal("Pending:Third:false", await site.UsersAsync(email)); // one user, the refused fourth changed nothing
        Assert.Contains(RegistrationEndpoints.InvalidLink, (await site.ConfirmAsync(site.LinkToken(0), Password)).Body, StringComparison.Ordinal);
        Assert.Contains(RegistrationEndpoints.InvalidLink, (await site.ConfirmAsync(site.LinkToken(1), Password)).Body, StringComparison.Ordinal);
        Assert.Contains("Account ready", (await site.ConfirmAsync(site.LinkToken(2), Password)).Body, StringComparison.Ordinal);

        site.Clock.Ahead = TimeSpan.FromMinutes(61);
        var other = NewEmail();
        await site.RegisterAsync(other);
        Assert.Equal(4, site.Mail.Sent.Count);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-21")]
    public async Task With_registration_off_there_are_no_pages_and_a_link_already_sent_no_longer_works()
    {
        using var site = await StartAsync();
        var email = NewEmail();
        await site.RegisterAsync(email);
        var token = site.LinkToken(0);
        var open = await site.GetAsync("/auth/register");

        site.Policy.Enabled = false;

        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync("/auth/register")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync("/auth/verify-email?token=" + token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await site.PostAsync("/auth/register", open.Cookie, new() { ["csrf"] = open.Csrf, ["email"] = NewEmail() })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await site.PostAsync("/auth/verify-email", open.Cookie, new() { ["csrf"] = open.Csrf, ["token"] = token, ["password"] = Password, ["confirm"] = Password })).Status);
        Assert.Equal("Pending:Ada:false", await site.UsersAsync(email));
        Assert.Single(site.Mail.Sent);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-05")]
    public async Task The_same_address_registers_in_two_organizations_and_a_link_works_only_in_its_own()
    {
        using var a = await StartAsync();
        using var b = await StartAsync();
        var email = NewEmail();
        await a.RegisterAsync(email);
        await b.RegisterAsync(email);

        Assert.Contains(RegistrationEndpoints.InvalidLink, (await b.ConfirmAsync(a.LinkToken(0), Password)).Body, StringComparison.Ordinal);

        Assert.Contains("Account ready", (await a.ConfirmAsync(a.LinkToken(0), Password)).Body, StringComparison.Ordinal);
        Assert.Contains("Account ready", (await b.ConfirmAsync(b.LinkToken(0), Password)).Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    public async Task A_post_without_the_pages_token_or_with_a_malformed_address_creates_nothing()
    {
        using var site = await StartAsync();
        var page = await site.GetAsync("/auth/register");

        var forged = await site.PostAsync("/auth/register", page.Cookie, new() { ["csrf"] = "forged", ["email"] = NewEmail() });
        var malformed = await site.PostAsync("/auth/register", page.Cookie, new() { ["csrf"] = page.Csrf, ["email"] = "not-an-address" });

        Assert.Equal(HttpStatusCode.BadRequest, forged.Status);
        Assert.Contains("class=\"error\"", malformed.Body, StringComparison.Ordinal);
        await Task.Delay(500);
        Assert.Equal("0", await ScalarAsync(pg, "SELECT count(*) FROM users.users WHERE organization_id = @o", ("o", site.Organization)));
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-21")]
    public async Task The_stored_setting_switches_registration_on_and_never_for_the_platform_organization()
    {
        async Task<Guid> SeedAsync(string slug, string registration)
        {
            var id = Guid.CreateVersion7();
            await ScalarAsync(pg, "INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb, created_at, updated_at) VALUES (@id, @s, @s, 'Active', @s || '.auth.localhost', 'https://' || @s || '.auth.localhost/', jsonb_build_object('registration', @r::jsonb), now(), now()) RETURNING 1", ("id", id), ("s", slug), ("r", registration));
            return id;
        }

        var policy = new PostgresOrganizationRegistrationPolicy(pg.App);
        var on = await SeedAsync("reg-on-" + Guid.NewGuid().ToString("N")[..8], """{"selfRegistration": true}""");
        var off = await SeedAsync("reg-off-" + Guid.NewGuid().ToString("N")[..8], """{}""");
        var platform = await ScalarAsync(pg, "SELECT coalesce((SELECT id::text FROM organizations.organizations WHERE slug = 'platform'), '')");
        var platformId = platform.Length > 0 ? Guid.Parse(platform) : await SeedAsync("platform", """{"selfRegistration": true}""");
        await ScalarAsync(pg, """UPDATE organizations.organizations SET settings_jsonb = '{"registration":{"selfRegistration":true}}' WHERE id = @id RETURNING 1""", ("id", platformId));

        Assert.True(await policy.SelfRegistrationAsync(on, default));
        Assert.False(await policy.SelfRegistrationAsync(off, default));
        Assert.False(await policy.SelfRegistrationAsync(platformId, default));
        Assert.False(await policy.SelfRegistrationAsync(Guid.CreateVersion7(), default));
    }
}
