using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

[Trait("FR", "FR-RLM-009")]
[Trait("AS", "AS-RLM-23")]
public class OwnerRecoveryNoticeTests
{
    private sealed class Contacts(Dictionary<Guid, UserContact> known) : IUserContactStore
    {
        public List<Guid> Organizations { get; } = [];

        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
        {
            Organizations.Add(organizationId);
            return Task.FromResult(known.GetValueOrDefault(userId));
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

    private static EventMessage Requested(Guid recovery, params Guid[] owners) =>
        new(Guid.CreateVersion7(), Org, OrganizationEventTypes.OwnerRecoveryRequested, new EventActor("platform_admin", Guid.CreateVersion7()),
            JsonSerializer.SerializeToElement(new OrganizationOwnerRecoveryRequested(Org, recovery, owners), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Every_owner_with_a_verified_address_is_told_in_their_language_even_when_another_has_none()
    {
        Guid ada = Guid.CreateVersion7(), none = Guid.CreateVersion7(), bob = Guid.CreateVersion7(), recovery = Guid.CreateVersion7();
        var contacts = new Contacts(new() { [ada] = new("ada@example.test", "de"), [bob] = new("bob@example.test", null) });
        var sender = new Sender();
        var message = Requested(recovery, ada, none, bob);
        var consumer = new OwnerRecoveryRequestedConsumer(contacts, sender);

        await consumer.HandleAsync(message, default);

        Assert.Equal(OrganizationEventTypes.OwnerRecoveryRequested, consumer.EventType);
        Assert.Equal([("ada@example.test", "de"), ("bob@example.test", "en")], sender.Sent.Select(s => (s.Recipient, s.Locale)));
        Assert.All(contacts.Organizations, o => Assert.Equal(Org, o));
        Assert.All(sender.Sent, s =>
        {
            Assert.Equal((Org, TemplateKeys.SecurityAlert), (s.OrganizationId, s.TemplateKey));
            Assert.Equal("owner-recovery-requested:" + recovery.ToString("N"), s.DedupeKey);
            Assert.Contains("cancel", s.Variables["event"], StringComparison.OrdinalIgnoreCase);
            // The id tells the owner which request to cancel. No link: a mail alone cannot decide anything (AS-RLM-24).
            Assert.Contains(recovery.ToString(), s.Variables["event"], StringComparison.Ordinal);
            Assert.DoesNotContain("://", s.Variables["event"], StringComparison.Ordinal);
            Assert.Equal(message.OccurredAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture), s.Variables["time"]);
        });
    }

    [Fact]
    public async Task An_event_without_an_organization_is_an_error()
    {
        var consumer = new OwnerRecoveryRequestedConsumer(new Contacts([]), new Sender());
        var message = Requested(Guid.CreateVersion7(), Guid.CreateVersion7()) with { OrganizationId = null };

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleAsync(message, default));
    }
}
