using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Tests;

/// <summary>FR-FED-006, AS-FED-08: what a claim mapper may write.</summary>
[Trait("FR", "FR-FED-006")]
[Trait("AS", "AS-FED-08")]
public sealed class ClaimMapperTests
{
    [Fact]
    public void A_custom_attribute_may_be_mapped_once()
    {
        var mappers = ClaimMapper.Validate([new("department", "department", "sync-on-login"), new("https://idp.example/claims/cost", "cost_centre", null)]);

        Assert.True(mappers.IsSuccess);
        Assert.Equal(["sync-on-login", "import"], mappers.Value.Select(m => m.Mode));
    }

    [Theory]
    [InlineData("x", "username", "import")]
    [InlineData("x", "email", "import")]
    [InlineData("x", "email_verified", "import")]
    [InlineData("x", "status", "import")]
    [InlineData("x", "roles", "import")]
    [InlineData("x", "groups", "import")]
    [InlineData("x", "Department", "import")]
    [InlineData("x", "1st", "import")]
    [InlineData("", "department", "import")]
    [InlineData("two words", "department", "import")]
    [InlineData("x", "department", "always")]
    public void A_protected_or_malformed_target_is_refused(string claim, string attribute, string mode) =>
        Assert.Equal("idp.mapper_invalid", ClaimMapper.Validate([new(claim, attribute, mode)]).Error.Code);

    [Fact]
    public void Two_mappers_for_one_attribute_and_too_many_mappers_are_refused()
    {
        Assert.True(ClaimMapper.Validate([new("a", "x", null), new("b", "x", null)]).IsFailure);
        Assert.True(ClaimMapper.Validate([.. Enumerable.Range(0, ClaimMapper.Max + 1).Select(i => new ClaimMapperInput("c", "a" + i, null))]).IsFailure);
        Assert.True(ClaimMapper.Validate(null).IsFailure);
        Assert.Empty(ClaimMapper.Validate([]).Value);
    }
}
