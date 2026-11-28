using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The "all together" check for password reset (FR-USR-003, FR-NTF-002, FR-NTF-003, FR-AUT-005): pages, real reset service, queue, delivery worker with the real system templates, and a login with the
/// new password. The channel is a capturing fake: real SMTP delivery is tracked separately (T007) and is not covered here.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public partial class PasswordResetEndToEndTests(PostgresFixture pg)
{
    private const string OldPassword = "old-password-123456";
    private const string NewPassword = "brand-new-password-9876";
    private static readonly Pbkdf2PasswordHasher Hasher = new(new Pbkdf2Options(1000));
    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
    private static readonly byte[] Salt = new byte[16];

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

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("token=([A-Za-z0-9_\\-]+)")]
    private static partial Regex TokenInLink();

    private async Task<IHost> StartAsync(Guid org, Capture channel)
    {
        var store = new PostgresDeliveryStore(pg.App);
        var sealer = new AesGcmPayloadSealer(Ring);
        return await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<INotificationSender>(new NotificationSender(store, sealer, Salt, TimeProvider.System));
                s.AddSingleton<IPasswordResetStore>(new PostgresPasswordResetStore(pg.App));
                s.AddSingleton<IPasswordHasher>(Hasher);
                s.AddSingleton(TimeProvider.System);
                s.AddScoped<IPasswordResetPort, PasswordResetService>();
                s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationPasswordPolicy>(new TestPasswordPolicy());
                s.AddSingleton<IBreachedPasswords>(new TestBreachedPasswords());
                s.AddScoped<NewPasswordPolicy>();
                s.AddSingleton<IInvitationStore>(new PostgresInvitationStore(pg.App));
                s.AddScoped<IInvitationPort, InvitationService>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "t", new Uri("https://t.auth.localhost/")));
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => { e.MapPasswordResetEndpoints(); e.MapInvitationEndpoints(); });
            })).StartAsync();
    }

    private DeliveryProcessor Processor(Capture channel) =>
        new(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new TemplateMessageRenderer(new PostgresTemplateRepository(pg.App), new DefaultLocale()), channel, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeliveryProcessor>.Instance);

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

    private async Task<long> CountAsync(string sql, Guid org)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", org);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<(string Csrf, string Cookie)> GetFormAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, html);
        return (CsrfField().Match(html).Groups[1].Value, response.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
    }

    private static async Task<string> PostAsync(HttpClient client, string url, string cookie, Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Cookie", cookie);
        return await (await client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-USR-06")]
    public async Task A_forgotten_password_is_reset_from_the_emailed_link_and_the_new_password_logs_in()
    {
        var org = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        var email = $"ada-{user:N}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES (@id, @org, @u, 'Active', 'Ada', 'en')", ("id", user), ("org", org), ("u", "ada-" + user.ToString("N")[..8]));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @org, @id, @m, @m, true, now())", ("e", Guid.CreateVersion7()), ("org", org), ("id", user), ("m", email));
        await ExecAsync("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES (@id, @org, @h, 'pbkdf2-sha256')", ("id", user), ("org", org), ("h", Hasher.Hash(OldPassword)));
        var channel = new Capture();
        using var host = await StartAsync(org, channel);
        var client = host.GetTestClient();
        var auth = new PasswordAuthenticator(new PostgresLoginStore(pg.App), Hasher, TimeProvider.System);

        // 1. Ask for a reset on the page.
        var (csrf, cookie) = await GetFormAsync(client, "/auth/forgot-password");
        Assert.Contains(PasswordResetEndpoints.Accepted, await PostAsync(client, "/auth/forgot-password", cookie, new() { ["csrf"] = csrf, ["email"] = email }), StringComparison.Ordinal);
        for (var i = 0; i < 100 && await CountAsync("SELECT count(*) FROM notify.deliveries WHERE organization_id = @o", org) == 0; i++)
        {
            await Task.Delay(50);
        }

        // 2. The worker renders the real template and hands it to the channel.
        var run = await Processor(channel).RunOrganizationAsync(org, 10, default);
        Assert.Equal(1, run.Sent);
        var mail = Assert.Single(channel.Sent);
        Assert.Equal(email, mail.Recipient);
        var token = TokenInLink().Match(mail.BodyHtml).Groups[1].Value;
        Assert.NotEmpty(token);

        // 3. The link opens the reset page; a weak password is refused without burning the link; a good one changes the password.
        (csrf, cookie) = await GetFormAsync(client, "/auth/reset-password?token=" + token);
        Dictionary<string, string> Form(string password) => new() { ["csrf"] = csrf, ["token"] = token, ["password"] = password, ["confirm"] = password };
        Assert.Contains("class=\"error\"", await PostAsync(client, "/auth/reset-password", cookie, Form("short")), StringComparison.Ordinal);
        Assert.Contains("Password changed", await PostAsync(client, "/auth/reset-password", cookie, Form(NewPassword)), StringComparison.Ordinal);

        // 4. Login: the old password is gone, the new one works, and the link cannot be used again.
        Assert.True((await auth.AuthenticateAsync(org, email, OldPassword, null, default)).IsFailure);
        Assert.Equal(user, (await auth.AuthenticateAsync(org, email, NewPassword, null, default)).Value.UserId);
        Assert.Contains("invalid or has expired", await PostAsync(client, "/auth/reset-password", cookie, Form("another-password-1234")), StringComparison.Ordinal);

        // 5. The security notice is queued and delivered too, and no token or password is in the audit trail.
        Assert.Equal(1, (await Processor(channel).RunOrganizationAsync(org, 10, default)).Sent);
        Assert.Equal(2, channel.Sent.Count);
        Assert.DoesNotContain(token, channel.Sent[1].BodyHtml, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (payload::text LIKE '%{token}%' OR payload::text LIKE '%{NewPassword}%')", org));
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-USR-05")]
    public async Task An_invited_user_gets_the_email_sets_a_password_and_is_active_with_a_verified_address()
    {
        var org = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        var admin = Guid.CreateVersion7();
        var email = $"grace-{user:N}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES (@id, @org, @u, 'Pending', 'Grace', 'en')", ("id", user), ("org", org), ("u", "grace-" + user.ToString("N")[..8]));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@e, @org, @id, @m, @m, true)", ("e", Guid.CreateVersion7()), ("org", org), ("id", user), ("m", email));
        var channel = new Capture();
        using var host = await StartAsync(org, channel);
        var client = host.GetTestClient();
        var invitations = host.Services.CreateScope().ServiceProvider.GetRequiredService<IInvitationPort>();
        var auth = new PasswordAuthenticator(new PostgresLoginStore(pg.App), Hasher, TimeProvider.System);
        var baseUri = new Uri("https://t.auth.localhost/");

        // Not invitable: an unknown user, and (below) an Active one.
        Assert.True((await invitations.SendAsync(org, baseUri, Guid.CreateVersion7(), "user", admin, default)).IsFailure);

        // Send, then resend: only the newest link works.
        Assert.True((await invitations.SendAsync(org, baseUri, user, "user", admin, default)).IsSuccess);
        Assert.True((await invitations.SendAsync(org, baseUri, user, "user", admin, default)).IsSuccess);
        Assert.Equal(2, (await Processor(channel).RunOrganizationAsync(org, 10, default)).Sent);
        var first = TokenInLink().Match(channel.Sent[0].BodyHtml).Groups[1].Value;
        var token = TokenInLink().Match(channel.Sent[1].BodyHtml).Groups[1].Value;
        Assert.NotEqual(first, token);
        Assert.All(channel.Sent, m => Assert.Equal(email, m.Recipient));

        var (csrf, cookie) = await GetFormAsync(client, "/auth/accept-invitation?token=" + token);
        Dictionary<string, string> Form(string t, string password) => new() { ["csrf"] = csrf, ["token"] = t, ["password"] = password, ["confirm"] = password };
        Assert.Contains("invalid or has expired", await PostAsync(client, "/auth/accept-invitation", cookie, Form(first, NewPassword)), StringComparison.Ordinal);
        Assert.True((await auth.AuthenticateAsync(org, email, NewPassword, null, default)).IsFailure);

        // A weak password does not burn the link; a good one activates the account and verifies the address.
        Assert.Contains("class=\"error\"", await PostAsync(client, "/auth/accept-invitation", cookie, Form(token, "short")), StringComparison.Ordinal);
        Assert.Contains("Account ready", await PostAsync(client, "/auth/accept-invitation", cookie, Form(token, NewPassword)), StringComparison.Ordinal);
        Assert.Equal(user, (await auth.AuthenticateAsync(org, email, NewPassword, null, default)).Value.UserId);
        Assert.Contains("invalid or has expired", await PostAsync(client, "/auth/accept-invitation", cookie, Form(token, "another-password-1234")), StringComparison.Ordinal);
        Assert.True((await invitations.SendAsync(org, baseUri, user, "user", admin, default)).IsFailure);

        // Audit: send, send, accept, with no token or password anywhere in the outbox.
        Assert.Equal(3, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' LIKE 'user.invitation.%'", org));
        Assert.Equal(0, await CountAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (payload::text LIKE '%{token}%' OR payload::text LIKE '%{NewPassword}%')", org));
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task A_revoked_invitation_and_another_organizations_link_do_nothing()
    {
        var org = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        var email = $"hedy-{user:N}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @org, @u, 'Pending', 'Hedy')", ("id", user), ("org", org), ("u", "hedy-" + user.ToString("N")[..8]));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@e, @org, @id, @m, @m, true)", ("e", Guid.CreateVersion7()), ("org", org), ("id", user), ("m", email));
        var channel = new Capture();
        var other = Guid.CreateVersion7();
        using var host = await StartAsync(org, channel);
        using var otherHost = await StartAsync(other, channel);
        var invitations = host.Services.CreateScope().ServiceProvider.GetRequiredService<IInvitationPort>();
        var baseUri = new Uri("https://t.auth.localhost/");

        Assert.True((await invitations.SendAsync(org, baseUri, user, "user", Guid.CreateVersion7(), default)).IsSuccess);
        await Processor(channel).RunOrganizationAsync(org, 10, default);
        var token = TokenInLink().Match(Assert.Single(channel.Sent).BodyHtml).Groups[1].Value;

        // The same token presented in another organization is just invalid.
        Assert.True((await otherHost.Services.CreateScope().ServiceProvider.GetRequiredService<IInvitationPort>().RedeemAsync(other, token, NewPassword, default)).IsFailure);

        Assert.True((await invitations.RevokeAsync(org, user, "user", Guid.CreateVersion7(), default)).IsSuccess);
        Assert.Equal("revoked", (await invitations.RevokeAsync(org, user, "user", Guid.CreateVersion7(), default)).Value.Status); // revoking again is the same answer
        Assert.True((await invitations.RedeemAsync(org, token, NewPassword, default)).IsFailure);
        Assert.Equal("Pending", await ScalarStringAsync("SELECT status FROM users.users WHERE id = @id", user));
    }

    private async Task<string> ScalarStringAsync(string sql, Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
