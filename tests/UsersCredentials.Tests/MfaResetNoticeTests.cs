using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.UsersCredentials.Tests;

public class MfaResetNoticeTests
{
    private sealed class Contacts(UserContact? contact) : IUserContactStore
    {
        public (Guid Organization, Guid User)? Asked;

        public Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
        {
            Asked = (organizationId, userId);
            return Task.FromResult(contact);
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

    private static EventMessage Event(Guid user, Guid? id = null, Guid? organization = null) =>
        new(id ?? Guid.CreateVersion7(), organization ?? Org, MfaEventTypes.Reset, new EventActor("organization_admin", Guid.CreateVersion7()), JsonSerializer.SerializeToElement(new MfaReset(user), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task An_administrator_reset_tells_the_user_at_their_verified_address_in_their_language()
    {
        var user = Guid.CreateVersion7();
        var contacts = new Contacts(new UserContact("ada@example.test", "de"));
        var sender = new Sender();
        var message = Event(user);

        await new MfaResetNoticeConsumer(contacts, sender).HandleAsync(message, default);

        Assert.Equal((Org, user), contacts.Asked);
        var sent = Assert.Single(sender.Sent);
        Assert.Equal(TemplateKeys.MfaChange, sent.TemplateKey);
        Assert.Equal("de", sent.Locale);
        Assert.Equal("ada@example.test", sent.Recipient);
        Assert.Equal(Org, sent.OrganizationId);
        Assert.Equal("mfa-reset:" + message.Id.ToString("N"), sent.DedupeKey);
        Assert.Contains("reset", sent.Variables["change"], StringComparison.OrdinalIgnoreCase);
        Assert.True(sent.Variables.ContainsKey("time"));
        Assert.DoesNotContain(user.ToString(), string.Join(' ', sent.Variables.Values), StringComparison.Ordinal); // ids are not put into the mail text
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task A_user_without_a_verified_address_gets_nothing_and_the_event_is_still_consumed()
    {
        var sender = new Sender();

        await new MfaResetNoticeConsumer(new Contacts(null), sender).HandleAsync(Event(Guid.CreateVersion7()), default);

        Assert.Empty(sender.Sent);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task The_language_falls_back_to_english_and_the_same_event_has_the_same_dedupe_key()
    {
        var sender = new Sender();
        var consumer = new MfaResetNoticeConsumer(new Contacts(new UserContact("ada@example.test", null)), sender);
        var message = Event(Guid.CreateVersion7());

        await consumer.HandleAsync(message, default);
        await consumer.HandleAsync(message, default);

        Assert.All(sender.Sent, s => Assert.Equal("en", s.Locale));
        Assert.Single(sender.Sent.Select(s => s.DedupeKey).Distinct());
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task An_event_without_an_organization_is_an_error_not_a_silent_skip()
    {
        var consumer = new MfaResetNoticeConsumer(new Contacts(null), new Sender());
        var message = Event(Guid.CreateVersion7()) with { OrganizationId = null };

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.HandleAsync(message, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Using_a_recovery_code_tells_the_user_once_per_use()
    {
        var user = Guid.CreateVersion7();
        var contacts = new Contacts(new UserContact("ada@example.test", "de"));
        var sender = new Sender();
        var message = Event(user) with { Type = MfaEventTypes.RecoveryCodeUsed, Data = JsonSerializer.SerializeToElement(new MfaRecoveryCodeUsed(user), JsonSerializerOptions.Web) };
        var consumer = new MfaRecoveryCodeNoticeConsumer(contacts, sender);

        await consumer.HandleAsync(message, default);

        Assert.Equal(MfaEventTypes.RecoveryCodeUsed, consumer.EventType);
        Assert.NotEqual(new MfaResetNoticeConsumer(contacts, sender).Consumer, consumer.Consumer);
        Assert.Equal((Org, user), contacts.Asked);
        var sent = Assert.Single(sender.Sent);
        Assert.Equal(TemplateKeys.MfaChange, sent.TemplateKey);
        Assert.Equal("de", sent.Locale);
        Assert.Equal("mfa-recovery-code:" + message.Id.ToString("N"), sent.DedupeKey);
        Assert.Contains("recovery code", sent.Variables["change"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(message.OccurredAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture), sent.Variables["time"]);
    }
}
