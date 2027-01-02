using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

/// <summary>FR-SES-015, AS-SES-33: the owners hear of a request to reset their device lock, and of the reset.</summary>
[Trait("FR", "FR-SES-015")]
[Trait("AS", "AS-SES-33")]
public class DevicePolicyResetNoticeTests
{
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

    [Fact]
    public async Task Every_owner_with_an_address_is_told_of_the_request_and_of_the_change()
    {
        var organization = Guid.CreateVersion7();
        var (ada, grace, silent) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var request = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new DevicePolicyResetNoticeConsumer(
            new Owners(ada, grace, silent), new Contacts(new() { [ada] = new("ada@example.test", null), [grace] = new("grace@example.test", "de") }), sender);
        Task HandleAsync(bool completed) => consumer.HandleAsync(
            new EventMessage(Guid.CreateVersion7(), organization, "device.policy_reset", new EventActor("platform_admin", Guid.CreateVersion7()),
                JsonSerializer.SerializeToElement(new DevicePolicyResetChanged(request, completed), JsonSerializerOptions.Web), "corr", new DateTimeOffset(2027, 1, 15, 10, 30, 0, TimeSpan.Zero)),
            default);

        await HandleAsync(false);
        await HandleAsync(true);

        Assert.Equal(["ada@example.test", "grace@example.test", "ada@example.test", "grace@example.test"], sender.Sent.Select(s => s.Recipient));
        Assert.Equal(4, sender.Sent.Select(s => s.DedupeKey).Distinct().Count());
        Assert.Contains("has been asked", sender.Sent[0].Variables["event"], StringComparison.Ordinal);
        Assert.Contains("no longer enforced", sender.Sent[2].Variables["event"], StringComparison.Ordinal);
        Assert.DoesNotContain(sender.Sent.SelectMany(s => s.Variables.Values), v => v.Contains("://", StringComparison.Ordinal) || v.Contains(request.ToString(), StringComparison.Ordinal));
    }
}
