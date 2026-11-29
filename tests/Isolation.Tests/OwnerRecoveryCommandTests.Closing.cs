using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-009: how a recovery ends without anyone acting on it (state change, expiry), and what the request tells of the owners.</summary>
public partial class OwnerRecoveryCommandTests
{
    private Task<string> EventPayloadsAsync(Guid organization) => ScalarAsync(
        $"SELECT coalesce(string_agg(payload::text, ';'), '') FROM core.outbox_messages WHERE organization_id = @o AND type = '{OrganizationEventTypes.OwnerRecoveryRequested}'", organization);

    private Task BackdateAsync(Guid organization, string interval) => ExecuteAsync(
        $"UPDATE organizations.owner_recoveries SET requested_at = requested_at - interval '{interval}', approved_at = approved_at - interval '{interval}' WHERE organization_id = @o", organization);

    private Task<string> AddressAsync(Guid organization) =>
        ScalarAsync("SELECT coalesce(string_agg(email, ','), '') FROM organizations.owner_recoveries WHERE organization_id = @o", organization);

    [Fact]
    [Trait("AS", "AS-RLM-23")]
    public async Task A_request_tells_of_every_owner_at_that_moment_by_id_only()
    {
        await using var t = await NewCaseAsync();
        var second = Guid.CreateVersion7();
        t.World.Owners[t.Organization].Add(second);

        var id = (await t.RequestAsync()).Value.Id;

        var payload = await EventPayloadsAsync(t.Organization);
        Assert.Contains(id.ToString(), payload, StringComparison.Ordinal);
        Assert.Contains(t.Owner.ToString(), payload, StringComparison.Ordinal);
        Assert.Contains(second.ToString(), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("@", payload, StringComparison.Ordinal);
        Assert.DoesNotContain(";", payload, StringComparison.Ordinal); // one event

        await t.RequestAsync(t.Admin); // refused: tells nobody
        Assert.Equal(payload, await EventPayloadsAsync(t.Organization));
    }

    // Suspension is the only way out of Active (state-machines.md).
    [Fact]
    public async Task Leaving_Active_ends_the_open_recovery_and_records_that_in_both_trails()
    {
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);

        var changed = await t.SendAsync(new TransitionOrganizationCommand(t.Organization, OrganizationAction.Suspend, "incident"), t.World.PlatformId, "platform_admin", t.Admin);

        Assert.True(changed.IsSuccess, changed.IsFailure ? changed.Error.Code : null);
        Assert.Equal("Cancelled", await StatusAsync(t.Organization));
        Assert.Equal(string.Empty, await AddressAsync(t.Organization));
        string[] expected = ["organization.owner_recovery.request success", "organization.owner_recovery.cancel success"];
        Assert.Equal(expected, await TrailAsync(t.World.PlatformId));
        Assert.Equal(expected, await TrailAsync(t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-27")]
    public async Task A_state_change_that_cannot_record_the_end_changes_neither()
    {
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);
        t.World.FailAudit = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            t.SendAsync(new TransitionOrganizationCommand(t.Organization, OrganizationAction.Suspend, "incident"), t.World.PlatformId, "platform_admin", t.Admin));

        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-25")]
    public async Task A_request_not_approved_in_7_days_is_expired_once_and_a_new_one_can_be_made()
    {
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);
        await BackdateAsync(t.Organization, "7 days 1 minute");

        await t.RunExpiryAsync();
        await t.RunExpiryAsync();

        Assert.Equal("Expired", await StatusAsync(t.Organization));
        Assert.Equal(string.Empty, await AddressAsync(t.Organization));
        string[] expected = ["organization.owner_recovery.request success", "organization.owner_recovery.expire success"];
        Assert.Equal(expected, await TrailAsync(t.World.PlatformId));
        Assert.Equal(expected, await TrailAsync(t.Organization));
        Assert.True((await t.RequestAsync()).IsSuccess);
    }

    [Fact]
    [Trait("AS", "AS-RLM-25")]
    public async Task An_unused_invitation_is_expired_a_young_request_stays_open_and_an_old_approved_one_is_invited_not_expired()
    {
        await using var young = await NewCaseAsync();
        await using var waiting = await NewCaseAsync();
        await using var invited = await NewCaseAsync();
        Assert.True((await young.RequestAsync()).IsSuccess);
        await BackdateAsync(young.Organization, "6 days 23 hours");
        foreach (var t in new[] { waiting, invited })
        {
            var id = (await t.RequestAsync()).Value.Id;
            Assert.True((await t.ApproveAsync(id, t.Admin)).IsSuccess);
            Assert.True((await t.ApproveAsync(id, t.PlatformOwner)).IsSuccess);
            await BackdateAsync(t.Organization, "30 days");
        }

        await ExecuteAsync("UPDATE organizations.owner_recoveries SET status = 'Invited', invitation_expires_at = now() - interval '1 minute' WHERE organization_id = @o", invited.Organization);

        await young.RunExpiryAsync();

        Assert.Equal("AwaitingApproval", await StatusAsync(young.Organization));
        // Both approvals were given in time, so it never expires: it is overdue to be sent (AS-RLM-23).
        Assert.Equal("Invited", await StatusAsync(waiting.Organization));
        Assert.Equal("Expired", await StatusAsync(invited.Organization));
    }

    // A request made while the organization is being suspended can slip past the check in the transition.
    [Fact]
    public async Task The_job_ends_a_recovery_left_open_on_an_organization_that_is_not_Active()
    {
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);
        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Suspended' WHERE id = @o", t.Organization);

        await t.RunExpiryAsync();

        Assert.Equal("Cancelled", await StatusAsync(t.Organization));
        Assert.Equal("organization.owner_recovery.cancel success", (await TrailAsync(t.Organization))[^1]);
        Assert.Equal("organization.owner_recovery.cancel success", (await TrailAsync(t.World.PlatformId))[^1]);
    }

    [Fact]
    public async Task Only_the_system_can_end_a_recovery_this_way_and_only_when_it_is_due()
    {
        await using var t = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;

        var person = await t.SendAsync(new ExpireOwnerRecoveryCommand(t.Organization, id), t.Organization, "platform_admin", t.Admin);
        Assert.Equal("authz.denied", person.Error.Code);
        var early = await t.SendAsync(new ExpireOwnerRecoveryCommand(t.Organization, id), t.Organization, "system", Guid.Empty);
        Assert.Equal("organization.owner_recovery_not_due", early.Error.Code);
        var active = await t.SendAsync(new CloseInactiveOwnerRecoveryCommand(t.Organization, id), t.Organization, "system", Guid.Empty);
        Assert.Equal("organization.owner_recovery_not_due", active.Error.Code);

        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
    }

    // What the Worker registers must be enough on its own: it has none of the web host's services. This one uses the real parties lookup.
    [Fact]
    public async Task The_workers_registration_is_complete_and_runs()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOwnerRecoveryExpiryJob();
        await using var provider = s.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);
        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Suspended' WHERE id = @o", t.Organization);

        Assert.True(await provider.GetRequiredService<OwnerRecoveryExpiryJob>().RunAsync(default) >= 1);

        Assert.Equal("Cancelled", await StatusAsync(t.Organization));
        Assert.Equal("system", await ScalarAsync("SELECT actor_type FROM audit.audit_events WHERE scope_key = @o::text AND action = 'organization.owner_recovery.cancel'", t.Organization));
    }
}
