using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Known browsers on a real database (FR-USR-004, gap G-18; owner decision 2026-11-27, spec 004 section 9): wrong passwords from elsewhere cannot lock out a browser that has completed a
/// sign-in, and such a browser gets no more than its own five tries.
/// </summary>
public partial class LoginIntegrationTests
{
    private const string WrongPassword = "wrong-password-123";

    private PostgresKnownBrowsers Browsers() => new(pg.App, TimeProvider.System);

    private async Task<(Guid Org, string Username, Guid Id)> SeedAsync(string prefix)
    {
        var org = Guid.CreateVersion7();
        var username = prefix + "-" + Guid.NewGuid().ToString("N")[..8];
        return (org, username, await SeedUserAsync(org, username));
    }

    private async Task<bool> TryAsync(Guid org, string username, string password, string? browser) =>
        (await Authenticator().AuthenticateAsync(org, username, password, browser, default)).IsSuccess;

    private async Task FailAsync(Guid org, string username, string? browser, int times = 5)
    {
        for (var i = 0; i < times; i++)
        {
            Assert.False(await TryAsync(org, username, WrongPassword, browser));
        }
    }

    private Task<string> AccountAsync(Guid id) => ScalarAsync(
        "SELECT c.failed_attempts || ' ' || coalesce((u.locked_until > now())::text, 'unlocked') FROM users.users u JOIN users.password_credentials c ON c.user_id = u.id WHERE u.id = @id", ("id", id));

    private Task<string> KnownCountAsync(Guid id) => ScalarAsync("SELECT count(*) FROM users.known_browsers WHERE user_id = @id", ("id", id));

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-24")]
    public async Task A_known_browser_signs_in_while_strangers_keep_the_account_locked_and_the_lock_stays()
    {
        var (org, username, id) = await SeedAsync("nia");
        var mine = await Browsers().RememberAsync(org, id, null, default);
        await FailAsync(org, username, browser: null);
        Assert.Equal("5 true", await AccountAsync(id));
        Assert.False(await TryAsync(org, username, Password, null));

        Assert.True(await TryAsync(org, username, Password, mine));

        // My signing in gave the strangers nothing back: the lock and its count are as they were.
        Assert.Equal("5 true", await AccountAsync(id));
        Assert.False(await TryAsync(org, username, Password, null));
        // A value that was never given out is a stranger's.
        Assert.False(await TryAsync(org, username, Password, new string('A', mine.Length)));
        Assert.False(await TryAsync(org, username, Password, "garbage..=;" + new string('x', 5000)));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-24")]
    public async Task Without_a_lock_in_force_a_sign_in_from_a_known_browser_resets_the_accounts_count_as_any_sign_in_does()
    {
        var (org, username, id) = await SeedAsync("oli");
        var mine = await Browsers().RememberAsync(org, id, null, default);
        await FailAsync(org, username, browser: null, times: 3);

        Assert.True(await TryAsync(org, username, Password, mine));

        Assert.Equal("0 unlocked", await AccountAsync(id));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-25")]
    public async Task A_known_browser_has_five_tries_of_its_own_and_none_of_the_accounts_after_them()
    {
        var (org, username, id) = await SeedAsync("pia");
        var mine = await Browsers().RememberAsync(org, id, null, default);

        await FailAsync(org, username, mine);

        // Locked for this browser, the right password included, although the account itself is untouched: no second set of tries through it.
        Assert.False(await TryAsync(org, username, Password, mine));
        Assert.Equal("0 unlocked", await AccountAsync(id));
        Assert.Equal("5 true", await ScalarAsync("SELECT failed_attempts || ' ' || (locked_until > now() + interval '14 minutes' AND locked_until < now() + interval '16 minutes')::text FROM users.known_browsers WHERE user_id = @id", ("id", id)));
        Assert.True(await TryAsync(org, username, Password, null));

        // It ends by itself, and a sign-in then starts the browser's count again.
        await ExecAsync("UPDATE users.known_browsers SET locked_until = now() - interval '1 minute' WHERE user_id = @id", ("id", id));
        Assert.True(await TryAsync(org, username, Password, mine));
        Assert.Equal("0 ", await ScalarAsync("SELECT failed_attempts || ' ' || coalesce(locked_until::text, '') FROM users.known_browsers WHERE user_id = @id", ("id", id)));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-25")]
    public async Task Wrong_passwords_that_arrive_together_from_a_known_browser_are_all_counted()
    {
        var (org, username, id) = await SeedAsync("quin");
        var mine = await Browsers().RememberAsync(org, id, null, default);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => TryAsync(org, username, WrongPassword, mine)));

        var counted = int.Parse(await ScalarAsync("SELECT failed_attempts FROM users.known_browsers WHERE user_id = @id", ("id", id)), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(counted, 5, 12);
        Assert.False(await TryAsync(org, username, Password, mine));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-25")]
    [Trait("Category", "Isolation")]
    public async Task A_browser_known_for_one_account_is_a_stranger_to_every_other_account_and_organization()
    {
        var (org, mineName, mineId) = await SeedAsync("rae");
        var otherName = "sol-" + Guid.NewGuid().ToString("N")[..8];
        var otherId = await SeedUserAsync(org, otherName);
        var elsewhere = Guid.CreateVersion7();
        await SeedUserAsync(elsewhere, mineName);
        var cookie = await Browsers().RememberAsync(org, mineId, null, default);

        await FailAsync(org, otherName, browser: null);
        await FailAsync(elsewhere, mineName, browser: null);

        Assert.False(await TryAsync(org, otherName, Password, cookie));
        Assert.False(await TryAsync(elsewhere, mineName, Password, cookie));
        // Its wrong passwords at another account count against that account, as a stranger's do.
        await ExecAsync("UPDATE users.users SET locked_until = NULL WHERE id = @id", ("id", otherId));
        await ExecAsync("UPDATE users.password_credentials SET failed_attempts = 0 WHERE user_id = @id", ("id", otherId));
        await FailAsync(org, otherName, cookie);
        Assert.Equal("5 true", await AccountAsync(otherId));

        // One browser can be known for both: the second keeps the first.
        var both = await Browsers().RememberAsync(org, otherId, cookie, default);
        await FailAsync(org, mineName, browser: null);
        Assert.True(await TryAsync(org, mineName, Password, both));
        await ExecAsync("UPDATE users.users SET locked_until = now() + interval '15 minutes' WHERE id = @id", ("id", otherId));
        Assert.True(await TryAsync(org, otherName, Password, both));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-26")]
    public async Task A_browser_stays_known_for_ninety_days_from_its_last_sign_in_with_a_new_value_each_time()
    {
        var (org, username, id) = await SeedAsync("tao");
        var first = await Browsers().RememberAsync(org, id, null, default);
        await ExecAsync("UPDATE users.known_browsers SET expires_at = now() + interval '1 day' WHERE user_id = @id", ("id", id));

        var second = await Browsers().RememberAsync(org, id, first, default);

        Assert.NotEqual(first, second);
        Assert.Equal("1", await KnownCountAsync(id));
        Assert.Equal("true", await ScalarAsync("SELECT (expires_at BETWEEN now() + interval '89 days 23 hours' AND now() + interval '90 days 1 hour')::text FROM users.known_browsers WHERE user_id = @id", ("id", id)));
        // Neither the value nor any part of the cookie is stored: only its hash.
        Assert.Equal("32", await ScalarAsync("SELECT octet_length(token_hash) FROM users.known_browsers WHERE user_id = @id", ("id", id)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.known_browsers b WHERE strpos(b::text, @v) > 0", ("v", second)));

        await FailAsync(org, username, browser: null);
        Assert.False(await TryAsync(org, username, Password, first)); // replaced
        Assert.True(await TryAsync(org, username, Password, second));
        await ExecAsync("UPDATE users.known_browsers SET expires_at = now() - interval '1 minute' WHERE user_id = @id", ("id", id));
        Assert.False(await TryAsync(org, username, Password, second)); // lapsed
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-26")]
    public async Task One_account_keeps_twenty_browsers_and_one_browser_five_accounts()
    {
        var (org, username, id) = await SeedAsync("uma");
        var oldest = await Browsers().RememberAsync(org, id, null, default);
        for (var i = 0; i < 20; i++)
        {
            await Browsers().RememberAsync(org, id, null, default);
        }

        Assert.Equal("20", await KnownCountAsync(id));
        await FailAsync(org, username, browser: null);
        Assert.False(await TryAsync(org, username, Password, oldest));

        string? shared = null;
        var accounts = new List<(string Name, Guid Id)>();
        for (var i = 0; i < 6; i++)
        {
            var name = $"vic{i}-" + Guid.NewGuid().ToString("N")[..8];
            accounts.Add((name, await SeedUserAsync(org, name)));
            shared = await Browsers().RememberAsync(org, accounts[i].Id, shared, default);
        }

        Assert.True(shared!.Length < 300, "the cookie must stay small");
        foreach (var (name, account) in accounts)
        {
            await ExecAsync("UPDATE users.users SET locked_until = now() + interval '15 minutes' WHERE id = @id", ("id", account));
            Assert.Equal(account != accounts[0].Id, await TryAsync(org, name, Password, shared));
        }
    }
}
