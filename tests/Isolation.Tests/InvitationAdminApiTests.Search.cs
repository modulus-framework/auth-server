using System.Net;
using System.Net.Http.Json;

namespace Synvro.Isolation.Tests;

/// <summary>Searching and filtering the user list (FR-USR-001, AS-USR-01 without its load target).</summary>
public sealed partial class InvitationAdminApiTests
{
    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-01")]
    public async Task The_user_list_is_narrowed_by_a_beginning_and_a_status_within_the_organization()
    {
        var a = Client("ia");
        var tag = "s" + Guid.NewGuid().ToString("N")[..8];
        foreach (var (username, mail) in new[] { (tag + "_ann", "zed-" + tag), (tag + "xbob", "bob-" + tag), (tag + "%cat", "cat-" + tag) })
        {
            await a.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/users", new { username, email = $"{mail}@mail.example" });
        }

        async Task<string[]> FindAsync(string query)
        {
            var body = await JsonAsync(await a.GetAsync($"/admin/v1/organizations/{OrgA}/users?limit=200&{query}"));
            return [.. body.GetProperty("items").EnumerateArray().Select(u => u.GetProperty("username").GetString()!).Order(StringComparer.Ordinal)];
        }

        Assert.Equal(3, (await FindAsync($"q={tag.ToUpperInvariant()}")).Length);
        // The wildcards of the database are ordinary characters.
        Assert.Equal([tag + "_ann"], await FindAsync($"q={tag}_"));
        Assert.Equal([tag + "%cat"], await FindAsync($"q={tag}%25"));
        Assert.Equal([tag + "_ann"], await FindAsync($"q=zed-{tag}"));
        Assert.Equal([tag + "xbob"], await FindAsync($"email=BOB-{tag}"));
        Assert.Empty(await FindAsync($"q={tag}&status=Suspended"));
        Assert.Equal(3, (await FindAsync($"q={tag}&status=Pending")).Length);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await a.GetAsync($"/admin/v1/organizations/{OrgA}/users?status=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await a.GetAsync($"/admin/v1/organizations/{OrgA}/users?q={new string('a', 101)}")).StatusCode);

        // A page cursor keeps working with a filter.
        var first = await JsonAsync(await a.GetAsync($"/admin/v1/organizations/{OrgA}/users?limit=2&q={tag}"));
        var rest = await FindAsync($"q={tag}&cursor={first.GetProperty("nextCursor").GetString()}");
        Assert.Single(rest);
    }
}
