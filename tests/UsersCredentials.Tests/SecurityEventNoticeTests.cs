using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

[Trait("FR", "FR-AUD-005")]
[Trait("AS", "AS-AUD-07")]
public class SecurityEventNoticeTests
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
    private static readonly DateTimeOffset At = new(2027, 1, 15, 10, 30, 0, TimeSpan.Zero);

    private static EventMessage Raised(string type, DateTimeOffset at, string subject = "subject-id") =>
        new(Guid.CreateVersion7(), Org, AuditEventTypes.SecurityEventRaised, new EventActor("system", null),
            JsonSerializer.SerializeToElement(new SecurityEventRaised(Guid.CreateVersion7(), type, "high", subject), JsonSerializerOptions.Web), "corr", at);

    [Theory]
    [InlineData("login_failure_burst", "failed sign-ins")]
    [InlineData("refresh_reuse_detected", "refresh token")]
    [InlineData("key_revoked", "signing key was revoked")]
    public async Task Each_security_admin_with_a_verified_address_is_told_what_happened_without_ids_or_links(string type, string wording)
    {
        Guid ada = Guid.CreateVersion7(), none = Guid.CreateVersion7();
        var sender = new Sender();

        await new SecurityEventNoticeConsumer(new Admins(ada, none), new Contacts(new() { [ada] = new("ada@example.test", null) }), sender).HandleAsync(Raised(type, At), default);

        var mail = Assert.Single(sender.Sent);
        Assert.Equal((Org, TemplateKeys.SecurityAlert, "ada@example.test", "en"), (mail.OrganizationId, mail.TemplateKey, mail.Recipient, mail.Locale));
        Assert.Contains(wording, mail.Variables["event"], StringComparison.Ordinal);
        Assert.Equal("2027-01-15 10:30:00Z", mail.Variables["time"]);
        Assert.DoesNotContain(mail.Variables.Values, v => v.Contains("://", StringComparison.Ordinal) || v.Contains("subject-id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_person_gets_one_mail_of_a_type_in_an_hour_and_another_type_or_hour_has_its_own_key()
    {
        var admin = Guid.CreateVersion7();
        var sender = new Sender();
        var consumer = new SecurityEventNoticeConsumer(new Admins(admin), new Contacts(new() { [admin] = new("ada@example.test", null) }), sender);

        await consumer.HandleAsync(Raised("key_revoked", At), default);
        await consumer.HandleAsync(Raised("key_revoked", At.AddMinutes(20), "other"), default);
        await consumer.HandleAsync(Raised("login_failure_burst", At), default);
        await consumer.HandleAsync(Raised("key_revoked", At.AddHours(1)), default);

        var keys = sender.Sent.Select(s => s.DedupeKey).ToList();
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal(3, keys.Distinct().Count());
    }
}
