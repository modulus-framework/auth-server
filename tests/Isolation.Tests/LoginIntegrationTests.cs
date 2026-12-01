using Npgsql;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Password login on a real database: organization isolation, atomic lockout counters, rehash (FR-AUT-001, FR-USR-004, FR-USR-003, Constitution I).</summary>
[Collection("postgres")]
public partial class LoginIntegrationTests(PostgresFixture pg)
{
    private const string Password = "correct-horse-battery";
    private static readonly Pbkdf2PasswordHasher Hasher = new(new Pbkdf2Options(1000));

    private PasswordAuthenticator Authenticator(Pbkdf2Options? options = null) =>
        new(new PostgresLoginStore(pg.App), new Pbkdf2PasswordHasher(options ?? new Pbkdf2Options(1000)), TimeProvider.System);

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private async Task<Guid> SeedUserAsync(Guid org, string username, string status = "Active", bool emailVerified = true, string? hash = null)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @org, @u, @s, 'Ada')", ("id", id), ("org", org), ("u", username), ("s", status));
        await ExecAsync(
            "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @org, @id, @mail, @mail, true, CASE WHEN @v THEN now() END)",
            ("e", Guid.CreateVersion7()), ("org", org), ("id", id), ("mail", $"{username}@mail.example"), ("v", emailVerified));
        await ExecAsync("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES (@id, @org, @h, 'pbkdf2-sha256')", ("id", id), ("org", org), ("h", hash ?? Hasher.Hash(Password)));
        return id;
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task A_user_logs_in_by_username_or_verified_email_in_their_own_organization()
    {
        var org = Guid.CreateVersion7();
        var id = await SeedUserAsync(org, "ada-" + Guid.NewGuid().ToString("N")[..6]);
        var username = await ScalarAsync("SELECT username FROM users.users WHERE id = @id", ("id", id));

        Assert.Equal(id, (await Authenticator().AuthenticateAsync(org, username.ToUpperInvariant(), Password, null, default)).Value.UserId);
        Assert.Equal(id, (await Authenticator().AuthenticateAsync(org, $"{username}@mail.example", Password, null, default)).Value.UserId);
        Assert.NotEqual("", await ScalarAsync("SELECT coalesce(last_login_at::text, '') FROM users.users WHERE id = @id", ("id", id)));
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("Category", "Isolation")]
    public async Task A_user_of_one_organization_cannot_log_in_to_another()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7();
        var username = "pat-" + Guid.NewGuid().ToString("N")[..6];
        await SeedUserAsync(orgA, username);

        var result = await Authenticator().AuthenticateAsync(orgB, username, Password, null, default);

        Assert.Equal("authn.invalid_credentials", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task An_unverified_email_cannot_be_used_to_log_in()
    {
        var org = Guid.CreateVersion7();
        var username = "kim-" + Guid.NewGuid().ToString("N")[..6];
        await SeedUserAsync(org, username, emailVerified: false);

        Assert.True((await Authenticator().AuthenticateAsync(org, $"{username}@mail.example", Password, null, default)).IsFailure);
        Assert.True((await Authenticator().AuthenticateAsync(org, username, Password, null, default)).IsSuccess);
    }

    [Theory]
    [Trait("FR", "FR-AUT-001")]
    [InlineData("Pending")]
    [InlineData("Suspended")]
    [InlineData("Deleted")]
    public async Task A_user_who_is_not_active_cannot_log_in(string status)
    {
        var org = Guid.CreateVersion7();
        var username = "lee-" + Guid.NewGuid().ToString("N")[..6];
        await SeedUserAsync(org, username, status);

        Assert.True((await Authenticator().AuthenticateAsync(org, username, Password, null, default)).IsFailure);
    }

    // AS-USR-09: five failures lock the account in the database; the right password is then refused.
    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-09")]
    public async Task Five_failures_lock_the_account_and_a_success_after_the_lock_would_reset_it()
    {
        var org = Guid.CreateVersion7();
        var username = "sam-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username);
        var sut = Authenticator();

        for (var i = 0; i < 5; i++)
        {
            Assert.True((await sut.AuthenticateAsync(org, username, "wrong-password-123", null, default)).IsFailure);
        }

        Assert.Equal("5", await ScalarAsync("SELECT failed_attempts FROM users.password_credentials WHERE user_id = @id", ("id", id)));
        Assert.Equal("true", await ScalarAsync("SELECT (locked_until > now() + interval '14 minutes')::text FROM users.users WHERE id = @id", ("id", id)));
        Assert.True((await sut.AuthenticateAsync(org, username, Password, null, default)).IsFailure);

        await ExecAsync("UPDATE users.users SET locked_until = now() - interval '1 minute' WHERE id = @id", ("id", id));
        Assert.True((await sut.AuthenticateAsync(org, username, Password, null, default)).IsSuccess);
        Assert.Equal("0", await ScalarAsync("SELECT failed_attempts FROM users.password_credentials WHERE user_id = @id", ("id", id)));
        Assert.Equal("", await ScalarAsync("SELECT coalesce(locked_until::text, '') FROM users.users WHERE id = @id", ("id", id)));
    }

    // Parallel guesses cannot undercount (atomic increment).
    [Fact]
    [Trait("FR", "FR-USR-004")]
    public async Task Parallel_failures_are_all_counted()
    {
        var org = Guid.CreateVersion7();
        var username = "ray-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username);
        var sut = Authenticator();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => sut.AuthenticateAsync(org, username, "wrong-password-123", null, default)));

        Assert.True(int.Parse(await ScalarAsync("SELECT failed_attempts FROM users.password_credentials WHERE user_id = @id", ("id", id)), System.Globalization.CultureInfo.InvariantCulture) >= 12);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_cheaper_hash_is_upgraded_at_login()
    {
        var org = Guid.CreateVersion7();
        var username = "ivy-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username, hash: new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password));

        Assert.True((await Authenticator(new Pbkdf2Options(2000)).AuthenticateAsync(org, username, Password, null, default)).IsSuccess);

        Assert.StartsWith("$pbkdf2-sha256$i=2000$", await ScalarAsync("SELECT hash FROM users.password_credentials WHERE user_id = @id", ("id", id)), StringComparison.Ordinal);
        Assert.True((await Authenticator(new Pbkdf2Options(2000)).AuthenticateAsync(org, username, Password, null, default)).IsSuccess);
    }

    // Expiry counts from when the password was set; converting its stored hash sets no password.
    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-45")]
    public async Task Converting_a_stored_hash_keeps_the_time_the_password_was_set()
    {
        var org = Guid.CreateVersion7();
        var username = "uma-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username);
        await ExecAsync("UPDATE users.password_credentials SET changed_at = now() - interval '100 days' WHERE user_id = @id", ("id", id));
        var before = await ScalarAsync("SELECT changed_at::text FROM users.password_credentials WHERE user_id = @id", ("id", id));

        Assert.True((await Authenticator(new Pbkdf2Options(2000)).AuthenticateAsync(org, username, Password, null, default)).IsSuccess);

        Assert.StartsWith("$pbkdf2-sha256$i=2000$", await ScalarAsync("SELECT hash FROM users.password_credentials WHERE user_id = @id", ("id", id)), StringComparison.Ordinal);
        Assert.Equal(before, await ScalarAsync("SELECT changed_at::text FROM users.password_credentials WHERE user_id = @id", ("id", id)));
    }

    // FR-USR-003, ADR-004: a PBKDF2 password stored before Argon2id still signs in, and that sign-in replaces it.
    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_password_stored_before_argon2_is_replaced_by_argon2id_at_login()
    {
        var org = Guid.CreateVersion7();
        var username = "ola-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username);
        using var hasher = new Argon2idPasswordHasher(new Argon2Options { MemoryKiB = Argon2Options.MinMemoryKiB, Iterations = Argon2Options.MinIterations });
        var sut = new PasswordAuthenticator(new PostgresLoginStore(pg.App), hasher, TimeProvider.System);

        Assert.True((await sut.AuthenticateAsync(org, username, Password, null, default)).IsSuccess);

        var stored = await ScalarAsync("SELECT hash FROM users.password_credentials WHERE user_id = @id", ("id", id));
        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", stored, StringComparison.Ordinal);
        Assert.Equal("argon2id", await ScalarAsync("SELECT algorithm FROM users.password_credentials WHERE user_id = @id", ("id", id)));
        Assert.True((await sut.AuthenticateAsync(org, username, Password, null, default)).IsSuccess);
        Assert.Equal(stored, await ScalarAsync("SELECT hash FROM users.password_credentials WHERE user_id = @id", ("id", id)));
    }
}
