using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Isolation.Tests;

public sealed partial class OwnerInvitationEndToEndTests
{
    private async Task TransitionAsync(Guid organization, OrganizationAction action)
    {
        var done = await SendAsync(new TransitionOrganizationCommand(organization, action, "customer left"));
        Assert.True(done.IsSuccess, done.IsFailure ? done.Error.Code : null);
    }

    private async Task<List<Synvro.Modules.Notifications.Application.OutgoingMessage>> DeletionMailsAsync(Guid organization, string address)
    {
        await DispatchAsync();
        await TokensAsync(organization, address); // delivers what is queued
        return [.. _channel.Sent.Where(m => m.Recipient == address && m.PlatformOnly)];
    }

    [Fact]
    [Trait("FR", "FR-RLM-012")]
    [Trait("AS", "AS-RLM-43")]
    public async Task Requesting_deletion_mails_each_owner_once_with_the_earliest_erasure_date_and_no_event_or_record_holds_the_address()
    {
        var address = NewAddress();
        var (organization, host) = await CreateAsync(address);
        await ActivateAsync(organization);
        Assert.Contains(Success, await AcceptAsync(host, Assert.Single(await TokensAsync(organization, address))), StringComparison.Ordinal);
        await TransitionAsync(organization, OrganizationAction.Suspend);
        await TransitionAsync(organization, OrganizationAction.Archive);
        Assert.Empty(await DeletionMailsAsync(organization, address));

        await TransitionAsync(organization, OrganizationAction.Delete);

        var mail = Assert.Single(await DeletionMailsAsync(organization, address));
        var due = await ScalarAsync("SELECT to_char(delete_after AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS\"Z\"') FROM organizations.organizations WHERE id = @o", ("o", organization));
        Assert.Contains(due, mail.BodyText!, StringComparison.Ordinal);
        Assert.Contains("Owned", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("://", mail.BodyHtml + mail.BodyText, StringComparison.Ordinal);
        Assert.Single(await DeletionMailsAsync(organization, address));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM notify.deliveries WHERE organization_id = @o AND template_key = @k", ("o", organization), ("k", TemplateKeys.OrganizationDeletion)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%' || @a || '%'", ("a", address)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-012")]
    [Trait("AS", "AS-RLM-43")]
    public async Task A_deletion_taken_back_before_the_notice_is_queued_sends_nothing()
    {
        var address = NewAddress();
        var (organization, host) = await CreateAsync(address);
        await ActivateAsync(organization);
        Assert.Contains(Success, await AcceptAsync(host, Assert.Single(await TokensAsync(organization, address))), StringComparison.Ordinal);
        await TransitionAsync(organization, OrganizationAction.Suspend);
        await TransitionAsync(organization, OrganizationAction.Archive);
        await TransitionAsync(organization, OrganizationAction.Delete);
        await TransitionAsync(organization, OrganizationAction.Restore);

        Assert.Empty(await DeletionMailsAsync(organization, address));
    }
}
