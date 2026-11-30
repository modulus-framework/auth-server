using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class OrganizationDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    private static bool NotReserved(string slug) => false;

    private static Organization New(string slug = "acme", string host = "acme.auth.localhost") =>
        Organization.Create(OrganizationId.New(), "Acme", slug, host, NotReserved, Now, createdBy: null).Value;

    private static Organization InStatus(OrganizationStatus status)
    {
        var o = New();
        o.CompleteProvisioning(Now);
        switch (status)
        {
            case OrganizationStatus.Active:
                break;
            case OrganizationStatus.Suspended:
                o.Suspend("r", Now);
                break;
            case OrganizationStatus.Archived:
                o.Suspend("r", Now);
                o.Archive("r", Now);
                break;
            case OrganizationStatus.PendingDeletion:
                o.Suspend("r", Now);
                o.Archive("r", Now);
                o.RequestDeletion("r", Now, graceDays: 30);
                break;
            case OrganizationStatus.Deleted:
                o.Suspend("r", Now);
                o.Archive("r", Now);
                o.RequestDeletion("r", Now, graceDays: 30);
                o.StartErasure(Now.AddDays(31));
                o.MarkDeleted(Now.AddDays(31));
                break;
        }

        return o;
    }

    // --- FR-RLM-001: slug pattern ^[a-z][a-z0-9-]{2,30}[a-z0-9]$
    [Theory]
    [InlineData("acme")]
    [InlineData("a1bc")]                                 // 4 chars: the shortest allowed
    [InlineData("my-org-2")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")]     // 32 chars: the longest allowed
    [Trait("FR", "FR-RLM-001")]
    public void A_valid_slug_is_accepted(string slug) => Assert.True(Slug.Create(slug, NotReserved).IsSuccess);

    [Theory]
    [InlineData("abc")]                                  // too short (3)
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]    // 33 chars
    [InlineData("1abc")]                                 // starts with a digit
    [InlineData("-abc")]
    [InlineData("abc-")]                                 // ends with a hyphen
    [InlineData("Abc")]                                  // upper case
    [InlineData("a_bc")]
    [InlineData("a bc")]
    [InlineData("")]
    [InlineData(null)]
    [Trait("FR", "FR-RLM-001")]
    public void An_invalid_slug_is_rejected_with_a_stable_code(string? slug)
    {
        var result = Slug.Create(slug, NotReserved);

        Assert.True(result.IsFailure);
        Assert.Equal("organization.slug_invalid", result.Error.Code);
        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
    }

    // --- AS-RLM-01: a reserved slug is refused with 422 organization.slug_reserved and nothing is created.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-01")]
    public void A_reserved_slug_is_rejected_with_organization_slug_reserved()
    {
        var result = Organization.Create(OrganizationId.New(), "Admin", "admin", "admin.auth.localhost", s => s == "admin", Now, null);

        Assert.True(result.IsFailure);
        Assert.Equal("organization.slug_reserved", result.Error.Code);
        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
    }

    // --- FR-RLM-001: hostname rules (lower-case IDNA, LDH labels; no IPs, wildcards, ports or paths)
    [Theory]
    [InlineData("Acme.Auth.Localhost", "acme.auth.localhost")]
    [InlineData("login.example.com", "login.example.com")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [Trait("FR", "FR-RLM-001")]
    public void A_hostname_is_normalised_to_lower_case_idna(string input, string expected) =>
        Assert.Equal(expected, Hostname.Create(input).Value.Value);

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]                  // a single label cannot be an organization host
    [InlineData("10.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("*.example.com")]
    [InlineData("acme.example.com:8443")]
    [InlineData("acme.example.com/path")]
    [InlineData("-bad.example.com")]
    [InlineData("bad-.example.com")]
    [InlineData("under_score.example.com")]
    [InlineData("acme.example.com.")]
    [Trait("FR", "FR-RLM-001")]
    public void An_invalid_hostname_is_rejected(string host)
    {
        var result = Hostname.Create(host);

        Assert.True(result.IsFailure);
        Assert.Equal("organization.hostname_invalid", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public void A_new_organization_starts_in_Provisioning_with_the_issuer_derived_from_the_primary_hostname()
    {
        var org = New("acme", "Acme.Auth.Localhost");

        Assert.Equal(OrganizationStatus.Provisioning, org.Status);
        Assert.Equal(new Uri("https://acme.auth.localhost/"), org.Issuer);
        Assert.Equal("acme.auth.localhost", org.PrimaryHostname.Value);
        Assert.Equal(1, org.SettingsVersion);
        Assert.Equal("Acme", org.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("FR", "FR-RLM-001")]
    public void A_blank_name_is_rejected(string name)
    {
        var result = Organization.Create(OrganizationId.New(), name, "acme", "acme.auth.localhost", NotReserved, Now, null);

        Assert.Equal("organization.name_invalid", result.Error.Code);
    }

    // --- FR-RLM-003: lifecycle per state-machines.md: Provisioning -> Active <-> Suspended -> Archived -> PendingDeletion -> Deleted
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void Provisioning_completes_to_Active_exactly_once()
    {
        var org = New();

        Assert.True(org.CompleteProvisioning(Now).IsSuccess);
        Assert.Equal(OrganizationStatus.Active, org.Status);
        Assert.True(org.CompleteProvisioning(Now).IsFailure);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void An_organization_still_in_Provisioning_cannot_be_suspended_or_activated_by_an_admin()
    {
        var org = New();

        Assert.Equal("organization.invalid_transition", org.Suspend("r", Now).Error.Code);
        Assert.Equal("organization.invalid_transition", org.Activate("r", Now).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void Suspend_and_activate_toggle_and_record_the_reason()
    {
        var org = InStatus(OrganizationStatus.Active);

        Assert.True(org.Suspend("payment overdue", Now).IsSuccess);
        Assert.Equal(OrganizationStatus.Suspended, org.Status);
        Assert.Equal("payment overdue", org.StatusReason);

        Assert.True(org.Activate("paid", Now).IsSuccess);
        Assert.Equal(OrganizationStatus.Active, org.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    [Trait("FR", "FR-RLM-003")]
    public void Every_transition_requires_a_reason(string? reason)
    {
        Assert.Equal("organization.reason_required", InStatus(OrganizationStatus.Active).Suspend(reason, Now).Error.Code);
        Assert.Equal("organization.reason_required", InStatus(OrganizationStatus.Suspended).Activate(reason, Now).Error.Code);
        Assert.Equal("organization.reason_required", InStatus(OrganizationStatus.Suspended).Archive(reason, Now).Error.Code);
        Assert.Equal("organization.reason_required", InStatus(OrganizationStatus.Archived).RequestDeletion(reason, Now, 30).Error.Code);
        Assert.Equal("organization.reason_required", InStatus(OrganizationStatus.PendingDeletion).Restore(reason, Now).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void Archive_is_reversible_and_deletion_goes_through_a_grace_period_that_can_be_restored()
    {
        var org = InStatus(OrganizationStatus.Suspended);

        Assert.True(org.Archive("closing", Now).IsSuccess);
        Assert.Equal(OrganizationStatus.Archived, org.Status);

        Assert.True(org.Activate("reopen", Now).IsSuccess);                        // Archived -> Active by a platform admin
        Assert.Equal(OrganizationStatus.Active, org.Status);

        org.Suspend("r", Now);
        org.Archive("r", Now);
        Assert.True(org.RequestDeletion("customer left", Now, graceDays: 30).IsSuccess);
        Assert.Equal(OrganizationStatus.PendingDeletion, org.Status);
        Assert.Equal(Now, org.PendingDeletionAt);
        Assert.Equal(Now.AddDays(30), org.DeleteAfter);

        Assert.True(org.Restore("changed mind", Now.AddDays(1)).IsSuccess);          // PendingDeletion -> Archived
        Assert.Equal(OrganizationStatus.Archived, org.Status);
        Assert.Null(org.DeleteAfter);
    }

    // --- AS-RLM-07: deletion happens only after the grace period and the start of erasure; Deleted is terminal.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-07")]
    public void Hard_delete_waits_for_the_grace_period_and_Deleted_is_terminal()
    {
        var org = InStatus(OrganizationStatus.PendingDeletion);

        Assert.Equal("organization.grace_period_active", org.MarkDeleted(Now.AddDays(29)).Error.Code);
        Assert.Equal(OrganizationStatus.PendingDeletion, org.Status);

        Assert.Equal("organization.erasure_not_started", org.MarkDeleted(Now.AddDays(30)).Error.Code);
        Assert.True(org.StartErasure(Now.AddDays(30)).IsSuccess);
        Assert.True(org.MarkDeleted(Now.AddDays(30)).IsSuccess);
        Assert.Equal(OrganizationStatus.Deleted, org.Status);

        foreach (var attempt in new Func<Result>[] { () => org.Activate("r", Now), () => org.Suspend("r", Now), () => org.Archive("r", Now), () => org.RequestDeletion("r", Now, 30) })
        {
            Assert.Equal("organization.invalid_transition", attempt().Error.Code);
        }

        // Deletion comes only through an erasure, whose start already refuses a restore (AS-RLM-35).
        Assert.Equal("organization.erasure_started", org.Restore("r", Now).Error.Code);
    }

    // The full transition table: every pair not allowed by the state machine is refused with 409 and changes nothing.
    [Theory]
    [InlineData(OrganizationStatus.Active, "archive")]
    [InlineData(OrganizationStatus.Active, "delete")]
    [InlineData(OrganizationStatus.Active, "restore")]
    [InlineData(OrganizationStatus.Suspended, "suspend")]
    [InlineData(OrganizationStatus.Suspended, "delete")]
    [InlineData(OrganizationStatus.Suspended, "restore")]
    [InlineData(OrganizationStatus.Archived, "suspend")]
    [InlineData(OrganizationStatus.Archived, "archive")]
    [InlineData(OrganizationStatus.Archived, "restore")]
    [InlineData(OrganizationStatus.PendingDeletion, "suspend")]
    [InlineData(OrganizationStatus.PendingDeletion, "activate")]
    [InlineData(OrganizationStatus.PendingDeletion, "archive")]
    [InlineData(OrganizationStatus.PendingDeletion, "delete")]
    [Trait("FR", "FR-RLM-003")]
    public void Transitions_outside_the_state_machine_are_refused(OrganizationStatus from, string action)
    {
        var org = InStatus(from);
        var result = action switch
        {
            "suspend" => org.Suspend("r", Now),
            "activate" => org.Activate("r", Now),
            "archive" => org.Archive("r", Now),
            "delete" => org.RequestDeletion("r", Now, 30),
            "restore" => org.Restore("r", Now),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        Assert.True(result.IsFailure);
        Assert.Equal("organization.invalid_transition", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
        Assert.Equal(from, org.Status);
    }

    [Theory]
    [InlineData(OrganizationStatus.Provisioning, false)]
    [InlineData(OrganizationStatus.Active, true)]
    [InlineData(OrganizationStatus.Suspended, false)]
    [InlineData(OrganizationStatus.Archived, false)]
    [InlineData(OrganizationStatus.PendingDeletion, false)]
    [InlineData(OrganizationStatus.Deleted, false)]
    [Trait("FR", "FR-RLM-004")]
    public void Only_an_Active_organization_serves_authentication_traffic(OrganizationStatus status, bool serves)
    {
        var org = status == OrganizationStatus.Provisioning ? New() : InStatus(status);

        Assert.Equal(serves, org.ServesTraffic);
    }
}
