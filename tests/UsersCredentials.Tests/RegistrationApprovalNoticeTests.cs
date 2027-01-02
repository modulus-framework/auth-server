using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.UsersCredentials.Tests;

/// <summary>FR-USR-002, AS-USR-03: a person is mailed when their account waits for approval and when it is approved.</summary>
[Trait("FR", "FR-USR-002")]
[Trait("AS", "AS-USR-03")]
public class RegistrationApprovalNoticeTests
{
    private sealed class Contacts(Guid known) : IUserContactStore
    {
        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<UserContact?>(userId == known ? new("ada@example.test", "de") : null);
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

    [Theory]
    [InlineData(UserEventTypes.RegistrationWaiting, "has to approve")]
    [InlineData(UserEventTypes.RegistrationApproved, "You can sign in now")]
    public async Task The_person_is_told_without_a_link(string type, string says)
    {
        var ada = Guid.CreateVersion7();
        var sender = new Sender();
        IIntegrationEventConsumer consumer = type == UserEventTypes.RegistrationWaiting
            ? new RegistrationWaitingNoticeConsumer(new Contacts(ada), sender)
            : new RegistrationApprovedNoticeConsumer(new Contacts(ada), sender);
        Task HandleAsync(Guid user) => consumer.HandleAsync(
            new EventMessage(Guid.CreateVersion7(), Guid.CreateVersion7(), type, new EventActor("user", user),
                JsonSerializer.SerializeToElement(new UserRegistrationStep(user), JsonSerializerOptions.Web), "corr", new DateTimeOffset(2027, 1, 2, 10, 30, 0, TimeSpan.Zero)),
            default);

        await HandleAsync(ada);
        await HandleAsync(Guid.CreateVersion7()); // no verified address: nothing to send

        Assert.Equal(type, consumer.EventType);
        var mail = Assert.Single(sender.Sent);
        Assert.Equal((TemplateKeys.AccountNotice, "ada@example.test", "de"), (mail.TemplateKey, mail.Recipient, mail.Locale));
        Assert.Contains(says, mail.Variables["event"], StringComparison.Ordinal);
        Assert.Equal("2027-01-02 10:30:00Z", mail.Variables["time"]);
        Assert.DoesNotContain(mail.Variables.Values, v => v.Contains("://", StringComparison.Ordinal));
    }

    private sealed class Admins(params Guid[] ids) : ISecurityAdminDirectory
    {
        public Task<IReadOnlyList<Guid>> UsersToAlertAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

    [Fact]
    [Trait("AS", "AS-USR-55")]
    public async Task The_security_administrators_are_told_at_most_once_an_hour_and_not_who()
    {
        var admin = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new RegistrationApprovalRequestConsumer(new Admins(admin), new Contacts(admin), sender);
        Task HandleAsync(int hour, int minute) => consumer.HandleAsync(
            new EventMessage(Guid.CreateVersion7(), Guid.CreateVersion7(), UserEventTypes.RegistrationWaiting, new EventActor("user", Guid.CreateVersion7()),
                JsonSerializer.SerializeToElement(new UserRegistrationStep(Guid.CreateVersion7()), JsonSerializerOptions.Web), "corr", new DateTimeOffset(2027, 1, 2, hour, minute, 0, TimeSpan.Zero)),
            default);

        await HandleAsync(10, 5);
        await HandleAsync(10, 50);
        await HandleAsync(11, 5);

        Assert.Equal(UserEventTypes.RegistrationWaiting, consumer.EventType);
        Assert.All(sender.Sent, m => Assert.Equal((TemplateKeys.SecurityAlert, "ada@example.test"), (m.TemplateKey, m.Recipient)));
        // The sender drops a repeated key, so the two of one hour are one mail.
        Assert.Equal(2, sender.Sent.Select(m => m.DedupeKey).Distinct().Count());
        Assert.Equal(sender.Sent[0].DedupeKey, sender.Sent[1].DedupeKey);
        Assert.All(sender.Sent, m => Assert.DoesNotContain(m.Variables.Values, v => v.Contains('@', StringComparison.Ordinal) || v.Contains("://", StringComparison.Ordinal)));
    }
}
