using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

[Trait("FR", "FR-CNS-002")]
public sealed class ConsentModeTests
{
    private static Synvro.BuildingBlocks.Domain.Result<OAuthApplication> Create(bool firstParty, string? mode) =>
        OAuthApplication.Create(Guid.NewGuid(), "c1", "App", ApplicationType.Spa, null, ["https://app.example/cb"], ["openid"], firstParty, consentMode: mode);

    [Theory]
    [InlineData(true, null, "implicit")]
    [InlineData(false, null, "required")]
    [InlineData(true, "required", "required")]
    [InlineData(false, "explicit-every-time", "explicit-every-time")]
    public void The_mode_defaults_by_first_party_and_can_be_chosen(bool firstParty, string? mode, string expected) =>
        Assert.Equal(expected, Create(firstParty, mode).Value.ConsentMode);

    [Theory]
    [InlineData(false, "implicit")]
    [InlineData(true, "never")]
    [InlineData(true, "")]
    public void Implicit_is_for_first_party_only_and_unknown_modes_are_refused(bool firstParty, string mode) =>
        Assert.Equal("application.consent_mode_invalid", Create(firstParty, mode).Error.Code);

    [Fact]
    public void Losing_first_party_ends_implicit_but_keeps_every_time_and_a_refused_change_changes_nothing()
    {
        var app = Create(true, null).Value;
        Assert.True(app.Update(null, null, null, false).IsSuccess);
        Assert.Equal("required", app.ConsentMode);
        Assert.Equal("application.consent_mode_invalid", app.Update("Other", null, null, null, "implicit").Error.Code);
        Assert.Equal("App", app.Name);

        var strict = Create(false, "explicit-every-time").Value;
        Assert.True(strict.Update(null, null, null, true).IsSuccess);
        Assert.Equal("explicit-every-time", strict.ConsentMode);
    }
}
