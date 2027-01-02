using System.Net;

namespace Synvro.Isolation.Tests;

/// <summary>A sign-in from a browser or network not used before is told apart (FR-AUT-006, FR-SES-004; AS-AUT-08, AS-SES-06).</summary>
public sealed partial class LoginIntegrationTests
{
    [Fact]
    [Trait("FR", "FR-AUT-006")]
    [Trait("FR", "FR-SES-004")]
    [Trait("AS", "AS-AUT-08")]
    [Trait("AS", "AS-SES-06")]
    public async Task Only_a_browser_or_network_not_used_before_is_unusual_and_never_the_first_sign_in()
    {
        var org = Guid.CreateVersion7();
        var id = await SeedUserAsync(org, "unusual-" + Guid.NewGuid().ToString("N")[..8]);
        var home = IPAddress.Parse("198.51.100.7");
        var sameNetwork = IPAddress.Parse("::ffff:198.51.100.200");
        var elsewhere = IPAddress.Parse("203.0.113.9");

        var first = await Browsers().CompleteSignInAsync(org, id, null, home, default);
        Assert.False(first.Unusual);
        var again = await Browsers().CompleteSignInAsync(org, id, first.Cookie, sameNetwork, default);
        Assert.False(again.Unusual);
        var moved = await Browsers().CompleteSignInAsync(org, id, again.Cookie, elsewhere, default);
        Assert.True(moved.Unusual);
        var returned = await Browsers().CompleteSignInAsync(org, id, moved.Cookie, home, default);
        Assert.False(returned.Unusual);
        var otherBrowser = await Browsers().CompleteSignInAsync(org, id, null, home, default);
        Assert.True(otherBrowser.Unusual);

        // Each unusual one left its audit record and the event that tells the person, and nothing of the address.
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.unusual_sign_in'", ("o", org)));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload::text LIKE '%user.sign_in.new_device%'", ("o", org)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text LIKE '%203.0.113%'", ("o", org)));
    }
}
