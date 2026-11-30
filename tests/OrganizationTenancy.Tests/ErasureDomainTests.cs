using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

/// <summary>The rules of FR-RLM-010 and FR-RLM-011 that need no storage.</summary>
public class ErasureDomainTests
{
    private const int GraceDays = 30;
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AfterGrace = Now.AddDays(GraceDays);

    private static Organization In(OrganizationStatus status)
    {
        var pending = status == OrganizationStatus.PendingDeletion;
        return Organization.Rehydrate(
            new OrganizationId(Guid.CreateVersion7()), "Acme", "acme-corp", "acme.auth.example.com", status, null,
            pending ? Now : null, pending ? AfterGrace : null, 1, null, Now.AddDays(-100), Now);
    }

    [Theory]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-34")]
    [InlineData(OrganizationStatus.Provisioning)]
    [InlineData(OrganizationStatus.Active)]
    [InlineData(OrganizationStatus.Suspended)]
    [InlineData(OrganizationStatus.Archived)]
    [InlineData(OrganizationStatus.Deleted)]
    public void Erasure_starts_only_from_pending_deletion(OrganizationStatus status)
    {
        var organization = In(status);

        Assert.Equal("organization.invalid_transition", organization.StartErasure(AfterGrace).Error.Code);
        Assert.Null(organization.ErasureStartedAt);
    }

    [Fact]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-34")]
    public void Erasure_does_not_start_before_the_grace_period_has_elapsed()
    {
        var organization = In(OrganizationStatus.PendingDeletion);

        Assert.Equal("organization.grace_period_active", organization.StartErasure(AfterGrace.AddTicks(-1)).Error.Code);
        Assert.Null(organization.ErasureStartedAt);
        Assert.True(organization.StartErasure(AfterGrace).IsSuccess);
        Assert.Equal(AfterGrace, organization.ErasureStartedAt);
        // No new state: it stays PendingDeletion until the erasure is complete.
        Assert.Equal(OrganizationStatus.PendingDeletion, organization.Status);
    }

    [Fact]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-34")]
    public void Erasure_does_not_start_under_a_legal_hold_and_starts_at_once_when_it_is_released()
    {
        var organization = In(OrganizationStatus.PendingDeletion);
        Assert.True(organization.SetLegalHold("court order 12", Now).IsSuccess);

        Assert.Equal("organization.legal_hold", organization.StartErasure(AfterGrace).Error.Code);
        Assert.Null(organization.ErasureStartedAt);

        Assert.True(organization.ReleaseLegalHold("order lifted", AfterGrace).IsSuccess);
        Assert.True(organization.StartErasure(AfterGrace).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-34")]
    public void The_present_hard_delete_refuses_a_held_organization_too()
    {
        var organization = In(OrganizationStatus.PendingDeletion);
        Assert.True(organization.SetLegalHold("case 7", Now).IsSuccess);

        Assert.Equal("organization.legal_hold", organization.MarkDeleted(AfterGrace).Error.Code);
        Assert.Equal(OrganizationStatus.PendingDeletion, organization.Status);
    }

    [Fact]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-35")]
    public void A_started_erasure_cannot_be_restored_or_started_again()
    {
        var organization = In(OrganizationStatus.PendingDeletion);
        Assert.True(organization.StartErasure(AfterGrace).IsSuccess);

        Assert.Equal("organization.erasure_started", organization.Restore("changed our minds", AfterGrace).Error.Code);
        Assert.Equal("organization.erasure_started", organization.StartErasure(AfterGrace.AddHours(1)).Error.Code);
        Assert.Equal(OrganizationStatus.PendingDeletion, organization.Status);
        Assert.Equal(AfterGrace, organization.ErasureStartedAt);
    }

    [Theory]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-41")]
    [InlineData(OrganizationStatus.Provisioning)]
    [InlineData(OrganizationStatus.Active)]
    [InlineData(OrganizationStatus.Suspended)]
    [InlineData(OrganizationStatus.Archived)]
    [InlineData(OrganizationStatus.PendingDeletion)]
    public void A_hold_is_set_and_released_in_any_state_and_changes_nothing_else(OrganizationStatus status)
    {
        var organization = In(status);

        Assert.True(organization.SetLegalHold("  case 7  ", Now).IsSuccess);
        Assert.Equal("case 7", organization.LegalHoldReason);
        Assert.Equal(status, organization.Status);

        Assert.True(organization.ReleaseLegalHold("closed", Now).IsSuccess);
        Assert.Null(organization.LegalHoldReason);
        Assert.Equal(status, organization.Status);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-41")]
    public void A_hold_blocks_no_state_change()
    {
        var organization = In(OrganizationStatus.Active);
        Assert.True(organization.SetLegalHold("case 7", Now).IsSuccess);

        Assert.True(organization.Suspend("r", Now).IsSuccess);
        Assert.True(organization.Archive("r", Now).IsSuccess);
        Assert.True(organization.RequestDeletion("r", Now, GraceDays).IsSuccess);
        Assert.True(organization.Restore("r", Now).IsSuccess);
        Assert.Equal("case 7", organization.LegalHoldReason);
    }

    [Theory]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-41")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too long")]
    public void A_hold_and_its_release_need_a_reason_of_at_most_500_characters(string? reason)
    {
        if (reason == "too long")
        {
            reason = new string('x', 501);
        }

        var free = In(OrganizationStatus.Active);
        var held = In(OrganizationStatus.Active);
        Assert.True(held.SetLegalHold(new string('x', 500), Now).IsSuccess);

        Assert.Equal("organization.reason_required", free.SetLegalHold(reason, Now).Error.Code);
        Assert.Equal("organization.reason_required", held.ReleaseLegalHold(reason, Now).Error.Code);
        Assert.Null(free.LegalHoldReason);
        Assert.NotNull(held.LegalHoldReason);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-42")]
    public void A_set_hold_cannot_be_set_again_and_no_hold_cannot_be_released()
    {
        var organization = In(OrganizationStatus.Active);

        Assert.Equal("organization.legal_hold_not_set", organization.ReleaseLegalHold("r", Now).Error.Code);
        Assert.True(organization.SetLegalHold("first", Now).IsSuccess);
        Assert.Equal("organization.legal_hold_set", organization.SetLegalHold("second", Now).Error.Code);
        Assert.Equal("first", organization.LegalHoldReason);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-42")]
    public void No_hold_is_set_once_erasure_has_started_or_the_organization_is_deleted()
    {
        var erasing = In(OrganizationStatus.PendingDeletion);
        Assert.True(erasing.StartErasure(AfterGrace).IsSuccess);

        Assert.Equal("organization.erasure_started", erasing.SetLegalHold("late", AfterGrace).Error.Code);
        Assert.Equal("organization.erasure_started", In(OrganizationStatus.Deleted).SetLegalHold("late", AfterGrace).Error.Code);
        Assert.Null(erasing.LegalHoldReason);
    }
}
