using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;
using Synvro.Modules.UsersCredentials.Api;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The admin invitation resource of module 004 on a real database (FR-USR-001, FR-USR-002, FR-NTF-002; owner decisions in open-questions.md): one resource with POST, DELETE and GET, the
/// <c>user.invite</c> permission, a per-organization lifetime of 1 to 7 days fixed at issue, single-use acceptance, and <c>sendInvitation</c> on user creation.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed partial class InvitationAdminApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private const string Password = "brand-new-password-9876";
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private sealed class Permissions : IPermissionAuthorizer, IStepUpVerifier
    {
        public HashSet<string> Granted { get; } = ["user.read", "user.invite", "user.create"];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(Granted.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>Delegates to the real sender, or fails like a broken queue.</summary>
    private sealed class Flaky(INotificationSender inner) : INotificationSender
    {
        public bool Fail { get; set; }

        public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken) =>
            Fail ? throw new InvalidOperationException("queue unavailable") : inner.EnqueueAsync(request, cancellationToken);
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

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("token=([A-Za-z0-9_\\-]+)")]
    private static partial Regex TokenInLink();

    private readonly Permissions _permissions = new();
    private readonly TestPasswordPolicy _passwords = new();
    private readonly TestBreachedPasswords _breached = new();
    private readonly Capture _channel = new();
    private Flaky _sender = null!;
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        foreach (var (org, slug) in new[] { (OrgA, "ia"), (OrgB, "ib") })
        {
            await ExecAsync("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @slug, 'Inv', 'Active', @h, @i, '{}'::jsonb) ON CONFLICT (id) DO NOTHING", ("id", org), ("slug", slug + org.ToString("N")[^8..]), ("h", slug + ".auth.localhost"), ("i", $"https://{slug}.auth.localhost/"));
        }

        _sender = new Flaky(new NotificationSender(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new byte[16], TimeProvider.System));
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddLogging();
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSynvroPersistence(pg.AppConnectionString);
                s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
                s.AddSingleton<IPermissionAuthorizer>(_permissions);
                s.AddSingleton<IStepUpVerifier>(_permissions);
                s.AddSingleton<ICurrentActor, Admin>();
                s.AddSingleton<IClock, UtcClock>();
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                s.AddSingleton<INotificationSender>(_sender);
                s.AddSingleton<IOrganizationInvitationPolicy>(new PostgresOrganizationInvitationPolicy(pg.App));
                s.AddSingleton<IOrganizationPasswordPolicy>(_passwords);
                s.AddSingleton<Synvro.Modules.UsersCredentials.Application.IBreachedPasswords>(_breached);
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (http, next) =>
                {
                    var (org, slug) = http.Request.Host.Host switch { "ia.auth.localhost" => (OrgA, "ia"), "ib.auth.localhost" => (OrgB, "ib"), _ => (Guid.Empty, string.Empty) };
                    if (org == Guid.Empty)
                    {
                        http.Response.StatusCode = 421;
                        return;
                    }

                    http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                    await next(http);
                });
                app.UseRouting();
                app.UseEndpoints(e => { e.MapUsersApi(); e.MapInvitationEndpoints(); });
            })).StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<(Guid Id, string Email)> SeedPendingAsync(Guid org)
    {
        var id = Guid.CreateVersion7();
        var email = $"inv-{id:N}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES (@id, @org, @u, 'Pending', 'Inv', 'en')", ("id", id), ("org", org), ("u", "inv-" + id.ToString("N")[^10..]));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@e, @org, @id, @m, @m, true)", ("e", Guid.CreateVersion7()), ("org", org), ("id", id), ("m", email));
        return (id, email);
    }

    private static string Url(Guid org, Guid user) => $"/admin/v1/organizations/{org}/users/{user}/invitation";

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static string Host(Guid org) => org == OrgA ? "ia" : "ib";

    /// <summary>Delivers what is queued and returns the token of the newest invitation mail sent to the address.</summary>
    private async Task<string> LatestTokenAsync(Guid org, string email)
    {
        var processor = new DeliveryProcessor(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new TemplateMessageRenderer(new PostgresTemplateRepository(pg.App), new DefaultLocale()), _channel, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeliveryProcessor>.Instance);
        await processor.RunOrganizationAsync(org, 50, default);
        return TokenInLink().Match(_channel.Sent.Last(m => m.Recipient == email).BodyHtml).Groups[1].Value;
    }

    private static async Task<string> AcceptAsync(HttpClient client, string token, string password = Password)
    {
        var page = await client.GetAsync(new Uri("/auth/accept-invitation?token=" + token, UriKind.Relative));
        var csrf = CsrfField().Match(await page.Content.ReadAsStringAsync()).Groups[1].Value;
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth/accept-invitation") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["token"] = token, ["password"] = password, ["confirm"] = password }) };
        request.Headers.Add("Cookie", page.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
        return await (await client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    public async Task Accepting_an_invitation_refuses_the_organizations_name_without_spending_the_link()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        var token = await LatestTokenAsync(OrgA, email);
        _passwords.Names = ["acme-bank"];

        var refused = await AcceptAsync(a, token, "welcome-to-acme-bank-1");
        var accepted = await AcceptAsync(a, token, "another-password-1234");

        Assert.Contains("name of your organization", refused, StringComparison.Ordinal);
        Assert.Contains("Account ready", accepted, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    public async Task Accepting_an_invitation_applies_the_organizations_minimum_length_without_spending_the_link()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        var token = await LatestTokenAsync(OrgA, email);
        _passwords.Minimum = 30;

        var form = await (await a.GetAsync(new Uri("/auth/accept-invitation?token=" + token, UriKind.Relative))).Content.ReadAsStringAsync();
        var refused = await AcceptAsync(a, token, "another-password-1234");
        var accepted = await AcceptAsync(a, token, "another-password-1234-and-longer");

        Assert.Contains("at least 30 characters", form, StringComparison.Ordinal);
        Assert.Contains("minlength=\"30\"", form, StringComparison.Ordinal);
        Assert.Contains("must have at least 30 characters", refused, StringComparison.Ordinal);
        Assert.Contains("Account ready", accepted, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    [Trait("AS", "AS-USR-31")]
    public async Task Accepting_an_invitation_refuses_a_breached_password_and_one_it_cannot_check_without_spending_the_link()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        var token = await LatestTokenAsync(OrgA, email);
        _breached.Listed.Add("another-password-1234");

        var listed = await AcceptAsync(a, token, "another-password-1234");
        _breached.Unavailable = true;
        var unchecked_ = await AcceptAsync(a, token, "another-password-5678");
        _breached.Unavailable = false;
        var accepted = await AcceptAsync(a, token, "another-password-5678");

        Assert.Contains("data breaches", listed, StringComparison.Ordinal);
        Assert.Contains("could not be checked", unchecked_, StringComparison.Ordinal);
        Assert.Contains("Account ready", accepted, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task Inviting_needs_user_invite_and_reading_the_status_needs_user_read()
    {
        var a = Client("ia");
        var (user, _) = await SeedPendingAsync(OrgA);
        _permissions.Granted.Clear();
        _permissions.Granted.Add("user.create"); // creating users does not imply inviting them
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.DeleteAsync(Url(OrgA, user))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync(Url(OrgA, user))).StatusCode);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users.invitation_tokens WHERE user_id = @u", ("u", user)));

        _permissions.Granted.Add("user.invite");
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync(Url(OrgA, user))).StatusCode); // user.read is separate
        _permissions.Granted.Add("user.read");
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync(Url(OrgA, user))).StatusCode);
        _permissions.Granted.Add("user.read");
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task An_invitation_is_sent_resent_replaced_and_accepted_once_and_the_status_follows_it()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Url(OrgA, user))).StatusCode); // never invited

        var sent = await JsonAsync(await a.PostAsync(Url(OrgA, user), null));
        Assert.Equal("pending", sent.GetProperty("status").GetString());
        Assert.True(sent.GetProperty("notificationQueued").GetBoolean());
        Assert.DoesNotContain("token", sent.ToString(), StringComparison.OrdinalIgnoreCase);
        var first = await LatestTokenAsync(OrgA, email);

        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync(Url(OrgA, user), null)).StatusCode);
        var second = await LatestTokenAsync(OrgA, email);
        Assert.NotEqual(first, second);
        Assert.Contains("invalid or has expired", await AcceptAsync(a, first), StringComparison.Ordinal); // the resend invalidated the first link
        var status = await JsonAsync(await a.GetAsync(Url(OrgA, user)));
        Assert.Equal("pending", status.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("notificationQueued").ValueKind); // delivery is the notification's own status, not part of this resource

        Assert.Contains("Account ready", await AcceptAsync(a, second), StringComparison.Ordinal);
        Assert.Contains("invalid or has expired", await AcceptAsync(a, second, "another-password-1234"), StringComparison.Ordinal); // single use
        Assert.Equal("accepted", (await JsonAsync(await a.GetAsync(Url(OrgA, user)))).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsync(Url(OrgA, user), null)).StatusCode); // an Active user is not invitable
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task Revoking_is_idempotent_and_an_expired_invitation_cannot_be_accepted_but_can_be_sent_again()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync(Url(OrgA, user))).StatusCode); // never invited

        await a.PostAsync(Url(OrgA, user), null);
        var revoked = await LatestTokenAsync(OrgA, email);
        Assert.Equal("revoked", (await JsonAsync(await a.DeleteAsync(Url(OrgA, user)))).GetProperty("status").GetString());
        Assert.Equal("revoked", (await JsonAsync(await a.DeleteAsync(Url(OrgA, user)))).GetProperty("status").GetString()); // again: same answer
        Assert.Contains("invalid or has expired", await AcceptAsync(a, revoked), StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'user.invitation.revoke' AND payload->'target'->>'Id' = @u", ("o", OrgA), ("u", user.ToString())));

        await a.PostAsync(Url(OrgA, user), null);
        var token = await LatestTokenAsync(OrgA, email);
        await ExecAsync("UPDATE users.invitation_tokens SET expires_at = now() - interval '1 minute' WHERE user_id = @u AND revoked_at IS NULL", ("u", user));
        Assert.Equal("expired", (await JsonAsync(await a.GetAsync(Url(OrgA, user)))).GetProperty("status").GetString());
        Assert.Contains("invalid or has expired", await AcceptAsync(a, token), StringComparison.Ordinal);

        Assert.Equal("pending", (await JsonAsync(await a.PostAsync(Url(OrgA, user), null))).GetProperty("status").GetString()); // sent again
        Assert.Contains("Account ready", await AcceptAsync(a, await LatestTokenAsync(OrgA, email)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task Changing_the_users_address_kills_the_invitation_and_a_new_one_is_needed()
    {
        var a = Client("ia");
        var (user, email) = await SeedPendingAsync(OrgA);
        await a.PostAsync(Url(OrgA, user), null);
        var token = await LatestTokenAsync(OrgA, email);

        await ExecAsync("UPDATE users.user_emails SET email = @n, email_normalized = @n WHERE user_id = @u", ("n", $"changed-{user:N}@mail.example"), ("u", user));
        Assert.Contains("invalid or has expired", await AcceptAsync(a, token), StringComparison.Ordinal);
        Assert.Equal("revoked", (await JsonAsync(await a.GetAsync(Url(OrgA, user)))).GetProperty("status").GetString());
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users.user_emails WHERE user_id = @u AND verified_at IS NOT NULL", ("u", user)));

        var again = await JsonAsync(await a.PostAsync(Url(OrgA, user), null));
        Assert.Equal("pending", again.GetProperty("status").GetString());
        Assert.Contains("Account ready", await AcceptAsync(a, await LatestTokenAsync(OrgA, $"changed-{user:N}@mail.example")), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-RLM-14")]
    public async Task One_organization_cannot_invite_read_or_revoke_in_another()
    {
        var (user, email) = await SeedPendingAsync(OrgA);
        var b = Client("ib");
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(Url(OrgA, user), null)).StatusCode); // another organization's id in the route
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(Url(OrgB, user), null)).StatusCode); // own id, but the user is not theirs
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgB, user))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(Url(OrgB, user))).StatusCode);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users.invitation_tokens WHERE user_id = @u", ("u", user)));

        await Client("ia").PostAsync(Url(OrgA, user), null);
        var token = await LatestTokenAsync(OrgA, email);
        Assert.Contains("invalid or has expired", await AcceptAsync(b, token), StringComparison.Ordinal); // a link from A on B's host
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    public async Task The_same_idempotency_key_sends_one_invitation_and_a_different_request_with_it_is_refused()
    {
        var a = Client("ia");
        var (user, _) = await SeedPendingAsync(OrgA);
        var (other, _) = await SeedPendingAsync(OrgA);
        var key = Guid.NewGuid().ToString();
        async Task<HttpResponseMessage> Send(Guid u)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Url(OrgA, u));
            request.Headers.Add("Idempotency-Key", key);
            return await a.SendAsync(request);
        }

        var one = await JsonAsync(await Send(user));
        var two = await JsonAsync(await Send(user));
        Assert.Equal(one.ToString(), two.ToString());
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM users.invitation_tokens WHERE user_id = @u", ("u", user)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(other)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task Creating_a_user_with_send_invitation_keeps_the_user_when_the_mail_cannot_be_queued_and_says_so()
    {
        var a = Client("ia");
        var name = Guid.CreateVersion7().ToString("N")[..10];

        var ok = await a.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/users", new { username = "ok" + name, email = $"ok-{name}@mail.example", sendInvitation = true });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var body = await JsonAsync(ok);
        Assert.Equal("pending", body.GetProperty("invitation").GetProperty("status").GetString());
        Assert.True(body.GetProperty("invitation").GetProperty("notificationQueued").GetBoolean());

        _sender.Fail = true;
        var failed = await a.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/users", new { username = "ko" + name, email = $"ko-{name}@mail.example", sendInvitation = true });
        Assert.Equal(HttpStatusCode.Created, failed.StatusCode); // the user was not rolled back
        var failedBody = await JsonAsync(failed);
        Assert.False(failedBody.GetProperty("invitation").GetProperty("notificationQueued").GetBoolean()); // queued is reported honestly, and is never "delivered"
        Assert.Equal("pending", failedBody.GetProperty("invitation").GetProperty("status").GetString());
        var id = failedBody.GetProperty("id").GetGuid();
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM users.users WHERE id = @u", ("u", id)));

        _sender.Fail = false;
        Assert.True((await JsonAsync(await a.PostAsync(Url(OrgA, id), null))).GetProperty("notificationQueued").GetBoolean()); // retry through the resource

        // Without user.invite the user is still created and the answer names the refusal.
        _permissions.Granted.Remove("user.invite");
        var noPermission = await JsonAsync(await a.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/users", new { username = "np" + name, email = $"np-{name}@mail.example", sendInvitation = true }));
        Assert.Equal("authz.denied", noPermission.GetProperty("invitation").GetProperty("error").GetString());
        _permissions.Granted.Add("user.invite");

        // A user created active, with a password, cannot be invited: reported, not hidden.
        var active = await JsonAsync(await a.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/users", new { username = "ac" + name, email = $"ac-{name}@mail.example", initialPassword = Password, sendInvitation = true }));
        Assert.Equal("invitation.not_invitable", active.GetProperty("invitation").GetProperty("error").GetString());
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task The_lifetime_is_the_organizations_choice_from_one_to_seven_days_and_fixed_when_issued()
    {
        var b = Client("ib");
        var (first, _) = await SeedPendingAsync(OrgB);
        var (second, _) = await SeedPendingAsync(OrgB);
        var (third, _) = await SeedPendingAsync(OrgB);

        async Task<double> DaysAsync(Guid user)
        {
            var json = await JsonAsync(await b.PostAsync(Url(OrgB, user), null));
            return (json.GetProperty("expiresAt").GetDateTimeOffset() - json.GetProperty("issuedAt").GetDateTimeOffset()).TotalDays;
        }

        Assert.Equal(7, Math.Round(await DaysAsync(first)));                                    // default
        await ExecAsync("UPDATE organizations.organizations SET settings_jsonb = '{\"registration\":{\"invitationLifetimeDays\":2}}' WHERE id = @o", ("o", OrgB));
        Assert.Equal(2, Math.Round(await DaysAsync(second)));                                   // the organization's choice
        Assert.Equal(7, Math.Round((await JsonAsync(await b.GetAsync(Url(OrgB, first)))).GetProperty("expiresAt").GetDateTimeOffset().Subtract((await JsonAsync(await b.GetAsync(Url(OrgB, first)))).GetProperty("issuedAt").GetDateTimeOffset()).TotalDays)); // the earlier one is untouched
        await ExecAsync("UPDATE organizations.organizations SET settings_jsonb = '{\"registration\":{\"invitationLifetimeDays\":30}}' WHERE id = @o", ("o", OrgB));
        Assert.Equal(7, Math.Round(await DaysAsync(third)));                                    // never longer than 7, even from bad stored data
        await ExecAsync("UPDATE organizations.organizations SET settings_jsonb = '{}' WHERE id = @o", ("o", OrgB));
    }
}
