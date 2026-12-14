using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The security email after a user asked for their account to be deleted (FR-USR-009, AS-USR-47).</summary>
public partial class LoginIntegrationTests
{
    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-47")]
    public async Task A_deletion_request_queues_one_email_that_says_when_and_how_to_cancel()
    {
        var (org, username, id) = await SeedAsync("dot");
        var sender = new Sender();
        var consumer = new DeletionRequestedNoticeConsumer(new PostgresUserContactStore(pg.App), sender);
        var due = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
        var message = new EventMessage(Guid.CreateVersion7(), org, UserEventTypes.DeletionRequested, new EventActor("user", id), JsonSerializer.SerializeToElement(new UserDeletionRequested(id, due), JsonSerializerOptions.Web), "corr-1", DateTimeOffset.UtcNow);

        await consumer.HandleAsync(message, default);

        var mail = Assert.Single(sender.Sent);
        Assert.Equal($"{username}@mail.example", mail.Recipient);
        Assert.Contains("2026-12-28", mail.Variables["event"], StringComparison.Ordinal);
        Assert.Contains("cancel", mail.Variables["event"], StringComparison.Ordinal);
        var registered = new ServiceCollection().AddUsersModule(new BreachedPasswordOptions(null)).Where(d => d.ServiceType == typeof(IIntegrationEventConsumer)).Select(d => d.ImplementationType);
        Assert.Contains(typeof(DeletionRequestedNoticeConsumer), registered);
    }
}
