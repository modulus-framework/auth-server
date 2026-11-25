using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

public class TemplateTests
{
    private static TemplateContent Html(string body, string subject = "Hi") => new(subject, body, null);

    [Theory]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-04")]
    [InlineData("{{ secret }}", "variable")]
    [InlineData("{{ user.password_hash }}", "variable")]
    [InlineData("{% if admin %}x{% endif %}", "variable")]
    [InlineData("{{ link | append: 'x' }}", "filter")]
    [InlineData("{{ link | raw }}", "filter")]
    [InlineData("{% include 'other' %}", "tag")]
    [InlineData("{% assign x = link %}", "tag")]
    [InlineData("{% for i in (1..99999) %}x{% endfor %}", "tag")]
    public void A_template_outside_the_allow_list_is_rejected_and_names_the_problem(string body, string kind)
    {
        var errors = TemplateEngine.Validate(TemplateKeys.Reset, Html(body));
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains(kind, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-04")]
    public void Variables_of_another_template_key_are_not_allowed()
    {
        Assert.Empty(TemplateEngine.Validate(TemplateKeys.Reset, Html("{{ link }}")));
        Assert.NotEmpty(TemplateEngine.Validate(TemplateKeys.LoginAlert, Html("{{ link }}")));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public void Unknown_keys_bad_syntax_and_oversized_content_are_rejected()
    {
        Assert.NotEmpty(TemplateEngine.Validate("nope", Html("x")));
        Assert.NotEmpty(TemplateEngine.Validate(TemplateKeys.Reset, Html("{% if link %}")));
        Assert.NotEmpty(TemplateEngine.Validate(TemplateKeys.Reset, Html(new string('x', TemplateRules.MaxBody + 1))));
        Assert.NotEmpty(TemplateEngine.Validate(TemplateKeys.Reset, Html("x", new string('s', TemplateRules.MaxSubject + 1))));
        Assert.NotEmpty(TemplateEngine.Validate(TemplateKeys.Reset, Html("x", " ")));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public void Every_built_in_template_validates_and_renders()
    {
        foreach (var key in TemplateRules.Keys)
        {
            var content = SystemTemplates.Find(key, "en");
            Assert.NotNull(content);
            Assert.Empty(TemplateEngine.Validate(key, content));
            Assert.NotEmpty(TemplateEngine.Render(key, content, new Dictionary<string, string>()).Subject);
        }
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public void Values_are_html_encoded_in_the_body_but_not_in_plain_parts_and_the_subject_has_no_line_breaks()
    {
        var content = new TemplateContent("Hello {{ user.display_name }}", "<p>{{ user.display_name }}</p>", "{{ user.display_name }}");
        var rendered = TemplateEngine.Render(TemplateKeys.Reset, content, new Dictionary<string, string> { ["user.display_name"] = "<b>Ada</b>\r\nBcc: x@evil" });

        Assert.Contains("&lt;b&gt;Ada&lt;/b&gt;", rendered.BodyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", rendered.BodyHtml, StringComparison.Ordinal);
        Assert.Equal("<b>Ada</b>\r\nBcc: x@evil", rendered.BodyText);
        Assert.DoesNotContain('\n', rendered.Subject);
        Assert.DoesNotContain('\r', rendered.Subject);
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public void An_allowed_variable_the_caller_did_not_supply_renders_empty_and_filters_work()
    {
        var content = Html("{{ link | default: 'none' | upcase }}");
        Assert.Equal("NONE", TemplateEngine.Render(TemplateKeys.Reset, content, new Dictionary<string, string>()).BodyHtml);
        Assert.Equal("ABC", TemplateEngine.Render(TemplateKeys.Reset, content, new Dictionary<string, string> { ["link"] = "abc" }).BodyHtml);
    }

    // --- fallback chain (AS-NTF-05)

    private sealed class Repo(params (string Key, string Locale, string Subject)[] rows) : ITemplateRepository
    {
        public List<string> Asked { get; } = [];

        public Task<StoredTemplate?> FindCurrentAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken)
        {
            Asked.Add(locale);
            var row = rows.FirstOrDefault(r => r.Key == key && r.Locale == locale);
            return Task.FromResult(row.Key is null ? null : new StoredTemplate(1, new TemplateContent(row.Subject, "<p>x</p>", null)));
        }

        public Task<int> SaveVersionAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Default(string? locale) : IOrganizationDefaultLocale
    {
        public Task<string?> GetAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(locale);
    }

    private static readonly IReadOnlyDictionary<string, string> NoVars = new Dictionary<string, string>();

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-05")]
    public void The_locale_chain_is_user_locale_then_its_language_then_organization_default_then_en()
    {
        Assert.Equal(["fr-ca", "fr", "de", "en"], TemplateRules.LocaleChain("fr-CA", "de"));
        Assert.Equal(["en"], TemplateRules.LocaleChain(null, null));
        Assert.Equal(["en"], TemplateRules.LocaleChain("not a locale!", "../etc"));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-05")]
    public async Task A_missing_locale_falls_back_to_the_organization_default_then_english()
    {
        var org = Guid.CreateVersion7();
        var orgDefault = new TemplateMessageRenderer(new Repo((TemplateKeys.Reset, "de", "Passwort")), new Default("de"));
        Assert.Equal("Passwort", (await orgDefault.RenderAsync(org, TemplateKeys.Reset, "fr", NoVars, default))!.Subject);

        var english = new TemplateMessageRenderer(new Repo(), new Default("de"));
        Assert.Contains("Reset your password", (await english.RenderAsync(org, TemplateKeys.Reset, "fr", NoVars, default))!.Subject, StringComparison.Ordinal);

        var own = new TemplateMessageRenderer(new Repo((TemplateKeys.Reset, "fr", "Mot de passe"), (TemplateKeys.Reset, "de", "Passwort")), new Default("de"));
        Assert.Equal("Mot de passe", (await own.RenderAsync(org, TemplateKeys.Reset, "fr-CA", NoVars, default))!.Subject);
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public async Task An_unknown_key_or_an_organization_template_that_no_longer_renders_yields_null()
    {
        var org = Guid.CreateVersion7();
        Assert.Null(await new TemplateMessageRenderer(new Repo(), new Default(null)).RenderAsync(org, "nope", "en", NoVars, default));
        Assert.Null(await new TemplateMessageRenderer(new Repo((TemplateKeys.Reset, "en", "{% bad")), new Default(null)).RenderAsync(org, TemplateKeys.Reset, "en", NoVars, default));
    }
}
