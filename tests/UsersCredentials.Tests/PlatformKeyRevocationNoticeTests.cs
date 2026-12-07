using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

[Trait("FR", "FR-KEY-004")]
[Trait("AS", "AS-KEY-18")]
public class PlatformKeyRevocationNoticeTests
{
    private sealed class Contacts(Dictionary<Guid, UserContact> known) : IUserContactStore
    {
        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(known.GetValueOrDefault(userId));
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

    private static EventMessage Requested(Guid approval, DateTimeOffset expires, params Guid[] owners) =>
        new(Guid.CreateVersion7(), Org, KeyEventTypes.PlatformRevocationRequested, new EventActor("platform_admin", Guid.CreateVersion7()),
            JsonSerializer.SerializeToElement(new PlatformKeyRevocationRequested(approval, "kid-1", expires, owners), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Each_other_owner_with_a_verified_address_is_told_without_a_link_or_a_reason()
    {
        Guid ada = Guid.CreateVersion7(), none = Guid.CreateVersion7(), approval = Guid.CreateVersion7();
        var sender = new Sender();
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var consumer = new PlatformKeyRevocationRequestedConsumer(new Contacts(new() { [ada] = new("ada@example.test", "de") }), sender);

        await consumer.HandleAsync(Requested(approval, expires, ada, none), default);

        Assert.Equal(KeyEventTypes.PlatformRevocationRequested, consumer.EventType);
        var mail = Assert.Single(sender.Sent);
        Assert.Equal(("ada@example.test", "de", TemplateKeys.SecurityAlert, Org), (mail.Recipient, mail.Locale, mail.TemplateKey, mail.OrganizationId));
        Assert.Equal("platform-key-revocation:" + approval.ToString("N"), mail.DedupeKey);
        Assert.Contains("kid-1", mail.Variables["event"], StringComparison.Ordinal);
        Assert.Contains(approval.ToString(), mail.Variables["event"], StringComparison.Ordinal);
        Assert.Contains(expires.ToString("u", System.Globalization.CultureInfo.InvariantCulture), mail.Variables["event"], StringComparison.Ordinal);
        Assert.DoesNotContain("://", mail.Variables["event"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nobody_is_mailed_when_the_requester_is_the_only_owner()
    {
        var sender = new Sender();

        await new PlatformKeyRevocationRequestedConsumer(new Contacts([]), sender).HandleAsync(Requested(Guid.CreateVersion7(), DateTimeOffset.UtcNow), default);

        Assert.Empty(sender.Sent);
    }
}
