using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>
/// FR-APP-008 (owner decision 2026-11-25, gap G-15): only a client the platform provisions may receive the <c>admin</c> scope when a person signs in. Otherwise whoever registers or
/// retargets an application could collect an administrator's token (AB-14).
/// </summary>
public class AdminScopeTests
{
    private const string Reserved = "application.admin_scope_reserved";
    private static readonly string[] Redirect = ["https://app.example/cb"];

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-15")]
    public void The_admin_sign_in_client_requires_a_second_factor_whatever_is_stored_and_it_cannot_be_turned_off()
    {
        var created = OAuthApplication.Create(Guid.CreateVersion7(), AdminAccess.SignInClientId, "Admin", ApplicationType.Spa, null, Redirect, ["openid", "admin"], true, null, SystemPurposes.AdminSignIn).Value;
        var stored = OAuthApplication.Rehydrate(created.Id, created.OrganizationId, created.ClientId, created.Name, created.Type, created.Status, created.GrantTypes, created.RedirectUris, created.AllowedScopes, [], 1, true, mfaRequired: false, systemPurpose: SystemPurposes.AdminSignIn);

        Assert.True(created.MfaRequired);
        Assert.True(stored.MfaRequired);
        Assert.Equal("application.system_managed", stored.SetMfaRequired(false).Error?.Code);
        Assert.True(stored.MfaRequired);
        Assert.True(stored.SetMfaRequired(true).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public void Any_other_application_can_switch_its_second_factor_requirement_both_ways()
    {
        var app = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Web", ApplicationType.Spa, null, Redirect, ["openid"], true).Value;

        Assert.False(app.MfaRequired);
        Assert.True(app.SetMfaRequired(true).IsSuccess);
        Assert.True(app.MfaRequired);
        Assert.True(app.SetMfaRequired(false).IsSuccess);
        Assert.False(app.MfaRequired);
    }

    [Theory]
    [InlineData(ApplicationType.Spa)]
    [InlineData(ApplicationType.Web)]
    [InlineData(ApplicationType.Native)]
    [InlineData(ApplicationType.Mobile)]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-13")]
    public void An_application_that_signs_people_in_cannot_be_registered_with_the_admin_scope(ApplicationType type)
    {
        var result = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Console", type, null, Redirect, ["openid", "admin"], true);

        Assert.True(result.IsFailure);
        Assert.Equal(Reserved, result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-13")]
    public void A_refresh_token_grant_alone_counts_as_signing_people_in()
    {
        var result = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Console", ApplicationType.Spa, ["refresh_token"], null, ["admin"], true);

        Assert.Equal(Reserved, result.Error?.Code);
    }

    [Theory]
    [InlineData(ApplicationType.M2m)]
    [InlineData(ApplicationType.Service)]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-13")]
    public void A_machine_client_may_still_have_the_admin_scope_because_it_acts_only_as_itself(ApplicationType type)
    {
        Assert.True(OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Bot", type, null, null, ["admin"], true).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-13")]
    public void The_admin_scope_cannot_be_added_to_a_sign_in_application_later_and_nothing_changes()
    {
        var app = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Web", ApplicationType.Spa, null, Redirect, ["openid"], true).Value;

        var result = app.Update("Renamed", null, ["openid", "admin"], null);

        Assert.Equal(Reserved, result.Error?.Code);
        Assert.Equal(["openid"], app.AllowedScopes);
        Assert.Equal("Web", app.Name);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-13")]
    public void A_machine_style_web_client_with_the_admin_scope_cannot_start_signing_people_in()
    {
        var app = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Job", ApplicationType.Web, ["client_credentials"], Redirect, ["admin"], true).Value;

        var result = app.Update(null, ["client_credentials", "authorization_code"], null, null);

        Assert.Equal(Reserved, result.Error?.Code);
        Assert.Equal(["client_credentials"], app.GrantTypes);
    }
}
