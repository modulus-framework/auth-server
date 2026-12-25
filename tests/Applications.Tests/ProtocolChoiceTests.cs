using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>FR-APP-010: PKCE and the ID token signing algorithm of an application.</summary>
public sealed class ProtocolChoiceTests
{
    private static OAuthApplication New(ApplicationType type, string? purpose = null)
    {
        var grants = type is ApplicationType.M2m ? null : (IReadOnlyList<string>)["authorization_code"];
        return OAuthApplication.Create(Guid.CreateVersion7(), "client", "Name", type, grants, type is ApplicationType.M2m ? [] : ["https://app.example.com/cb"], ["openid"], systemPurpose: purpose).Value;
    }

    [Fact]
    [Trait("FR", "FR-APP-010")]
    [Trait("AS", "AS-APP-25")]
    public void A_new_application_requires_pkce_and_signs_with_es256_and_a_web_application_may_choose_otherwise()
    {
        var application = New(ApplicationType.Web);
        Assert.True(application.RequirePkce);
        Assert.Equal("ES256", application.IdTokenSigningAlg);

        Assert.True(application.Choose(requirePkce: false, idTokenSigningAlg: "RS256").IsSuccess);

        Assert.False(application.RequirePkce);
        Assert.Equal("RS256", application.IdTokenSigningAlg);
        Assert.True(application.Choose(null, null).IsSuccess);
        Assert.False(application.RequirePkce);
    }

    [Theory]
    [Trait("FR", "FR-APP-010")]
    [Trait("AS", "AS-APP-26")]
    [InlineData(ApplicationType.Spa)]
    [InlineData(ApplicationType.Native)]
    [InlineData(ApplicationType.Mobile)]
    [InlineData(ApplicationType.M2m)]
    public void Pkce_cannot_be_switched_off_for_public_or_machine_applications(ApplicationType type)
    {
        var application = New(type);

        var result = application.Choose(requirePkce: false, idTokenSigningAlg: null);

        Assert.Equal("application.pkce_required", result.Error.Code);
        Assert.True(application.RequirePkce);
    }

    [Theory]
    [Trait("FR", "FR-APP-010")]
    [Trait("AS", "AS-APP-26")]
    [InlineData("HS256")]
    [InlineData("none")]
    [InlineData("rs256")]
    [InlineData("")]
    public void Only_es256_and_rs256_can_be_chosen(string algorithm)
    {
        var application = New(ApplicationType.Web);

        Assert.Equal("application.signing_alg_invalid", application.Choose(null, algorithm).Error.Code);
        Assert.Equal("ES256", application.IdTokenSigningAlg);
    }

    [Fact]
    [Trait("FR", "FR-APP-010")]
    [Trait("AS", "AS-APP-26")]
    public void The_platforms_own_applications_cannot_be_changed()
    {
        var application = New(ApplicationType.Web, SystemPurposes.AccountPortal);

        Assert.Equal("application.system_managed", application.Choose(false, null).Error.Code);
        Assert.Equal("application.system_managed", application.Choose(null, "RS256").Error.Code);
    }
}
