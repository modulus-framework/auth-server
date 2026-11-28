using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Tests;

public class SetupTests
{
    private static readonly string StrongPassword = "correct-horse-battery";

    // AS-PLT-01: setup mode emits a one-time token and stores only its hash.
    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-01")]
    public async Task On_a_fresh_installation_a_token_is_issued_and_only_its_hash_is_stored()
    {
        var h = new Harness();

        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        Assert.False(string.IsNullOrEmpty(token));
        Assert.True(token.Length >= 43, "256 bits of randomness, base64url");
        Assert.NotNull(h.Repository.State.TokenHash);
        Assert.Equal(SetupState.Hash(token), h.Repository.State.TokenHash);
        Assert.DoesNotContain(token, Convert.ToBase64String(h.Repository.State.TokenHash!), StringComparison.Ordinal);
        Assert.Equal(h.Clock.Now + TimeSpan.FromMinutes(30), h.Repository.State.TokenExpiresAt);
        Assert.Equal(["begin", "commit"], h.Uow.Steps);
    }

    [Theory]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-18")]
    [InlineData()]
    [InlineData("http://console.example.test/callback")]
    public async Task Without_a_valid_admin_sign_in_address_setup_is_refused_creates_nothing_and_keeps_the_token(params string[] redirect)
    {
        var h = new Harness(signInRedirect: redirect);
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        var result = await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        Assert.Equal("setup.admin_sign_in_unconfigured", result.Error.Code);
        Assert.Equal(ErrorKind.Unavailable, result.Error.Kind);
        Assert.False(h.Repository.State.IsCompleted);
        Assert.NotNull(h.Repository.State.TokenHash);
        Assert.Empty(h.Repository.Admins);
        Assert.Empty(h.Identity.Owners);
        Assert.Empty(h.Outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-15")]
    public async Task Without_the_authorization_module_setup_fails_closed_and_keeps_the_token()
    {
        var h = new Harness(withOwnerRoles: false);
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        var result = await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        Assert.Equal("setup.authorization_unavailable", result.Error.Code);
        Assert.False(h.Repository.State.IsCompleted);
        Assert.Empty(h.Repository.Admins);
        Assert.Empty(h.Identity.Owners);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Every_start_issues_a_fresh_token_and_the_old_one_stops_working()
    {
        var h = new Harness();
        var first = await h.Issuer.IssueIfSetupOpenAsync(default);
        var second = await h.Issuer.IssueIfSetupOpenAsync(default);

        Assert.NotEqual(first, second);
        var oldToken = await h.Bus.SendAsync(new CompleteSetupCommand(first, "owner@example.com", "Owner", StrongPassword));
        Assert.Equal("setup.token_invalid", oldToken.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("FR", "FR-PLT-002")]
    public async Task Completing_setup_creates_the_platform_organization_and_the_owner_and_closes_setup()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        var result = await h.Bus.SendAsync(new CompleteSetupCommand(token, " owner@example.com ", "Owner", StrongPassword));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal(h.Creator.LastId, result.Value.PlatformOrganizationId);
        Assert.Equal(h.Creator.LastId, h.Repository.PlatformOrganization);
        Assert.Equal("owner@example.com", Assert.Single(h.Identity.Owners).Email);
        Assert.Equal(["platform", "Platform"], h.Identity.OrganizationNames); // the owner's password may contain neither (AS-USR-34)
        var admin = Assert.Single(h.Repository.Admins.Values);
        Assert.True(admin.IsActiveOwner);
        Assert.True(h.Repository.State.IsCompleted);
        Assert.Null(h.Repository.State.TokenHash);
        Assert.Equal(PlatformEventTypes.SetupCompleted, Assert.Single(h.Outbox.Events).Type);
        Assert.Equal("platform.setup.complete", Assert.Single(h.Audit.Records).Action);
    }

    // AS-PLT-02: once completed, a second call gets 409 and setup stays disabled.
    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-02")]
    public async Task A_second_setup_attempt_is_409_and_creates_nothing()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);
        await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        var again = await h.Bus.SendAsync(new CompleteSetupCommand(token, "evil@example.com", "Evil", StrongPassword));
        var reissue = await h.Issuer.IssueIfSetupOpenAsync(default);

        Assert.Equal("setup.completed", again.Error.Code);
        Assert.Equal(ErrorKind.Conflict, again.Error.Kind);
        Assert.Null(reissue);
        Assert.Equal(1, h.Creator.Created);
        Assert.Single(h.Repository.Admins);
    }

    // AS-PLT-03: expired token (> 30 min) is 401; a new token needs a restart.
    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-03")]
    public async Task An_expired_token_is_401_and_creates_nothing()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);
        h.Clock.Now = h.Clock.Now.AddMinutes(30).AddSeconds(1);

        var result = await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        Assert.Equal("setup.token_expired", result.Error.Code);
        Assert.Equal(ErrorKind.Unauthorized, result.Error.Kind);
        Assert.Equal(0, h.Creator.Created);
        Assert.False(h.Repository.State.IsCompleted);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task A_wrong_or_missing_token_is_401_before_anything_is_created()
    {
        var h = new Harness();
        await h.Issuer.IssueIfSetupOpenAsync(default);

        var wrong = await h.Bus.SendAsync(new CompleteSetupCommand("guess", "owner@example.com", "Owner", StrongPassword));
        var missing = await h.Bus.SendAsync(new CompleteSetupCommand(null, "owner@example.com", "Owner", StrongPassword));

        Assert.Equal("setup.token_invalid", wrong.Error.Code);
        Assert.Equal("setup.token_invalid", missing.Error.Code);
        Assert.Equal(0, h.Creator.Created);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Invalid_input_is_422_and_does_not_burn_the_token()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        var weak = await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", "short"));
        var badMail = await h.Bus.SendAsync(new CompleteSetupCommand(token, "not-an-email", "Owner", StrongPassword));

        Assert.Contains(weak.Error.Details, d => d.Code == "setup.password_too_weak");
        Assert.Contains(badMail.Error.Details, d => d.Code == "setup.email_invalid");
        Assert.Equal(0, h.Creator.Created);
        Assert.True((await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Without_an_identity_service_setup_fails_closed_with_503_and_the_token_stays_valid()
    {
        var h = new Harness(withIdentity: false);
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);

        var result = await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        Assert.Equal("setup.identity_unavailable", result.Error.Code);
        Assert.Equal(ErrorKind.Unavailable, result.Error.Kind);
        Assert.False(h.Repository.State.IsCompleted);
        Assert.Equal(0, h.Creator.Created);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task The_password_never_reaches_audit_events_or_the_stored_state()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);
        await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", StrongPassword));

        var everything = System.Text.Json.JsonSerializer.Serialize(new { h.Audit.Records, h.Outbox.Events });

        Assert.DoesNotContain(StrongPassword, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(token!, everything, StringComparison.Ordinal);
    }
}
