using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Modules.UsersCredentials.Tests;

public class IdentityTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private const string GoodPassword = "correct-horse-battery";

    private sealed class Store : IUserStore
    {
        public Task<bool> IsAwaitingApprovalAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> HasPasswordAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RequirePasswordChangeAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public List<NewUser> Added { get; } = [];
        public bool Taken { get; set; }
        public Task<bool> AddAsync(NewUser user, CancellationToken ct) => AddInPlatformScopeAsync(user, ct);

        public Task<User?> FindAsync(Guid userId, CancellationToken ct) => Task.FromResult<User?>(null);

        public Task SetStatusAsync(Guid userId, UserStatus status, string reason, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> UnlockAsync(Guid userId, string reason, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> UpdateProfileAsync(Guid userId, int expectedVersion, string? displayName, string? locale, string? timezone, string attributesJson, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> AddInPlatformScopeAsync(NewUser user, CancellationToken ct)
        {
            if (Taken) { return Task.FromResult(false); }
            Added.Add(user);
            return Task.FromResult(true);
        }
    }

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];
        public Task EnqueueAsync(EventEnvelope e, CancellationToken ct) { Events.Add(e); return Task.CompletedTask; }
    }

    private sealed class SystemActor : ICurrentActor { public EventActor Actor { get; } = new("system", null); }

    private sealed class Clock : IClock { public DateTimeOffset UtcNow { get; } = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero); }

    private sealed class Corr : ICorrelationContext { public string Id => "corr-u"; }

    private sealed class Passwords(int platformMinimum) : IOrganizationPasswordPolicy
    {
        public Task<int?> ExpiryDaysAsync(Guid organizationId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public int PlatformMinimumLength => platformMinimum;

        // Setup runs before the Platform Organization can be read by another connection, so its settings must not be asked for.
        public Task<int> MinimumLengthAsync(Guid organizationId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OrganizationPasswordRules> RulesAsync(Guid organizationId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static readonly string[] PlatformNames = ["platform", "Platform"];

    private static (PlatformIdentityService Sut, Store Store, Outbox Outbox) Make(int platformMinimum = 12, IBreachedPasswords? breached = null)
    {
        var store = new Store();
        var outbox = new Outbox();
        return (new PlatformIdentityService(store, null! /* only the address lookup reads */, new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)), new Passwords(platformMinimum), new NewPasswordPolicy(breached ?? new Synvro.Modules.UsersCredentials.Infrastructure.NoBreachedPasswords()), outbox, new Clock(), new SystemActor(), new Corr()), store, outbox);
    }

    // FR-USR-003: hashes are self-describing, salted and never the plain password.
    [Fact]
    [Trait("FR", "FR-USR-003")]
    public void A_password_hash_verifies_only_the_right_password_and_is_salted()
    {
        var hasher = new Pbkdf2PasswordHasher(new Pbkdf2Options(1000));
        var a = hasher.Hash(GoodPassword);
        var b = hasher.Hash(GoodPassword);

        Assert.NotEqual(a, b);
        Assert.DoesNotContain(GoodPassword, a, StringComparison.Ordinal);
        Assert.StartsWith("$pbkdf2-sha256$i=1000$", a, StringComparison.Ordinal);
        Assert.True(hasher.Verify(a, GoodPassword));
        Assert.False(hasher.Verify(a, GoodPassword + "x"));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("$pbkdf2-sha256$i=abc$AAAA$AAAA")]
    [InlineData("$bcrypt$x")]
    public void A_malformed_hash_never_verifies(string hash) =>
        Assert.False(new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Verify(hash, GoodPassword));

    // FR-USR-003 / ADR-004: raising the cost marks existing hashes for rehash on the next login.
    [Fact]
    [Trait("FR", "FR-USR-003")]
    public void A_hash_below_the_configured_cost_needs_rehash()
    {
        var old = new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(GoodPassword);
        Assert.True(new Pbkdf2PasswordHasher(new Pbkdf2Options(2000)).NeedsRehash(old));
        Assert.False(new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).NeedsRehash(old));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public void The_default_cost_meets_the_owasp_floor() => Assert.True(new Pbkdf2Options().Iterations >= 600_000);

    [Theory]
    [Trait("FR", "FR-USR-001")]
    [InlineData("Admin@Example.COM", "admin@example.com")]
    [InlineData("  a@b.io ", "a@b.io")]
    public void Emails_are_normalised(string input, string expected) => Assert.Equal(expected, EmailAddress.Parse(input).Value.Normalized);

    [Theory]
    [Trait("FR", "FR-USR-001")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("@example.com")]
    [InlineData("a@")]
    [InlineData("a@b@c.io")]
    public void Invalid_emails_are_rejected(string? input) => Assert.Equal("user.email_invalid", EmailAddress.Parse(input).Error.Code);

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("short", "user.password_too_short")]
    [InlineData("admin-admin@example.com", "user.password_contains_username")]
    public void The_password_policy_rejects_weak_passwords(string password, string code) =>
        Assert.Equal(code, PasswordPolicy.Check(password, "admin-admin@example.com", PasswordPolicy.MinLength).Error.Code);

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    [InlineData("welcome-to-acme-bank-1")] // the slug
    [InlineData("ACMEBANKING-is-great-1")] // the name without its spaces, in another case
    [InlineData("i love acme banking 99")] // the name as written
    public void A_password_that_contains_the_organizations_slug_or_name_is_refused(string password) =>
        Assert.Equal("user.password_contains_organization_name", PasswordPolicy.Check(password, "ada@example.test", 12, ["acme-bank", "Acme Banking"]).Error.Code);

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    [InlineData("banking-on-it-1234567", "acme-bank", "Acme Banking")] // one word of the name is not the name
    [InlineData("an-ibm-sized-password", "x-1", "IBM")] // fewer than 4 characters would refuse far too much
    [InlineData("abc-is-fine-here-12345", "zz-top-co", "A B C")] // 3 characters once the spaces are gone
    public void A_single_word_of_the_name_and_very_short_names_are_allowed(string password, string slug, string name) =>
        Assert.True(PasswordPolicy.Check(password, "ada@example.test", 12, [slug, name]).IsSuccess);

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    public async Task The_first_owners_password_may_not_contain_the_platforms_name()
    {
        var (sut, store, _) = Make();

        var result = await sut.CreateOwnerAsync(Org, "owner@example.com", "Olive Owner", "my-Platform-secret-99", PlatformNames, default);

        Assert.Equal("user.password_contains_organization_name", result.Error.Code);
        Assert.Empty(store.Added);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    public async Task The_first_owners_password_meets_the_platforms_minimum_length()
    {
        var (sut, store, _) = Make(platformMinimum: 30);

        var result = await sut.CreateOwnerAsync(Org, "owner@example.com", "Olive Owner", GoodPassword, PlatformNames, default);

        Assert.Equal("user.password_too_short", result.Error.Code);
        Assert.Empty(store.Added);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public async Task The_first_owners_password_must_not_be_on_the_breached_list()
    {
        var (sut, store, _) = Make(breached: new BreachedPasswordTests.Fake(GoodPassword));

        var result = await sut.CreateOwnerAsync(Org, "owner@example.com", "Olive Owner", GoodPassword, PlatformNames, default);

        Assert.Equal("user.password_breached", result.Error.Code);
        Assert.Empty(store.Added);
    }

    // A user may have no email address; the username then stands in the "must not contain" rule.
    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-06")]
    [InlineData("a-perfectly-good-password", "ada.lovelace", null)]
    [InlineData("xx-Ada.Lovelace-xx-2026", "ada.lovelace", "user.password_contains_username")]
    [InlineData("a-perfectly-good-password", "al", null)]
    public void The_password_policy_works_for_a_user_without_an_email_address(string password, string username, string? code)
    {
        var result = PasswordPolicy.Check(password, username, PasswordPolicy.MinLength);

        Assert.Equal(code, result.IsFailure ? result.Error.Code : null);
    }

    // FR-PLT-002 via the identity port: the owner is Active, has a verified primary email and a hashed password.
    [Fact]
    [Trait("FR", "FR-PLT-002")]
    public async Task The_first_owner_is_created_active_with_a_hashed_password()
    {
        var (sut, store, outbox) = Make();
        var result = await sut.CreateOwnerAsync(Org, "Owner@Example.com", "Olive Owner", GoodPassword, PlatformNames, default);

        Assert.True(result.IsSuccess);
        var added = Assert.Single(store.Added);
        Assert.Equal(result.Value, added.User.Id);
        Assert.Equal(UserStatus.Active, added.User.Status);
        Assert.True(added.EmailVerified);
        Assert.Equal("owner@example.com", added.EmailNormalized);
        Assert.StartsWith("$pbkdf2-sha256$", added.PasswordHash, StringComparison.Ordinal);
        Assert.DoesNotContain(GoodPassword, added.PasswordHash!, StringComparison.Ordinal);
        var evt = Assert.Single(outbox.Events);
        Assert.Equal(UserEventTypes.UserCreated, evt.Type);
        Assert.DoesNotContain(GoodPassword, System.Text.Json.JsonSerializer.Serialize(evt.Data), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    public async Task A_weak_owner_password_is_rejected_and_nothing_is_stored()
    {
        var (sut, store, outbox) = Make();
        var result = await sut.CreateOwnerAsync(Org, "o@example.com", "O", "short", PlatformNames, default);

        Assert.Equal("user.password_too_short", result.Error.Code);
        Assert.Empty(store.Added);
        Assert.Empty(outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    public async Task A_taken_email_is_a_conflict()
    {
        var (sut, store, _) = Make();
        store.Taken = true;
        var result = await sut.CreateOwnerAsync(Org, "o@example.com", "O", GoodPassword, PlatformNames, default);

        Assert.Equal("user.email_taken", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
    }

    // FR-PLT-003: an invited administrator exists as Pending, with no password and an unverified email.
    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task An_invited_user_is_pending_without_a_credential()
    {
        var (sut, store, outbox) = Make();
        var result = await sut.InviteAsync(Org, "new@example.com", default);

        Assert.True(result.IsSuccess);
        var added = Assert.Single(store.Added);
        Assert.Equal(UserStatus.Pending, added.User.Status);
        Assert.False(added.EmailVerified);
        Assert.Null(added.PasswordHash);
        Assert.Single(outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task An_invalid_invitation_email_is_rejected()
    {
        var (sut, store, _) = Make();
        Assert.Equal("user.email_invalid", (await sut.InviteAsync(Org, "nope", default)).Error.Code);
        Assert.Empty(store.Added);
    }

    [Theory]
    [InlineData(UserStatus.Active, true)]
    [InlineData(UserStatus.Pending, false)]
    [InlineData(UserStatus.Suspended, false)]
    [InlineData(UserStatus.Deleted, false)]
    [Trait("FR", "FR-USR-001")]
    public void Only_an_active_user_can_be_suspended(UserStatus from, bool allowed)
    {
        var result = new User(Guid.CreateVersion7(), Org, "sam", null, from).Suspend();

        Assert.Equal(allowed, result.IsSuccess);
        if (allowed) { Assert.Equal(UserStatus.Suspended, result.Value.Status); }
    }

    [Theory]
    [InlineData(UserStatus.Suspended, true)]
    [InlineData(UserStatus.Active, false)]
    [InlineData(UserStatus.Archived, false)]
    [Trait("FR", "FR-USR-001")]
    [InlineData(UserStatus.Inactive, true)]
    public void Only_a_suspended_or_inactive_user_can_be_reactivated(UserStatus from, bool allowed)
    {
        var result = new User(Guid.CreateVersion7(), Org, "sam", null, from).Reactivate();

        Assert.Equal(allowed, result.IsSuccess);
    }

    [Theory]
    [InlineData(UserStatus.Active, UserStatus.Inactive, "deactivate")]
    [InlineData(UserStatus.Pending, UserStatus.Archived, "archive")]
    [InlineData(UserStatus.Suspended, UserStatus.Archived, "archive")]
    [InlineData(UserStatus.Archived, UserStatus.Inactive, "restore")]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-02")]
    public void Lifecycle_transitions_follow_the_state_machine(UserStatus from, UserStatus to, string action)
    {
        var result = Apply(new User(Guid.CreateVersion7(), Org, "sam", null, from), action);

        Assert.True(result.IsSuccess);
        Assert.Equal(to, result.Value.Status);
    }

    [Theory]
    [InlineData(UserStatus.Suspended, "deactivate")]
    [InlineData(UserStatus.Pending, "deactivate")]
    [InlineData(UserStatus.Archived, "archive")]
    [InlineData(UserStatus.Deleted, "archive")]
    [InlineData(UserStatus.Active, "restore")]
    [InlineData(UserStatus.Deleted, "restore")]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-02")]
    public void Other_transitions_are_conflicts(UserStatus from, string action)
    {
        var result = Apply(new User(Guid.CreateVersion7(), Org, "sam", null, from), action);

        Assert.True(result.IsFailure);
        Assert.Equal("user.invalid_transition", result.Error.Code);
    }

    private static Result<User> Apply(User user, string action) => action switch
    {
        "deactivate" => user.Deactivate(),
        "archive" => user.Archive(),
        _ => user.Restore(),
    };
}
