using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

[Trait("FR", "FR-RLM-012")]
[Trait("AS", "AS-RLM-43")]
public class OrganizationDeletionNoticeTests
{
    private sealed class Schedule(ScheduledOrganizationDeletion? pending) : IOrganizationDeletionSchedule
    {
        public Task<ScheduledOrganizationDeletion?> FindAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(pending);
    }

    private sealed class Owners(params Guid[] ids) : IOrganizationOwnerDirectory
    {
        public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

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
    private static readonly DateTimeOffset Due = new(2027, 1, 15, 10, 30, 0, TimeSpan.Zero);

    private static EventMessage Changed(string from, string to) =>
        new(Guid.CreateVersion7(), Org, OrganizationEventTypes.StatusChanged, new EventActor("platform_admin", Guid.CreateVersion7()),
            JsonSerializer.SerializeToElement(new OrganizationStatusChanged(Org, from, to, "a reason the mail must not repeat"), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Each_owner_with_a_verified_address_is_told_the_earliest_date_of_erasure_without_a_link_or_the_reason()
    {
        Guid ada = Guid.CreateVersion7(), none = Guid.CreateVersion7(), bob = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new OrganizationDeletionNoticeConsumer(
            new Schedule(new("Acme", Due)), new Owners(ada, none, bob), new Contacts(new() { [ada] = new("ada@example.test", "de"), [bob] = new("bob@example.test", null) }), sender);

        await consumer.HandleAsync(Changed("Archived", "PendingDeletion"), default);

        Assert.Equal([("ada@example.test", "de"), ("bob@example.test", "en")], sender.Sent.Select(s => (s.Recipient, s.Locale)));
        Assert.All(sender.Sent, s =>
        {
            Assert.Equal((Org, TemplateKeys.OrganizationDeletion), (s.OrganizationId, s.TemplateKey));
            Assert.Equal("Acme", s.Variables["organization.name"]);
            Assert.Equal("2027-01-15 10:30:00Z", s.Variables["erase_not_before"]);
            Assert.DoesNotContain(s.Variables.Values, v => v.Contains("://", StringComparison.Ordinal) || v.Contains("reason", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task One_deletion_has_one_key_however_often_it_is_delivered_and_a_later_deletion_has_another()
    {
        var owner = Guid.CreateVersion7();
        var sender = new Sender();
        async Task NoticeAsync(DateTimeOffset due) => await new OrganizationDeletionNoticeConsumer(
            new Schedule(new("Acme", due)), new Owners(owner), new Contacts(new() { [owner] = new("ada@example.test", null) }), sender).HandleAsync(Changed("Archived", "PendingDeletion"), default);

        await NoticeAsync(Due);
        await NoticeAsync(Due); // another event id, the same deletion: restored and deleted again before the first was handled
        await NoticeAsync(Due.AddDays(3));

        Assert.Equal(sender.Sent[0].DedupeKey, sender.Sent[1].DedupeKey);
        Assert.NotEqual(sender.Sent[0].DedupeKey, sender.Sent[2].DedupeKey);
    }

    [Theory]
    [InlineData("PendingDeletion", "Archived", true)]
    [InlineData("Active", "Suspended", true)]
    [InlineData("Archived", "PendingDeletion", false)] // restored, or erasing, by the time it is handled
    public async Task Nothing_is_sent_for_another_change_or_once_no_deletion_is_pending(string from, string to, bool pending)
    {
        var owner = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new OrganizationDeletionNoticeConsumer(
            new Schedule(pending ? new("Acme", Due) : null), new Owners(owner), new Contacts(new() { [owner] = new("ada@example.test", null) }), sender);

        await consumer.HandleAsync(Changed(from, to), default);

        Assert.Empty(sender.Sent);
    }
}
