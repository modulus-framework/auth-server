using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.UsersCredentials.Tests;

/// <summary>The lockout emails (FR-USR-004; owner decision 2026-11-27, spec 004 section 9).</summary>
public class LockoutNoticeTests
{
    private sealed class Contacts(UserContact? contact) : IUserContactStore
    {
        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(contact);
    }

    private sealed class Notices(bool answer = true) : ILockoutNoticeStore
    {
        public List<(Guid Organization, Guid User, string Type, Guid Event, DateTimeOffset At)> Claims { get; } = [];

        public Task<bool> ClaimAsync(Guid organizationId, Guid userId, string lockType, Guid eventId, DateTimeOffset lockedAt, CancellationToken cancellationToken)
        {
            Claims.Add((organizationId, userId, lockType, eventId, lockedAt));
            return Task.FromResult(answer);
        }
    }

    private sealed class Sender : INotificationSender
    {
        public List<NotificationRequest> Sent { get; } = [];

        public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(true);
        }
    }

    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();
    private static readonly Contacts Ada = new(new UserContact("ada@example.test", "de"));

    private static EventMessage Event(string type, object data) =>
        new(Guid.CreateVersion7(), Org, type, new EventActor("anonymous", null), JsonSerializer.SerializeToElement(data, data.GetType(), JsonSerializerOptions.Web), "corr-1", new DateTimeOffset(2026, 11, 27, 10, 15, 0, TimeSpan.Zero));

    private static EventMessage LockEvent(string lockType) => lockType == "second_step"
        ? Event(MfaEventTypes.Locked, new MfaLocked(User))
        : Event(UserEventTypes.UserLocked, new UserLocked(User, lockType));

    private static IIntegrationEventConsumer ConsumerFor(string lockType, IUserContactStore contacts, ILockoutNoticeStore notices, INotificationSender sender) => lockType == "second_step"
        ? new SecondStepLockNoticeConsumer(contacts, notices, sender)
        : new PasswordLockNoticeConsumer(contacts, notices, sender);

    private static async Task<(NotificationRequest Sent, EventMessage Message, Notices Notices)> SendAsync(string lockType)
    {
        var message = LockEvent(lockType);
        var notices = new Notices();
        var sender = new Sender();
        var consumer = ConsumerFor(lockType, Ada, notices, sender);
        Assert.Equal(message.Type, consumer.EventType);
        await consumer.HandleAsync(message, default);
        return (Assert.Single(sender.Sent), message, notices);
    }

    [Theory]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    [InlineData("account_password", "wrong passwords were entered for your account")]
    [InlineData("known_browser_password", "in a browser that has signed in to your account before")]
    [InlineData("second_step", "wrong codes were entered at the second sign-in step")]
    public async Task Each_lock_is_told_to_the_users_verified_address_with_what_to_do_and_no_address_or_link(string lockType, string what)
    {
        var (sent, message, notices) = await SendAsync(lockType);

        Assert.Equal(TemplateKeys.SecurityAlert, sent.TemplateKey);
        Assert.Equal((Org, "ada@example.test", "de"), (sent.OrganizationId, sent.Recipient, sent.Locale));
        Assert.Equal(["event", "time"], sent.Variables.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(message.OccurredAt.ToString("u", CultureInfo.InvariantCulture), sent.Variables["time"]);
        var text = sent.Variables["event"];
        Assert.Contains(what, text, StringComparison.Ordinal);
        Assert.Contains("administrator", text, StringComparison.Ordinal);
        Assert.Contains("reset", text, StringComparison.OrdinalIgnoreCase);
        // The system template adds " at {time}." after this.
        Assert.EndsWith("The lock started", text, StringComparison.Ordinal);
        Assert.DoesNotContain("://", text, StringComparison.Ordinal);
        Assert.DoesNotContain("www.", text, StringComparison.Ordinal);
        Assert.DoesNotContain(User.ToString(), text, StringComparison.Ordinal);
        Assert.Equal("lockout:" + message.Id.ToString("N"), sent.DedupeKey);
        Assert.Equal((Org, User, lockType, message.Id, message.OccurredAt), Assert.Single(notices.Claims));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public async Task Only_the_second_step_email_says_that_someone_is_already_past_the_password()
    {
        Assert.Contains("someone has your password or an open session of yours", (await SendAsync("second_step")).Sent.Variables["event"], StringComparison.Ordinal);
        Assert.DoesNotContain("someone has your password", (await SendAsync("account_password")).Sent.Variables["event"], StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-28")]
    [InlineData("account_password")]
    [InlineData("second_step")]
    public async Task Nothing_is_sent_when_the_user_was_told_about_this_type_of_lock_recently(string lockType)
    {
        var notices = new Notices(answer: false);
        var sender = new Sender();

        await ConsumerFor(lockType, Ada, notices, sender).HandleAsync(LockEvent(lockType), default);

        Assert.Single(notices.Claims);
        Assert.Empty(sender.Sent);
    }

    [Theory]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-29")]
    [InlineData("account_password")]
    [InlineData("second_step")]
    public async Task A_user_without_a_verified_address_gets_nothing_and_uses_up_no_notice(string lockType)
    {
        var notices = new Notices();
        var sender = new Sender();

        await ConsumerFor(lockType, new Contacts(null), notices, sender).HandleAsync(LockEvent(lockType), default);

        Assert.Empty(notices.Claims);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    public async Task An_unknown_type_of_lock_or_an_event_without_an_organization_is_an_error_not_a_silent_skip()
    {
        var consumer = new PasswordLockNoticeConsumer(Ada, new Notices(), new Sender());

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleAsync(LockEvent("something_new"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleAsync(LockEvent("account_password") with { OrganizationId = null }, default));
    }
}
