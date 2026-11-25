using System.Text.RegularExpressions;

namespace Synvro.Spikes.S4;

[Trait("Spike", "S4")]
public partial class E4Tests
{
    private static readonly Catalog Cat = new(new()
    {
        ["en"] = new() { ["login.title"] = "Sign in", ["login.username"] = "Username or email", ["login.submit"] = "Sign in", ["only.en"] = "English only" },
        ["fr"] = new() { ["login.title"] = "Connexion", ["login.username"] = "Identifiant ou e-mail", ["login.submit"] = "Se connecter" },
        ["ar"] = new() { ["login.title"] = "تسجيل الدخول", ["login.username"] = "اسم المستخدم أو البريد", ["login.submit"] = "دخول" },
    }, organizationDefault: "fr");

    [Fact]
    public void E4_locale_negotiation_follows_user_then_accept_language_then_organization_then_en()
    {
        Assert.Equal("ar", Cat.Negotiate("ar", "fr-FR,fr;q=0.9"));
        Assert.Equal("fr", Cat.Negotiate(null, "fr-CA,fr;q=0.9,en;q=0.8"));
        Assert.Equal("en", Cat.Negotiate(null, "de-DE,en;q=0.5"));          // de has no catalog, en is next by preference
        Assert.Equal("fr", Cat.Negotiate(null, "de-DE,ja"));                  // nothing matches: organization default
        Assert.Equal("fr", Cat.Negotiate(null, null));
        Assert.Equal("en", new Catalog(new() { ["en"] = new() }, "xx").Negotiate(null, "zz"));
    }

    [Fact]
    public void E4_rtl_direction_and_missing_keys_never_leak_to_users()
    {
        Assert.Equal("rtl", Catalog.Direction("ar"));
        Assert.Equal("rtl", Catalog.Direction("ar-EG"));
        Assert.Equal("ltr", Catalog.Direction("fr"));

        var missing = new List<string>();
        Assert.Equal("English only", Cat.Get("ar", "only.en", missing));  // falls back to en
        Assert.Equal(string.Empty, Cat.Get("ar", "does.not.exist", missing)); // unknown key: empty, reported, never "does.not.exist"
        Assert.Equal(["does.not.exist"], missing);
    }

    [GeneratedRegex(">([^<>{}]*[A-Za-z]{2,}[^<>{}]*)<")]
    private static partial Regex VisibleText();

    // Pseudo-localisation: render the login template with a catalog where every message is pseudo-localised; any visible English word that is NOT
    // pseudo-localised is a hard-coded string. The prototype page still hard-codes strings (reported here) and the CSS uses no physical left/right.
    [Fact]
    public void E4_pseudo_localisation_finds_hard_coded_strings_and_css_has_no_physical_direction_properties()
    {
        var html = AuthPageHost.RenderPage("n", "Acme", Catalog.Pseudo("Please sign in"), null, "c", "t");
        var hardCoded = VisibleText().Matches(html).Select(m => m.Groups[1].Value.Trim()).Where(t => t.Length > 0 && !t.StartsWith('[')).Distinct().ToList();
        Console.WriteLine("S4-E4 hard-coded visible strings in the prototype login template (to move into the catalog in spec 009): " + string.Join(" | ", hardCoded));
        Assert.NotEmpty(hardCoded); // the check works: it finds the hard-coded labels

        foreach (var physical in new[] { "margin-left", "margin-right", "padding-left", "padding-right", "text-align:left", "text-align:right", "float:left", "float:right", " left:", " right:" })
        {
            Assert.DoesNotContain(physical, AuthPageHost.AuthCss, StringComparison.OrdinalIgnoreCase);
        }
    }
}
