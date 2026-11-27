using System.Diagnostics;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Modules.UsersCredentials.Tests;

/// <summary>FR-USR-003, ADR-004: passwords are Argon2id, never below m=19 MiB, t=2, p=1; hashes stored before still verify and are replaced at the next login.</summary>
public class Argon2PasswordHashingTests
{
    private const string Password = "correct-horse-battery";
    private const int FloorKiB = 19456;

    // Computed with BouncyCastle 2.7.0, an implementation independent of the one in use: password below, salt the bytes 0 to 15.
    private const string OtherLibraryPassword = "pässword-from-another-library";
    private const string OtherLibraryHash = "$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI";

    private static Argon2idPasswordHasher Floor() => new(new Argon2Options { MemoryKiB = FloorKiB, Iterations = 2 });

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_new_hash_is_argon2id_with_the_configured_cost_salted_and_verifies_only_its_password()
    {
        var hasher = new Argon2idPasswordHasher(new Argon2Options());

        var first = await hasher.HashAsync(Password, default);
        var second = await hasher.HashAsync(Password, default);

        Assert.Matches(@"^\$argon2id\$v=19\$m=65536,t=3,p=1\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}$", first);
        Assert.NotEqual(first, second);
        Assert.Equal("argon2id", hasher.Algorithm);
        Assert.True(await hasher.VerifyAsync(first, Password, default));
        Assert.False(await hasher.VerifyAsync(first, Password + "x", default));
        Assert.False(hasher.NeedsRehash(first));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_hash_made_by_another_argon2_library_verifies()
    {
        Assert.True(await Floor().VerifyAsync(OtherLibraryHash, OtherLibraryPassword, default));
        Assert.False(await Floor().VerifyAsync(OtherLibraryHash, "password-from-another-library", default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_hash_stored_before_argon2_still_verifies_and_is_due_for_replacement()
    {
        var old = new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password);

        Assert.True(await Floor().VerifyAsync(old, Password, default));
        Assert.False(await Floor().VerifyAsync(old, Password + "x", default));
        Assert.True(Floor().NeedsRehash(old));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData(FloorKiB + 1024, 2, true)]
    [InlineData(FloorKiB, 3, true)]
    [InlineData(FloorKiB, 2, false)]
    public void A_cheaper_argon2_hash_is_due_for_replacement(int configuredKiB, int configuredIterations, bool due) =>
        Assert.Equal(due, new Argon2idPasswordHasher(new Argon2Options { MemoryKiB = configuredKiB, Iterations = configuredIterations }).NeedsRehash(OtherLibraryHash));

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("$argon2id$")]
    [InlineData("$argon2i$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=16$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=2$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgc$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$AAAA")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$!!!!$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=19$m=7,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    [InlineData("$argon2id$v=19$m=19456,t=0,p=1$AAECAwQFBgcICQoLDA0ODw$6hb1MpZSt5uN8Fo+i7a9OVhsDTfyWoQxg1gofzyVBgI")]
    public async Task A_malformed_or_unsupported_hash_never_verifies_and_never_throws(string hash)
    {
        Assert.False(await Floor().VerifyAsync(hash, OtherLibraryPassword, default));
        Assert.True(Floor().NeedsRehash(hash));
    }

    /// <summary>A stored hash decides what verifying it costs, so a cost out of bounds is refused before any of it is paid.</summary>
    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("m=4194304,t=2")]
    [InlineData("m=262145,t=2")]
    [InlineData("m=19456,t=11")]
    [InlineData("m=19456,t=1000000")]
    [InlineData("m=99999999999,t=2")]
    public async Task A_hash_that_asks_for_too_much_work_is_refused_at_once(string cost)
    {
        var started = Stopwatch.GetTimestamp();

        Assert.False(await Floor().VerifyAsync(OtherLibraryHash.Replace("m=19456,t=2", cost, StringComparison.Ordinal), OtherLibraryPassword, default));

        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(500));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData(FloorKiB - 1, 2, 1)]
    [InlineData(FloorKiB, 1, 1)]
    [InlineData(262145, 2, 1)]
    [InlineData(FloorKiB, 11, 1)]
    [InlineData(FloorKiB, 2, 0)]
    public void A_cost_below_the_floor_or_out_of_bounds_cannot_be_configured(int memoryKiB, int iterations, int concurrent) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Argon2idPasswordHasher(new Argon2Options { MemoryKiB = memoryKiB, Iterations = iterations, MaxConcurrent = concurrent }));

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public void By_default_the_cost_is_above_the_floor_and_one_hash_per_processor_runs_at_once()
    {
        var options = new Argon2Options();

        Assert.Equal((65536, 3, Math.Clamp(Environment.ProcessorCount, 1, 256)), (options.MemoryKiB, options.Iterations, options.MaxConcurrent));
    }

    /// <summary>Every hash takes tens of MiB, and anyone can ask for a login: without a limit a flood of them exhausts memory.</summary>
    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("new")]
    [InlineData("argon2")]
    [InlineData("earlier")]
    public async Task No_hashing_starts_without_a_free_place_and_a_waiting_caller_can_give_up(string work)
    {
        using var gate = new SemaphoreSlim(0);
        var hasher = new Argon2idPasswordHasher(new Argon2Options { MemoryKiB = FloorKiB, Iterations = 2 }, gate);
        var old = new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password);
        Task Start(CancellationToken token) => work switch
        {
            "new" => hasher.HashAsync(Password, token),
            "argon2" => hasher.VerifyAsync(OtherLibraryHash, OtherLibraryPassword, token),
            _ => hasher.VerifyAsync(old, Password, token),
        };

        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Start(giveUp.Token));
        var waiting = Start(default);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        gate.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, gate.CurrentCount); // the place was given back
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-01")]
    public async Task The_hash_nothing_matches_costs_what_a_real_one_costs()
    {
        var hasher = new Argon2idPasswordHasher(new Argon2Options());

        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=1$", hasher.UnmatchableHash, StringComparison.Ordinal);
        Assert.False(hasher.NeedsRehash(hasher.UnmatchableHash));
        Assert.False(await hasher.VerifyAsync(hasher.UnmatchableHash, Password, default));
    }
}
