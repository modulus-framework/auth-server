using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

[Trait("FR", "FR-RLM-009")]
public class OwnerRecoveryDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Requester = Guid.NewGuid();
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();

    private static OwnerRecoveryEligibility Eligible => new(OrganizationStatus.Active, IsPlatformOrganization: false, HasAcceptedOwner: true);

    private static OwnerRecovery New() => OwnerRecovery.Request(Eligible, Requester, "new@example.com", "owner left", "T-1", Now).Value;

    private static OwnerRecovery Waiting()
    {
        var r = New();
        Assert.True(r.Approve(Admin, isPlatformOwner: false, Now).IsSuccess);
        Assert.True(r.Approve(Owner, isPlatformOwner: true, Now).IsSuccess);
        return r;
    }

    private static OwnerRecovery Invited()
    {
        var r = Waiting();
        Assert.True(r.MarkInvited(Now.AddHours(72), Now.AddHours(72).AddDays(3)).IsSuccess);
        return r;
    }

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public void Two_distinct_other_approvers_one_a_platform_owner_approve_it()
    {
        var r = New();
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
        Assert.True(r.Approve(Admin, false, Now).IsSuccess);
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
        Assert.True(r.Approve(Owner, true, Now).IsSuccess);
        Assert.Equal(OwnerRecoveryStatus.Waiting, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public void The_requester_cannot_approve()
    {
        var r = New();
        Assert.Equal("organization.owner_recovery_self_approval", r.Approve(Requester, true, Now).Error.Code);
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public void One_person_cannot_approve_twice()
    {
        var r = New();
        r.Approve(Owner, true, Now);
        Assert.Equal("organization.owner_recovery_already_approved", r.Approve(Owner, true, Now).Error.Code);
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public void Two_approvers_of_whom_neither_is_a_platform_owner_do_not_approve_it()
    {
        var r = New();
        r.Approve(Admin, false, Now);
        Assert.Equal("organization.owner_recovery_needs_platform_owner", r.Approve(Guid.NewGuid(), false, Now).Error.Code);
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
        Assert.True(r.Approve(Owner, true, Now).IsSuccess);
    }

    [Theory]
    [Trait("AS", "AS-RLM-21")]
    [InlineData(OrganizationStatus.Active, false, false, "organization.owner_recovery_no_accepted_owner")]
    [InlineData(OrganizationStatus.Active, true, true, "organization.platform_protected")]
    [InlineData(OrganizationStatus.Provisioning, false, true, "organization.invalid_state")]
    [InlineData(OrganizationStatus.Suspended, false, true, "organization.invalid_state")]
    [InlineData(OrganizationStatus.Archived, false, true, "organization.invalid_state")]
    [InlineData(OrganizationStatus.PendingDeletion, false, true, "organization.invalid_state")]
    [InlineData(OrganizationStatus.Deleted, false, true, "organization.invalid_state")]
    public void An_ineligible_organization_is_refused(OrganizationStatus status, bool platform, bool accepted, string code) =>
        Assert.Equal(code, OwnerRecovery.Request(new(status, platform, accepted), Requester, "new@example.com", "r", "t", Now).Error.Code);

    [Theory]
    [InlineData(null, "r", "t", "organization.owner_email_required")]
    [InlineData("not-an-address", "r", "t", "organization.owner_email_invalid")]
    [InlineData("a@example.com", " ", "t", "organization.owner_recovery_reason_required")]
    [InlineData("a@example.com", "r", null, "organization.owner_recovery_ticket_required")]
    public void A_request_needs_an_address_a_reason_and_a_ticket(string? email, string? reason, string? ticket, string code) =>
        Assert.Equal(code, OwnerRecovery.Request(Eligible, Requester, email, reason, ticket, Now).Error.Code);

    [Fact]
    [Trait("AS", "AS-RLM-23")]
    public void No_invitation_before_72_hours_after_the_second_approval()
    {
        var r = New();
        r.Approve(Admin, false, Now);
        r.Approve(Owner, true, Now.AddDays(2));
        var due = Now.AddDays(2).AddHours(72);
        Assert.Equal("organization.owner_recovery_waiting", r.MarkInvited(due.AddTicks(-1), due.AddDays(3)).Error.Code);
        Assert.Equal(OwnerRecoveryStatus.Waiting, r.Status);
        Assert.True(r.MarkInvited(due, due.AddDays(3)).IsSuccess);
        Assert.Equal(OwnerRecoveryStatus.Invited, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-23")]
    public void No_invitation_without_both_approvals()
    {
        var r = New();
        r.Approve(Owner, true, Now);
        Assert.True(r.MarkInvited(Now.AddDays(5), Now.AddDays(8)).IsFailure);
        Assert.Equal(OwnerRecoveryStatus.AwaitingApproval, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-25")]
    public void A_request_not_approved_within_7_days_cannot_be_approved()
    {
        var r = New();
        r.Approve(Admin, false, Now);
        Assert.False(r.ExpireIfDue(Now.AddDays(7).AddTicks(-1)));
        Assert.Equal("organization.owner_recovery_expired", r.Approve(Owner, true, Now.AddDays(7)).Error.Code);
        Assert.True(r.ExpireIfDue(Now.AddDays(7)));
        Assert.Equal(OwnerRecoveryStatus.Expired, r.Status);
        Assert.Null(r.Email);
    }

    [Fact]
    public void An_approved_request_does_not_expire_while_it_waits() => Assert.False(Waiting().ExpireIfDue(Now.AddDays(30)));

    [Fact]
    [Trait("AS", "AS-RLM-26")]
    public void Acceptance_works_only_while_the_invitation_is_valid_and_erases_the_address()
    {
        var end = Now.AddHours(72).AddDays(3);
        Assert.Equal("organization.owner_recovery_expired", Invited().Accept(end).Error.Code);
        var r = Invited();
        Assert.True(r.Accept(end.AddTicks(-1)).IsSuccess);
        Assert.Equal(OwnerRecoveryStatus.Accepted, r.Status);
        Assert.Null(r.Email);
        Assert.True(Waiting().Accept(Now.AddDays(10)).IsFailure);
    }

    [Fact]
    public void An_unused_invitation_expires()
    {
        var r = Invited();
        Assert.True(r.ExpireIfDue(Now.AddHours(72).AddDays(3)));
        Assert.Equal(OwnerRecoveryStatus.Expired, r.Status);
    }

    [Fact]
    [Trait("AS", "AS-RLM-24")]
    public void Every_open_state_can_be_cancelled_and_nothing_follows()
    {
        foreach (var r in new[] { New(), Waiting(), Invited() })
        {
            Assert.True(r.IsOpen);
            Assert.True(r.Cancel().IsSuccess);
            Assert.Equal(OwnerRecoveryStatus.Cancelled, r.Status);
            Assert.False(r.IsOpen);
            Assert.Null(r.Email);
            Assert.True(r.Approve(Guid.NewGuid(), true, Now).IsFailure);
            Assert.True(r.MarkInvited(Now.AddDays(5), Now.AddDays(8)).IsFailure);
            Assert.True(r.Accept(Now.AddHours(73)).IsFailure);
            Assert.False(r.ExpireIfDue(Now.AddDays(99)));
            Assert.Equal("organization.owner_recovery_closed", r.Cancel().Error.Code);
        }
    }
}
