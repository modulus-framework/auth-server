using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

public partial class LoginIntegrationTests
{
    /// <summary>Changes the stored password right after the login has read it, as a password reset that commits during that login does.</summary>
    private sealed class ResetDuringLogin(ILoginStore inner, Func<Task> reset) : ILoginStore
    {
        public async Task<LoginRecord?> FindAsync(Guid organizationId, string identifier, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var record = await inner.FindAsync(organizationId, identifier, browsers, now, cancellationToken);
            await reset();
            return record;
        }

        public Task RecordRejectedAsync(Guid organizationId, Guid? userId, string failure, CancellationToken cancellationToken) => inner.RecordRejectedAsync(organizationId, userId, failure, cancellationToken);

        public Task RecordFailureAsync(Guid organizationId, Guid userId, byte[]? browser, int attempts, DateTimeOffset? lockedUntil, CancellationToken cancellationToken) =>
            inner.RecordFailureAsync(organizationId, userId, browser, attempts, lockedUntil, cancellationToken);

        public Task RecordSuccessAsync(Guid organizationId, Guid userId, byte[]? browser, PasswordRehash? rehash, DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.RecordSuccessAsync(organizationId, userId, browser, rehash, now, cancellationToken);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task Saving_a_password_again_at_login_never_brings_back_a_password_that_was_replaced_meanwhile()
    {
        var org = Guid.CreateVersion7();
        var username = "una-" + Guid.NewGuid().ToString("N")[..6];
        var id = await SeedUserAsync(org, username, hash: new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password));
        var replaced = new Pbkdf2PasswordHasher(new Pbkdf2Options(2000)).Hash("the-new-password-after-reset");
        var store = new ResetDuringLogin(new PostgresLoginStore(pg.App), () => ExecAsync("UPDATE users.password_credentials SET hash = @h WHERE user_id = @id", ("h", replaced), ("id", id)));

        await new PasswordAuthenticator(store, new Pbkdf2PasswordHasher(new Pbkdf2Options(2000)), TimeProvider.System).AuthenticateAsync(org, username, Password, null, default);

        Assert.Equal(replaced, await ScalarAsync("SELECT hash FROM users.password_credentials WHERE user_id = @id", ("id", id)));
        Assert.Equal("pbkdf2-sha256", await ScalarAsync("SELECT algorithm FROM users.password_credentials WHERE user_id = @id", ("id", id)));
    }
}
