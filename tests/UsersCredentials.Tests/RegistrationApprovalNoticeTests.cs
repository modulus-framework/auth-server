using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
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
}
