using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The security email after a user changed their password (FR-USR-003, AS-USR-35).</summary>
public partial class LoginIntegrationTests
{
    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-35")]
    public async Task A_password_change_event_queues_one_security_email_to_the_verified_address()
    {
        var (org, username, id) = await SeedAsync("vic");
        var sender = new Sender();
        var consumer = new PasswordChangedNoticeConsumer(new PostgresUserContactStore(pg.App), sender);
        var message = new EventMessage(Guid.CreateVersion7(), org, UserEventTypes.PasswordChanged, new EventActor("user", id), JsonSerializer.SerializeToElement(new UserPasswordChanged(id), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

        await consumer.HandleAsync(message, default);

        var mail = Assert.Single(sender.Sent);
        Assert.Equal($"{username}@mail.example", mail.Recipient);
        Assert.Contains("The password of your account was changed", mail.Variables["event"], StringComparison.Ordinal);
        Assert.Contains("your other sessions were ended", mail.Variables["event"], StringComparison.Ordinal);

        // The change a sign-in required ended no session, so its email does not say so.
        await consumer.HandleAsync(message with { Id = Guid.CreateVersion7(), Data = JsonSerializer.SerializeToElement(new UserPasswordChanged(id, AtSignIn: true), JsonSerializerOptions.Web) }, default);

        var atSignIn = Assert.Single(sender.Sent, m => m != mail).Variables["event"];
        Assert.Contains("during a sign-in that required one", atSignIn, StringComparison.Ordinal);
        Assert.DoesNotContain("sessions", atSignIn, StringComparison.Ordinal);
        var registered = new ServiceCollection().AddUsersModule(new BreachedPasswordOptions(null)).Where(d => d.ServiceType == typeof(IIntegrationEventConsumer)).Select(d => d.ImplementationType);
        Assert.Contains(typeof(PasswordChangedNoticeConsumer), registered);
    }
}
