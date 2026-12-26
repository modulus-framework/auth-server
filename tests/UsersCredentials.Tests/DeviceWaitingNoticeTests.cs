using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

/// <summary>FR-SES-009, AS-SES-13: a registration left waiting is told to the person and to those who can approve it (AB-24).</summary>
[Trait("FR", "FR-SES-009")]
[Trait("AS", "AS-SES-13")]
public class DeviceWaitingNoticeTests
{
    private sealed class Admins(params Guid[] ids) : ISecurityAdminDirectory
    {
        public Task<IReadOnlyList<Guid>> UsersToAlertAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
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
    private static readonly Guid Person = Guid.CreateVersion7();
    private static readonly Guid Admin = Guid.CreateVersion7();
    private static readonly DateTimeOffset At = new(2027, 1, 15, 10, 30, 0, TimeSpan.Zero);

    private readonly Sender _sender = new();

    private Task HandleAsync(DateTimeOffset at, bool waiting = true, Guid? person = null, params Guid[] admins) =>
        new DeviceWaitingNoticeConsumer(
                new Admins(admins.Length > 0 ? admins : [Admin]),
                new Contacts(new() { [Person] = new("grace@example.test", "de"), [Admin] = new("ada@example.test", null) }),
                _sender)
            .HandleAsync(
                new EventMessage(Guid.CreateVersion7(), Org, "device.enrollment_requested", new EventActor("user", person ?? Person),
                    JsonSerializer.SerializeToElement(new DeviceChanged(Guid.CreateVersion7(), person ?? Person, waiting), JsonSerializerOptions.Web), "corr", at),
                default);

    [Fact]
    public async Task The_person_and_the_approvers_are_told_without_ids_names_or_links()
    {
        await HandleAsync(At);

        Assert.Equal(["grace@example.test", "ada@example.test"], _sender.Sent.Select(s => s.Recipient));
        Assert.All(_sender.Sent, s => Assert.Equal((Org, TemplateKeys.SecurityAlert, "2027-01-15 10:30:00Z"), (s.OrganizationId, s.TemplateKey, s.Variables["time"])));
        Assert.Contains("If you are not signing in", _sender.Sent[0].Variables["event"], StringComparison.Ordinal);
        Assert.Contains("audit log", _sender.Sent[1].Variables["event"], StringComparison.Ordinal);
        Assert.DoesNotContain(_sender.Sent.SelectMany(s => s.Variables.Values), v => v.Contains("://", StringComparison.Ordinal) || v.Contains(Person.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_registration_that_is_not_waiting_is_not_told()
    {
        await HandleAsync(At, waiting: false);

        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Repeated_requests_cost_each_recipient_one_mail_an_hour()
    {
        await HandleAsync(At);
        await HandleAsync(At.AddMinutes(20));
        await HandleAsync(At.AddMinutes(25), person: Guid.CreateVersion7());
        await HandleAsync(At.AddHours(1));

        Assert.Equal(2, _sender.Sent.Where(s => s.Recipient == "grace@example.test").Select(s => s.DedupeKey).Distinct().Count());
        Assert.Equal(2, _sender.Sent.Where(s => s.Recipient == "ada@example.test").Select(s => s.DedupeKey).Distinct().Count());
    }

    [Fact]
    public async Task An_approver_who_is_the_person_is_told_once_as_the_person()
    {
        await HandleAsync(At, admins: Person);

        Assert.Equal("grace@example.test", Assert.Single(_sender.Sent).Recipient);
    }
}
