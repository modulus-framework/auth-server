using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>FR-APP-008, AS-APP-17 (spec 004 FR-USR-003): the <c>account</c> scope belongs to the organization's Account Portal client alone, for people and for machines alike.</summary>
public class AccountScopeTests
{
    private const string Reserved = "application.account_scope_reserved";
    private static readonly string[] Redirect = ["https://app.example/cb"];

    [Theory]
    [InlineData(ApplicationType.Spa)]
    [InlineData(ApplicationType.Web)]
    [InlineData(ApplicationType.Native)]
    [InlineData(ApplicationType.Mobile)]
    [InlineData(ApplicationType.M2m)]
    [InlineData(ApplicationType.Service)]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public void No_application_an_administrator_registers_may_have_the_account_scope(ApplicationType type)
    {
        var redirects = type is ApplicationType.M2m or ApplicationType.Service ? null : Redirect;

        var result = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Mine", type, null, redirects, ["account"], true);

        Assert.Equal(Reserved, result.Error?.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public void The_account_scope_cannot_be_added_later_and_nothing_changes()
    {
        var app = OAuthApplication.Create(Guid.CreateVersion7(), "c1", "Web", ApplicationType.Spa, null, Redirect, ["openid"], true).Value;

        var result = app.Update("Renamed", null, ["openid", "account"], null);

        Assert.Equal(Reserved, result.Error?.Code);
        Assert.Equal(["openid"], app.AllowedScopes);
        Assert.Equal("Web", app.Name);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public void Not_even_the_admin_sign_in_client_gets_it_and_the_account_portal_client_does()
    {
        var admin = OAuthApplication.Create(Guid.CreateVersion7(), AdminAccess.SignInClientId, "Admin", ApplicationType.Spa, null, Redirect, ["openid", "account"], true, null, SystemPurposes.AdminSignIn);
        var portal = OAuthApplication.Create(Guid.CreateVersion7(), "portal", "Portal", ApplicationType.Web, null, Redirect, ["openid", "account"], true, null, SystemPurposes.AccountPortal);

        Assert.Equal(Reserved, admin.Error?.Code);
        Assert.True(portal.IsSuccess, portal.IsFailure ? portal.Error.Code : null);
    }
}
