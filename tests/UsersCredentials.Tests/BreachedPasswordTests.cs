using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Synvro.Modules.UsersCredentials.Tests;

/// <summary>The breached-password check (FR-USR-003; owner decisions 2026-11-28, spec 004 section 9): the list file, and what the policy does with it.</summary>
public sealed class BreachedPasswordTests : IDisposable
{
    private const string Good = "a-perfectly-good-password";
    private readonly string _folder = Directory.CreateTempSubdirectory("synvro-breached-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    internal sealed class Fake(params string[] listed) : IBreachedPasswords
    {
        public int Asked;

        public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(listed.Contains(password, StringComparer.Ordinal));
        }
    }

    private sealed class Broken : IBreachedPasswords
    {
        public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken) => throw new BreachedListUnavailableException("gone");
    }

#pragma warning disable CA5350 // SHA-1 is the key of the list's format (Pwned Passwords), not a protection of anything.
    private static string Hash(string password) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
#pragma warning restore CA5350

    private static List<string> Sorted(IEnumerable<string> passwords) => [.. passwords.Select(Hash).Order(StringComparer.Ordinal)];

    private static List<string> Many(int count) => [.. Enumerable.Range(0, count).Select(i => "listed password number " + i)];

    private string Write(string content)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private string Write(IEnumerable<string> lines, string end = "\n", bool lastEnd = true) => Write(string.Join(end, lines) + (lastEnd ? end : string.Empty));

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    [InlineData("\n", true, "")]
    [InlineData("\r\n", true, ":37")]
    [InlineData("\n", false, ":1")]
    [InlineData("\r\n", false, "")]
    public async Task Every_listed_password_is_found_and_no_other(string end, bool lastEnd, string count)
    {
        var passwords = Many(3000);
        using var list = BreachedPasswordList.Open(Write(Sorted(passwords).Select(h => h + count), end, lastEnd));

        foreach (var password in passwords)
        {
            Assert.True(await list.ContainsAsync(password, default), password);
        }

        // Absent ones fall before the first entry, between entries and after the last.
        for (var i = 0; i < 3000; i++)
        {
            Assert.False(await list.ContainsAsync("some other password " + i, default));
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public async Task Entries_with_counts_of_different_lengths_one_line_files_and_lower_case_digits_are_read()
    {
        var passwords = Many(500);
        using var uneven = BreachedPasswordList.Open(Write(Sorted(passwords).Select((h, i) => h + ":" + new string('7', 1 + (i % 15)))));
        foreach (var password in passwords)
        {
            Assert.True(await uneven.ContainsAsync(password, default), password);
        }

        using var one = BreachedPasswordList.Open(Write(Hash(Good).ToLowerInvariant()));
        Assert.True(await one.ContainsAsync(Good, default));
        Assert.False(await one.ContainsAsync(Good + "x", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public async Task The_hash_is_the_sha1_of_the_passwords_utf8_bytes_as_typed()
    {
        // The SHA-1 of "password", as the Pwned Passwords list has it.
        using var known = BreachedPasswordList.Open(Write("5BAA61E4C9B93F3F0682250B6CF8331B7EE68FD8:1\n"));
        Assert.True(await known.ContainsAsync("password", default));
        Assert.False(await known.ContainsAsync("Password", default));
        Assert.False(await known.ContainsAsync("password ", default));

        using var accented = BreachedPasswordList.Open(Write(Hash("pässwörd-ünïcode") + "\n"));
        Assert.True(await accented.ContainsAsync("pässwörd-ünïcode", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public async Task Lookups_at_the_same_time_do_not_disturb_each_other()
    {
        var passwords = Many(2000);
        using var list = BreachedPasswordList.Open(Write(Sorted(passwords)));

        var results = await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => list.ContainsAsync(i % 2 == 0 ? passwords[i] : "absent " + i, default))));

        Assert.All(results.Select((found, i) => (found, i)), r => Assert.Equal(r.i % 2 == 0, r.found));
    }

    public static TheoryData<string, string> Unusable()
    {
        var lines = Sorted(Many(20));
        string Joined(IEnumerable<string> l) => string.Join('\n', l) + "\n";
        return new TheoryData<string, string>
        {
            { "empty", string.Empty },
            { "plain passwords", "password123456\nqwertyuiopas\n" },
            { "too short a hash", lines[0][..39] + "\n" },
            { "too long a hash", lines[0] + "A\n" },
            { "not hexadecimal", "Z" + lines[0][1..] + "\n" },
            { "count that is no number", lines[0] + ":many\n" },
            { "colon without a count", lines[0] + ":\n" },
            { "byte order mark", "\uFEFF" + Joined(lines) },
            { "not in order", Joined([lines[1], lines[0], .. lines.Skip(2)]) },
            { "twice the same", Joined([lines[0], lines[0]]) },
            { "blank line inside", Joined([lines[0], string.Empty, lines[1]]) },
            { "bad last line", Joined(lines) + "tail" },
            { "a very long line", new string('A', 5000) },
        };
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    [MemberData(nameof(Unusable))]
    public void A_file_that_is_not_a_sorted_list_is_refused_naming_the_setting_and_quoting_nothing(string what, string content)
    {
        var path = Write(content);

        var failure = Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(path));

        Assert.Contains("Passwords:BreachedListPath", failure.Message, StringComparison.Ordinal);
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Trim().Length >= 12))
        {
            Assert.False(failure.ToString().Contains(line.Trim()[..12], StringComparison.Ordinal), what);
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    public void A_missing_file_and_a_folder_are_refused()
    {
        foreach (var path in new[] { Path.Combine(_folder, "nothing-here"), _folder })
        {
            Assert.Contains("Passwords:BreachedListPath", Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(path)).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    public void A_file_too_large_to_read_whole_still_has_its_first_last_and_spread_out_lines_checked()
    {
        var lines = Sorted(Many(5000));
        BreachedPasswordList.Open(Write(lines), wholeReadLimit: 0).Dispose();

        Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(Write(["junk", .. lines]), wholeReadLimit: 0));
        Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(Write([.. lines, "junk"]), wholeReadLimit: 0));
        // The two halves the wrong way round: only the lines looked at along the file can show it, as both ends are lines of the format.
        Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(Write([lines[0], .. lines.Skip(2500), .. lines.Take(2500).Skip(1), lines[^1]]), wholeReadLimit: 0));
        // A long run of junk in the middle is met by the spread-out checks.
        Assert.Throws<InvalidOperationException>(() => BreachedPasswordList.Open(Write([.. lines.Take(2000), .. Enumerable.Repeat("junk", 2000), .. lines.Skip(2000)]), wholeReadLimit: 0));
    }

    // ----- AS-USR-53: the rest of a large file is checked after the start -----
    private static List<string> WithTwoNeighboursSwapped(List<string> lines, int at)
    {
        List<string> swapped = [.. lines];
        (swapped[at], swapped[at + 1]) = (swapped[at + 1], swapped[at]);
        return swapped;
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-53")]
    public async Task A_fault_the_sample_missed_is_found_by_the_full_check_and_no_password_is_answered_after_it()
    {
        var passwords = Many(20000);
        using var list = BreachedPasswordList.Open(Write(WithTwoNeighboursSwapped(Sorted(passwords), 7003)), wholeReadLimit: 0);
        Assert.True(list.NeedsFullCheck);
        Assert.False(await list.ContainsAsync("absent", default)); // the start saw nothing wrong

        await Assert.ThrowsAsync<BreachedListUnavailableException>(() => list.CheckAllAsync(default));

        await Assert.ThrowsAsync<BreachedListUnavailableException>(() => list.ContainsAsync("absent", default));
        await Assert.ThrowsAsync<BreachedListUnavailableException>(() => list.ContainsAsync(passwords[0], default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-53")]
    public async Task A_sound_large_file_passes_the_full_check_and_stays_usable()
    {
        var passwords = Many(20000);
        using var list = BreachedPasswordList.Open(Write(Sorted(passwords).Select(h => h + ":3"), "\r\n"), wholeReadLimit: 0);

        await list.CheckAllAsync(default);

        Assert.True(await list.ContainsAsync(passwords[123], default));
        Assert.False(await list.ContainsAsync("absent", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-53")]
    public async Task A_stopped_full_check_says_nothing_about_the_file_and_a_file_read_whole_needs_none()
    {
        var lines = Sorted(Many(200));
        using var whole = BreachedPasswordList.Open(Write(lines));
        Assert.False(whole.NeedsFullCheck);

        using var large = BreachedPasswordList.Open(Write(lines), wholeReadLimit: 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => large.CheckAllAsync(new CancellationToken(canceled: true)));
        Assert.False(await large.ContainsAsync("absent", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    public async Task A_lookup_that_meets_a_fault_the_start_did_not_see_fails_instead_of_answering()
    {
        var passwords = Many(200);
        var lines = Sorted(passwords);
        var path = Write(lines);
        using var list = BreachedPasswordList.Open(path);
        var length = new FileInfo(path).Length;

        // Overwritten in place with something else of the same length.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Write(Encoding.ASCII.GetBytes(new string('x', (int)length)));
        }

        await Assert.ThrowsAsync<BreachedListUnavailableException>(() => list.ContainsAsync(passwords[0], default));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(300)] // longer: what was added would not be searched
    public async Task A_list_whose_size_changes_after_the_start_is_no_longer_searched(int newLines)
    {
        var passwords = Many(200);
        var path = Write(Sorted(passwords));
        using var list = BreachedPasswordList.Open(path);

        // Cut short or added to in place: an answer of "not listed" would be wrong.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.SetLength(newLines * 41);
        }

        await Assert.ThrowsAsync<BreachedListUnavailableException>(() => list.ContainsAsync("absent", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    public async Task Entries_out_of_order_that_a_lookup_meets_stop_it()
    {
        var passwords = Many(4000);
        var lines = Sorted(passwords);
        var path = Write(lines);
        using var list = BreachedPasswordList.Open(path);
        // The same lines the other way round, written over the open file: the size stays. A search sees it at its second step. (Not every disorder can be seen: whole blocks moved
        // about look sorted to a search that stays inside one.)
        File.WriteAllText(path, string.Join('\n', Enumerable.Reverse(lines)) + "\n", new UTF8Encoding(false));
        var failures = 0;
        foreach (var password in passwords.Take(200))
        {
            try
            {
                _ = await list.ContainsAsync(password, default);
            }
            catch (BreachedListUnavailableException)
            {
                failures++;
            }
        }

        Assert.True(failures > 190, $"only {failures} of 200 lookups noticed the order");
    }

    private static Task<Result> CheckAsync(IBreachedPasswords breached, string? password) =>
        new NewPasswordPolicy(breached).CheckAsync(password, "ada@example.test", new Synvro.Modules.OrganizationTenancy.Contracts.OrganizationPasswordRules(12, 5, []), default);

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public async Task The_policy_refuses_a_listed_password_and_keeps_its_other_rules()
    {
        var list = new Fake(Good);

        var refused = await CheckAsync(list, Good);

        Assert.Equal(("user.password_breached", ErrorKind.Validation), (refused.Error.Code, refused.Error.Kind));
        Assert.Contains("data breaches", refused.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Good, refused.Error.Message, StringComparison.Ordinal);
        Assert.True((await CheckAsync(list, Good + "-other")).IsSuccess);
        var asked = list.Asked;
        // A password the other rules refuse is not looked up.
        Assert.Equal("user.password_too_short", (await CheckAsync(list, "short")).Error.Code);
        Assert.Equal("user.password_too_short", (await CheckAsync(list, null)).Error.Code);
        Assert.Equal("user.password_contains_username", (await CheckAsync(list, "ada@example.test-2026")).Error.Code);
        Assert.Equal(asked, list.Asked);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    public async Task The_policy_refuses_a_password_it_cannot_check()
    {
        var refused = await CheckAsync(new Broken(), Good);

        Assert.Equal(("user.password_check_unavailable", ErrorKind.Unavailable), (refused.Error.Code, refused.Error.Kind));
        Assert.Contains("could not be checked", refused.Error.Message, StringComparison.Ordinal);
    }

    private static IBreachedPasswords Registered(string? path)
    {
        var services = new ServiceCollection().AddLogging().AddUsersModule(new BreachedPasswordOptions(path));
        return services.BuildServiceProvider().GetRequiredService<IBreachedPasswords>();
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    [Trait("AS", "AS-USR-32")]
    public async Task The_module_uses_the_configured_list_stops_on_a_bad_one_and_skips_the_check_without_one()
    {
        Assert.IsType<NoBreachedPasswords>(Registered(null));
        Assert.IsType<NoBreachedPasswords>(Registered("   "));
        Assert.True(await Registered(Write(Hash(Good))).ContainsAsync(Good, default));
        // At registration, which is while the host starts, not at the first password.
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUsersModule(new BreachedPasswordOptions(Path.Combine(_folder, "nothing-here"))));
    }
}
