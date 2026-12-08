using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The first owner of a tenant organization on a real database (FR-RLM-001, AS-RLM-15, AS-RLM-16): the address given at creation is invited once the organization is Active, nobody holds a role
/// before accepting, accepting grants <c>organization-owner</c> of that organization only, and resend or replacement end earlier links. Real commands, outbox, consumers, mail queue and acceptance page.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed partial class OwnerInvitationEndToEndTests(PostgresFixture pg) : IAsyncLifetime
{
    private const string Password = "brand-new-password-9876";
    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class SystemActor : ICurrentActor
    {
        public EventActor Actor { get; set; } = new("system", null);
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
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

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("token=([A-Za-z0-9_\\-]+)")]
    private static partial Regex TokenInLink();

    private readonly ConcurrentDictionary<string, (Guid Id, string Slug)> _hosts = new();
    private readonly Capture _channel = new();
    private readonly SystemActor _actor = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddLogging();
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSynvroPersistence(pg.AppConnectionString);
                s.AddOrganizationTenancy();
                s.AddNoTenantSignOutForTests(); // this host fakes the sessions (ISessionService)
                s.AddAuthorizationModule();
                s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
                var allow = new AllowAll();
                s.AddSingleton<IPermissionAuthorizer>(allow);
                s.AddSingleton<IStepUpVerifier>(allow);
                s.AddSingleton<ICurrentActor>(_actor);
                AddRecoveryFakes(s);
                s.AddSingleton<IClock, UtcClock>();
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                s.AddSingleton<INotificationSender>(new NotificationSender(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new byte[16], TimeProvider.System));
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (http, next) =>
                {
                    if (!_hosts.TryGetValue(http.Request.Host.Host, out var org))
                    {
                        http.Response.StatusCode = 421;
                        return;
                    }

                    http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org.Id), org.Slug, new Uri($"https://{http.Request.Host.Host}/")));
                    await next(http);
                });
                app.UseRouting();
                app.UseEndpoints(e => {
                    e.MapInvitationEndpoints();
                    e.MapOwnerRecoveryEndpoints();
                });
            })).StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private static string NewAddress() => $"owner-{Guid.NewGuid():N}@customer.example";

    private async Task<(Guid Id, string Hostname)> CreateAsync(string ownerEmail)
    {
        var slug = "own-" + Guid.NewGuid().ToString("N")[..12];
        var host = $"{slug}.auth.localhost";
        var created = await SendAsync(new CreateOrganizationCommand("Owned", slug, host, null, ownerEmail));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        _hosts[host] = (created.Value.Id, slug);
        return (created.Value.Id, host);
    }

    private async Task<Result<T>> SendAsync<T>(ICommand<T> command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    /// <summary>The other modules report their steps, which activates the organization through the real saga.</summary>
    private async Task ActivateAsync(Guid organization)
    {
        foreach (var step in ProvisioningPlan.All.Where(ProvisioningPlan.IsExternal))
        {
            var done = await SendAsync(new CompleteProvisioningStepCommand(organization, step));
            Assert.True(done.IsSuccess, done.IsFailure ? done.Error.Code : null);
        }

        await DispatchAsync();
    }

    private async Task DispatchAsync()
    {
        var dispatcher = new OutboxDispatcher(_host.Services.GetRequiredService<NpgsqlDataSource>(), _host.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        for (var pass = 0; pass < 20; pass++)
        {
            var summary = await dispatcher.RunOnceAsync(200, default);
            if (summary.Dispatched == 0)
            {
                return;
            }
        }
    }

    /// <summary>Delivers what is queued for the organization and returns the tokens of the invitation mails sent to the address, oldest first.</summary>
    private async Task<List<string>> TokensAsync(Guid organization, string address)
    {
        var processor = new DeliveryProcessor(new PostgresDeliveryStore(pg.App), new AesGcmPayloadSealer(Ring), new TemplateMessageRenderer(new PostgresTemplateRepository(pg.App), new DefaultLocale()), _channel, TimeProvider.System, NullLogger<DeliveryProcessor>.Instance);
        await processor.RunOrganizationAsync(organization, 50, default);
        return [.. _channel.Sent.Where(m => m.Recipient == address).Select(m => TokenInLink().Match(m.BodyHtml).Groups[1].Value)];
    }

    private async Task<string> AcceptAsync(string host, string token)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://" + host) };
        var page = await client.GetAsync(new Uri("/auth/accept-invitation?token=" + token, UriKind.Relative));
        var csrf = CsrfField().Match(await page.Content.ReadAsStringAsync()).Groups[1].Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/accept-invitation") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["token"] = token, ["password"] = Password, ["confirm"] = Password }) };
        request.Headers.Add("Cookie", page.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
        return await (await client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private Task<string> RolesAsync(Guid organization) =>
        ScalarAsync("SELECT coalesce(string_agg(u.username || ':' || a.role_ref, ',' ORDER BY u.username), '') FROM authz.role_assignments a JOIN users.users u ON u.id = a.subject_id AND u.organization_id = a.organization_id WHERE a.organization_id = @o", ("o", organization));

    private Task<string> UserStatusAsync(Guid organization, string address) =>
        ScalarAsync("SELECT coalesce((SELECT status FROM users.users WHERE organization_id = @o AND username = @u), 'none')", ("o", organization), ("u", address));

    private const string Success = "Account ready";
    private const string Invalid = "invalid or has expired";

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-15")]
    public async Task The_owner_is_invited_when_the_organization_is_active_holds_no_role_until_accepting_and_then_owns_only_that_organization()
    {
        var address = NewAddress();
        var (other, _) = await CreateAsync(NewAddress());
        var (organization, host) = await CreateAsync(address);

        await DispatchAsync();
        Assert.Empty(await TokensAsync(organization, address)); // nothing while Provisioning
        Assert.Equal("none", await UserStatusAsync(organization, address));

        await ActivateAsync(organization);

        var token = Assert.Single(await TokensAsync(organization, address));
        Assert.Equal("Pending", await UserStatusAsync(organization, address));
        Assert.Equal(string.Empty, await RolesAsync(organization)); // no role before acceptance

        Assert.Contains(Success, await AcceptAsync(host, token), StringComparison.Ordinal);

        Assert.Equal("Active", await UserStatusAsync(organization, address));
        Assert.Equal(address + ":organization-owner", await RolesAsync(organization));
        Assert.Equal(string.Empty, await RolesAsync(other));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM authz.role_assignments a JOIN users.users u ON u.id = a.subject_id WHERE u.username = @u", ("u", address)));
        // The record is closed and the address is no longer held by module 001.
        Assert.Equal("true", await ScalarAsync("SELECT (accepted_at IS NOT NULL AND email IS NULL)::text FROM organizations.owner_invitations WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'organization.owner.accept'", ("o", organization)));
        // The address is in no event and no audit record, of any organization.
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%' || @a || '%'", ("a", address)));

        Assert.Contains(Invalid, await AcceptAsync(host, token), StringComparison.Ordinal); // single use
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Resend_and_replacement_end_earlier_links_at_once_and_after_acceptance_both_are_refused()
    {
        var first = NewAddress();
        var second = NewAddress();
        var (organization, host) = await CreateAsync(first);
        await ActivateAsync(organization);
        var original = Assert.Single(await TokensAsync(organization, first));

        Assert.True((await SendAsync(new ResendOwnerInvitationCommand(organization))).IsSuccess);
        Assert.Contains(Invalid, await AcceptAsync(host, original), StringComparison.Ordinal); // dead before the new mail is even sent
        await DispatchAsync();
        var resent = (await TokensAsync(organization, first))[^1];
        Assert.NotEqual(original, resent);

        Assert.True((await SendAsync(new ReplaceOwnerInvitationCommand(organization, second))).IsSuccess);
        Assert.Contains(Invalid, await AcceptAsync(host, resent), StringComparison.Ordinal);
        await DispatchAsync();
        var replacement = Assert.Single(await TokensAsync(organization, second));
        Assert.Equal(string.Empty, await RolesAsync(organization));
        Assert.Equal("Pending", await UserStatusAsync(organization, first)); // the dropped address got nothing

        Assert.Contains(Success, await AcceptAsync(host, replacement), StringComparison.Ordinal);

        Assert.Equal(second + ":organization-owner", await RolesAsync(organization));
        Assert.Equal("organization.owner_already_accepted", (await SendAsync(new ResendOwnerInvitationCommand(organization))).Error.Code);
        Assert.Equal("organization.owner_already_accepted", (await SendAsync(new ReplaceOwnerInvitationCommand(organization, NewAddress()))).Error.Code);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%' || @a || '%' OR payload::text ILIKE '%' || @b || '%'", ("a", first), ("b", second)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Going_back_to_an_earlier_address_reuses_its_pending_user_and_replacing_while_provisioning_invites_only_the_new_address()
    {
        var first = NewAddress();
        var second = NewAddress();
        var (organization, host) = await CreateAsync(first);
        Assert.True((await SendAsync(new ReplaceOwnerInvitationCommand(organization, second))).IsSuccess);
        await DispatchAsync(); // as the worker does while the organization is still Provisioning: nothing to send yet
        await ActivateAsync(organization);
        Assert.Empty(await TokensAsync(organization, first));
        Assert.Single(await TokensAsync(organization, second));

        Assert.True((await SendAsync(new ReplaceOwnerInvitationCommand(organization, first))).IsSuccess);
        await DispatchAsync();
        Assert.True((await SendAsync(new ReplaceOwnerInvitationCommand(organization, second))).IsSuccess);
        await DispatchAsync();
        var current = (await TokensAsync(organization, second))[^1];

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM users.users WHERE organization_id = @o AND username = @u", ("o", organization), ("u", second)));
        Assert.Contains(Invalid, await AcceptAsync(host, Assert.Single(await TokensAsync(organization, first))), StringComparison.Ordinal);
        Assert.Contains(Success, await AcceptAsync(host, current), StringComparison.Ordinal);
        Assert.Equal(second + ":organization-owner", await RolesAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task If_a_resend_is_still_queued_at_activation_two_mails_may_go_out_but_only_the_newest_link_works()
    {
        var address = NewAddress();
        var (organization, host) = await CreateAsync(address);
        Assert.True((await SendAsync(new ResendOwnerInvitationCommand(organization))).IsSuccess);
        await ActivateAsync(organization); // both events are dispatched after activation

        var tokens = await TokensAsync(organization, address);
        Assert.NotEmpty(tokens);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM users.invitation_tokens WHERE organization_id = @o AND used_at IS NULL AND revoked_at IS NULL", ("o", organization)));
        var results = new List<string>();
        foreach (var token in tokens)
        {
            results.Add(await AcceptAsync(host, token));
        }

        Assert.Single(results, r => r.Contains(Success, StringComparison.Ordinal));
        Assert.Equal(address + ":organization-owner", await RolesAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-15")]
    public async Task If_the_organization_already_has_a_human_owner_accepting_changes_nothing()
    {
        var address = NewAddress();
        var (organization, host) = await CreateAsync(address);
        await ActivateAsync(organization);
        var token = Assert.Single(await TokensAsync(organization, address));
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, 'user', @u, 'organization-owner', @u)", c))
        {
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("o", organization);
            cmd.Parameters.AddWithValue("u", Guid.CreateVersion7());
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Contains(Invalid, await AcceptAsync(host, token), StringComparison.Ordinal);

        // All or nothing: no password, no activation, the token unused, the invitation open.
        Assert.Equal("Pending", await UserStatusAsync(organization, address));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.password_credentials WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.invitation_tokens WHERE organization_id = @o AND used_at IS NOT NULL", ("o", organization)));
        Assert.Equal("true", await ScalarAsync("SELECT (accepted_at IS NULL)::text FROM organizations.owner_invitations WHERE organization_id = @o", ("o", organization)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-14")]
    public async Task The_application_role_sees_only_its_own_owner_invitation_and_cannot_redirect_it()
    {
        var (own, _) = await CreateAsync(NewAddress());
        var (foreign, _) = await CreateAsync(NewAddress());

        await using var connection = await pg.App.OpenConnectionAsync();
        async Task<long> VisibleAsync(Guid? context)
        {
            await using var tx = await connection.BeginTransactionAsync();
            if (context is { } id)
            {
                await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", connection, tx);
                set.Parameters.AddWithValue("id", id.ToString());
                await set.ExecuteScalarAsync();
            }

            await using var count = new NpgsqlCommand("SELECT count(*) FROM organizations.owner_invitations WHERE organization_id IN (@a, @b)", connection, tx);
            count.Parameters.AddWithValue("a", own);
            count.Parameters.AddWithValue("b", foreign);
            return (long)(await count.ExecuteScalarAsync())!;
        }

        Assert.Equal(0, await VisibleAsync(null));
        Assert.Equal(1, await VisibleAsync(own));

        await using var transaction = await connection.BeginTransactionAsync();
        await using var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", connection, transaction);
        scope.Parameters.AddWithValue("id", own.ToString());
        await scope.ExecuteScalarAsync();
        await using var redirect = new NpgsqlCommand("UPDATE organizations.owner_invitations SET request_id = gen_random_uuid()", connection, transaction);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => redirect.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }
}
