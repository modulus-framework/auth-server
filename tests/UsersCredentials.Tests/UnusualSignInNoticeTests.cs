using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.UsersCredentials.Tests;

/// <summary>FR-AUT-006, AS-AUT-08: the person is mailed once for an unusual sign-in.</summary>
[Trait("FR", "FR-AUT-006")]
[Trait("FR", "FR-SES-004")]
[Trait("AS", "AS-AUT-08")]
public class UnusualSignInNoticeTests
{
    private sealed class Contacts(Guid known) : IUserContactStore
    {
        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<UserContact?>(userId == known ? new("ada@example.test", null) : null);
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

    [Fact]
    public async Task The_person_is_told_without_a_link_or_address()
    {
        var ada = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new UnusualSignInNoticeConsumer(new Contacts(ada), sender);
        Task HandleAsync(Guid user) => consumer.HandleAsync(
            new EventMessage(Guid.CreateVersion7(), Guid.CreateVersion7(), consumer.EventType, new EventActor("user", user),
                JsonSerializer.SerializeToElement(new UnusualSignIn(user), JsonSerializerOptions.Web), "corr", new DateTimeOffset(2027, 1, 2, 10, 30, 0, TimeSpan.Zero)),
            default);

        await HandleAsync(ada);
        await HandleAsync(Guid.CreateVersion7()); // no address: nothing to send

        var mail = Assert.Single(sender.Sent);
        Assert.Equal((TemplateKeys.SecurityAlert, "ada@example.test"), (mail.TemplateKey, mail.Recipient));
        Assert.DoesNotContain(mail.Variables.Values, v => v.Contains("://", StringComparison.Ordinal));
    }
}
