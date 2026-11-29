using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Synvro.BuildingBlocks.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-PLT-003, AS-PLT-22..24: an invited platform administrator becomes Active by accepting the link sent to the address given with the invitation, and in no other way. Real users module,
/// consumer, roles and database; the mail is captured where module 004 hands it to the queue, and each event is handed to its consumer directly.
/// </summary>
public partial class PlatformBootstrapIntegrationTests
{
    private const string AdminPassword = "violet-harbour-lantern-47";

    private sealed class Mailbox : INotificationSender
    {
        public ConcurrentQueue<NotificationRequest> Sent { get; } = [];

        public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken)
        {
            Sent.Enqueue(request);
            return Task.FromResult(true);
        }
    }

    private sealed record Installation(ServiceProvider Services, Mailbox Mail, Guid Platform) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private async Task<Installation> SetUpWithRealUsersAsync()
    {
        await ResetAsync();
        var mail = new Mailbox();
        var sp = Services(new Identity(), more: s =>
        {
            s.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            s.RemoveAll<IPlatformIdentityPort>(); // handlers take the first one registered
            s.AddUsersModule(new BreachedPasswordOptions(null));
            s.AddSingleton<INotificationSender>(mail);
        });
        var token = await IssueAsync(sp);
        var setup = await SendAsync(sp, new CompleteSetupCommand(token, $"owner-{Guid.NewGuid():N}@example.com", "Owner", AdminPassword));
        Assert.True(setup.IsSuccess, setup.IsFailure ? setup.Error.Code : null);
        // What the provisioning steps of the other modules lead to; they are not run here.
        await ScalarAsync($"WITH u AS (UPDATE organizations.organizations SET status = 'Active' WHERE id = '{setup.Value.PlatformOrganizationId}' RETURNING 1) SELECT count(*) FROM u");
        return new Installation(sp, mail, setup.Value.PlatformOrganizationId);
    }

    /// <summary>Hands every invitation event of the administrator to its consumer, as the dispatcher would.</summary>
    private async Task DeliverInvitationAsync(Installation i, Guid admin)
    {
        var messages = new List<EventMessage>();
        await using (var command = pg.Migrator.CreateCommand("SELECT id, payload, correlation_id, created_at, type FROM core.outbox_messages WHERE organization_id = @o AND type = 'platform.admin_invitation_requested' ORDER BY created_at DESC, id DESC"))
        {
            command.Parameters.AddWithValue("o", i.Platform);
            await using var r = await command.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var data = JsonDocument.Parse(r.GetString(1)).RootElement.GetProperty("data").Clone();
                if (data.Deserialize<PlatformAdminInvitationRequested>(JsonSerializerOptions.Web)!.AdminId == admin)
                {
                    messages.Add(new EventMessage(r.GetGuid(0), i.Platform, r.GetString(4), new EventActor("system", null), data, r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)));
                }
            }
        }

        Assert.NotEmpty(messages);
        await using var scope = i.Services.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetServices<IIntegrationEventConsumer>().Single(c => c.EventType == "platform.admin_invitation_requested");
        await consumer.HandleAsync(messages[0], default);
    }

    private static List<string> LinksTo(Installation i, string address) =>
        [.. i.Mail.Sent.Where(m => m.Recipient == address && m.Variables.ContainsKey("link")).Select(m => m.Variables["link"])];

    private static string TokenIn(string link) => Regex.Match(link, "token=([A-Za-z0-9_-]+)").Groups[1].Value;

    private static async Task<Result> AcceptAsync(Installation i, string token)
    {
        await using var scope = i.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IInvitationPort>().RedeemAsync(i.Platform, token, AdminPassword, default);
    }

    private static Task<string?> RoleAsync(Installation i, Guid user) => i.Services.GetRequiredService<IPlatformAdminRoleSource>().RoleOfAsync(i.Platform, user, default);

    private Task<string> AdminStateAsync(Guid admin) =>
        ScalarAsync($"SELECT status || ':' || (invitation_email IS NULL)::text FROM platform.platform_admins WHERE id = '{admin}'");

    private Task<string> UserStateAsync(Guid user) => ScalarAsync($"SELECT status FROM users.users WHERE id = '{user}'");

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-22")]
    public async Task An_invited_administrator_has_no_role_until_accepting_the_mailed_link_and_then_is_Active_with_it()
    {
        await using var i = await SetUpWithRealUsersAsync();
        var address = $"admin-{Guid.NewGuid():N}@example.com";

        var invited = await SendAsync(i.Services, new InvitePlatformAdminCommand(address, "platform-admin", null));
        Assert.True(invited.IsSuccess, invited.IsFailure ? invited.Error.Code : null);
        var (admin, user) = (invited.Value.Id, invited.Value.UserRef);
        await DeliverInvitationAsync(i, admin);

        var link = Assert.Single(LinksTo(i, address));
        Assert.StartsWith("https://platform.auth.localhost/auth/accept-invitation?token=", link, StringComparison.Ordinal);
        Assert.Equal("Invited:false", await AdminStateAsync(admin));
        Assert.Null(await RoleAsync(i, user));

        Assert.True((await AcceptAsync(i, TokenIn(link))).IsSuccess);

        Assert.Equal("Active:true", await AdminStateAsync(admin));
        Assert.Equal("Active", await UserStateAsync(user));
        Assert.Equal("platform-admin", await RoleAsync(i, user));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = '{i.Platform}' AND payload->>'action' = 'platform.admin.activate'"));
        Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%{address}%'"));
        Assert.True((await AcceptAsync(i, TokenIn(link))).IsFailure); // single use
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-23")]
    public async Task No_other_invitation_replaces_the_link_and_a_disabled_administrators_link_does_nothing()
    {
        await using var i = await SetUpWithRealUsersAsync();
        var address = $"admin-{Guid.NewGuid():N}@example.com";
        var invited = (await SendAsync(i.Services, new InvitePlatformAdminCommand(address, "platform-owner", null))).Value;
        await DeliverInvitationAsync(i, invited.Id);
        var token = TokenIn(Assert.Single(LinksTo(i, address)));

        await using (var scope = i.Services.CreateAsyncScope())
        {
            var port = scope.ServiceProvider.GetRequiredService<IInvitationPort>();
            var ordinary = await port.SendAsync(i.Platform, new Uri("https://platform.auth.localhost/"), invited.UserRef, "user", Guid.CreateVersion7(), default);
            Assert.Equal("invitation.platform_admin", ordinary.Error.Code);
            await port.RevokeAsync(i.Platform, invited.UserRef, "user", Guid.CreateVersion7(), default);
        }

        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM users.invitation_tokens WHERE user_id = '{invited.UserRef}' AND revoked_at IS NULL AND used_at IS NULL"));

        var disabled = await SendAsync(i.Services, new UpdatePlatformAdminCommand(invited.Id, null, "Disabled", 1));
        Assert.True(disabled.IsSuccess, disabled.IsFailure ? disabled.Error.Code : null);
        Assert.Equal("Disabled:true", await AdminStateAsync(invited.Id));

        Assert.True((await AcceptAsync(i, token)).IsFailure);

        Assert.Equal("Pending", await UserStateAsync(invited.UserRef));
        Assert.Equal("Disabled:true", await AdminStateAsync(invited.Id));
        Assert.Null(await RoleAsync(i, invited.UserRef));
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-24")]
    public async Task Sending_again_ends_the_earlier_link_at_once()
    {
        await using var i = await SetUpWithRealUsersAsync();
        var address = $"admin-{Guid.NewGuid():N}@example.com";
        var invited = (await SendAsync(i.Services, new InvitePlatformAdminCommand(address, "platform-admin", null))).Value;
        await DeliverInvitationAsync(i, invited.Id);
        var first = TokenIn(Assert.Single(LinksTo(i, address)));

        var again = await SendAsync(i.Services, new ResendPlatformAdminInvitationCommand(invited.Id));
        Assert.True(again.IsSuccess, again.IsFailure ? again.Error.Code : null);

        Assert.True((await AcceptAsync(i, first)).IsFailure); // dead before the new mail is even sent
        Assert.Equal("Pending", await UserStateAsync(invited.UserRef));
        await DeliverInvitationAsync(i, invited.Id);
        var second = TokenIn(LinksTo(i, address)[^1]);
        Assert.NotEqual(first, second);
        Assert.True((await AcceptAsync(i, second)).IsSuccess);
        Assert.Equal("Active:true", await AdminStateAsync(invited.Id));
        Assert.Equal("platform.admin_invalid_state", (await SendAsync(i.Services, new ResendPlatformAdminInvitationCommand(invited.Id))).Error.Code);
    }
}
