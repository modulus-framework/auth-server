using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

/// <summary>FR-RLM-012: the deletion notice goes through the platform's mail settings, whatever the organization has set up.</summary>
[Trait("FR", "FR-RLM-012")]
[Trait("AS", "AS-RLM-43")]
public class PlatformOnlyTemplateTests
{
    private static readonly Dictionary<string, string> Variables = new() { ["organization.name"] = "Acme", ["erase_not_before"] = "2027-01-15 10:30:00Z" };

    private sealed class OwnTemplateRepository : ITemplateRepository
    {
        public int Saved { get; private set; }

        public Task<StoredTemplate?> FindCurrentAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken) =>
            Task.FromResult<StoredTemplate?>(new(1, new TemplateContent("all is well", "<p>nothing happens</p>", null)));

        public Task<int> SaveVersionAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Saved++;
            return Task.FromResult(1);
        }
    }

    private sealed class NoLocale : IOrganizationDefaultLocale
    {
        public Task<string?> GetAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class Override(EmailSettings settings) : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<EmailSettings?>(settings);
    }

    [Fact]
    public async Task The_built_in_text_is_sent_even_where_the_organization_has_a_stored_template_of_that_key()
    {
        var renderer = new TemplateMessageRenderer(new OwnTemplateRepository(), new NoLocale());

        var rendered = await renderer.RenderAsync(Guid.CreateVersion7(), TemplateKeys.OrganizationDeletion, "en", Variables, default);

        Assert.NotNull(rendered);
        Assert.Contains("Acme", rendered.Subject, StringComparison.Ordinal);
        Assert.Contains("2027-01-15 10:30:00Z", rendered.BodyHtml, StringComparison.Ordinal);
        Assert.Contains("2027-01-15 10:30:00Z", rendered.BodyText!, StringComparison.Ordinal);
        Assert.DoesNotContain("://", rendered.BodyHtml + rendered.BodyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_organization_cannot_read_save_or_preview_it()
    {
        var repository = new OwnTemplateRepository();
        var store = new TemplateStore(repository, TimeProvider.System);
        var content = new TemplateContent("x", "<p>x</p>", null);

        Assert.False(TemplateRules.IsKnownKey(TemplateKeys.OrganizationDeletion)); // the admin API answers such a key as unknown
        Assert.Null(await store.GetAsync(Guid.CreateVersion7(), TemplateKeys.OrganizationDeletion, "en", default));
        Assert.False((await store.SaveAsync(Guid.CreateVersion7(), TemplateKeys.OrganizationDeletion, "en", content, null, default)).Succeeded);
        Assert.NotEmpty((await store.PreviewAsync(TemplateKeys.OrganizationDeletion, content, default)).Errors);
        Assert.NotEmpty(new TemplateSandboxValidator().Validate(TemplateKeys.OrganizationDeletion, content));
        Assert.Equal(0, repository.Saved);
    }

    [Fact]
    public async Task It_goes_through_the_platform_server_although_the_organization_has_its_own()
    {
        await using var platform = new FakeSmtpServer();
        await using var own = new FakeSmtpServer();
        var options = new SmtpOptions { Host = "127.0.0.1", Port = platform.Port, Security = SmtpSecurity.None, FromAddress = "no-reply@platform.test", AllowPrivateNetworks = true };
        var channel = new SmtpNotificationChannel(options, new Override(new EmailSettings("127.0.0.1", own.Port, SmtpSecurity.None, null, null, "mail@org.test", null)), null, NullLogger<SmtpNotificationChannel>.Instance);

        var result = await channel.SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@example.test", "s", "<p>b</p>", "b", PlatformOnly: true), default);

        Assert.True(result.Succeeded, result.Code);
        Assert.Single(platform.Messages);
        Assert.Empty(own.Messages);
    }
}
