using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;

namespace Synvro.Spikes.S4;

[Trait("Spike", "S4")]
public partial class E1Tests
{
    [GeneratedRegex("<script(?![^>]*\\bsrc=)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();

    [GeneratedRegex("<(script|link)\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptOrLink();

    [GeneratedRegex("<[^>]*\\son[a-z]+\\s*=[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHandler();

    [GeneratedRegex("<style\\b|\\sstyle\\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyle();

    private static readonly Dictionary<string, string> BadTokens = new()
    {
        ["color-primary"] = "red;}body{display:none}/*",
        ["color-background"] = "url(https://evil.example/steal?c=1)",
        ["color-text"] = "#fff;} @import 'https://evil.example/x.css'; a{",
        ["font-family"] = "Arial; background:url(//evil)",
        ["radius"] = "expression(alert(1))",
        ["logo-path"] = "https://evil.example/logo.png",
        ["--injected"] = "1",
        ["unknown"] = "x",
    };

    // E1: theme tokens reach CSS only as validated typed values; every injection attempt is rejected and never appears in the stylesheet.
    [Fact]
    public void E1_css_injection_attempts_are_rejected_and_never_reach_the_stylesheet()
    {
        var (css, rejected, logo) = ThemeTokens.Validate(BadTokens);
        var sheet = ThemeTokens.ToStylesheet(css);
        Assert.Equal(BadTokens.Count, rejected.Count);
        Assert.Null(logo);
        Assert.Equal(ThemeTokens.ToStylesheet(ThemeTokens.Defaults), sheet);
        foreach (var banned in new[] { "evil", "@import", "url(", "expression", "}body", "/*", "display:none" })
        {
            Assert.DoesNotContain(banned, sheet, StringComparison.OrdinalIgnoreCase);
        }

        var (goodCss, goodRejected, goodLogo) = ThemeTokens.Validate(new Dictionary<string, string>
        {
            ["color-primary"] = "#0a7d5a", ["font-family"] = "inter", ["radius"] = "8px", ["logo-path"] = "/assets/0123456789abcdef0123456789abcdef.png",
        });
        Assert.Empty(goodRejected);
        Assert.Contains("--color-primary:#0a7d5a;", ThemeTokens.ToStylesheet(goodCss));
        Assert.Equal("/assets/0123456789abcdef0123456789abcdef.png", goodLogo);
    }

    // E1: page and headers under the baseline CSP: nonce on every script and link, no inline script/style/handlers, no-store, per-response nonce,
    // tenant message HTML-encoded, first-party device-proof script has no eval-like code, the form works without JavaScript.
    [Fact]
    public async Task E1_login_page_satisfies_the_nonce_only_csp_and_neutralises_tenant_content()
    {
        using var host = await AuthPageHost.StartAsync(() => BadTokens, () => "<script>alert('x')</script><img src=x onerror=alert(1)> Welcome");
        var client = host.GetTestClient();
        var r1 = await client.GetAsync("/login");
        var r2 = await client.GetAsync("/login");
        var html = await r1.Content.ReadAsStringAsync();
        var csp = r1.Headers.GetValues("Content-Security-Policy").Single();
        var nonce1 = Regex.Match(csp, "'nonce-([^']+)'").Groups[1].Value;
        var nonce2 = Regex.Match(r2.Headers.GetValues("Content-Security-Policy").Single(), "'nonce-([^']+)'").Groups[1].Value;

        Assert.NotEqual(nonce1, nonce2);
        foreach (var directive in new[] { "default-src 'none'", "frame-ancestors 'none'", "base-uri 'none'", "form-action 'self'", "connect-src 'self'" })
        {
            Assert.Contains(directive, csp);
        }

        Assert.DoesNotContain("unsafe-inline", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.Equal("no-store", r1.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", r1.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", r1.Headers.GetValues("Referrer-Policy").Single());

        foreach (Match m in ScriptOrLink().Matches(html))
        {
            Assert.Contains($"nonce=\"{nonce1}\"", m.Value);
        }

        Assert.DoesNotMatch(InlineScript(), html);
        Assert.DoesNotMatch(InlineHandler(), html);
        Assert.DoesNotMatch(InlineStyle(), html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.Contains("&lt;script&gt;alert", html); // tenant message is data, never markup
        Assert.DoesNotContain("evil", html);
        Assert.Contains("autocomplete=\"current-password\"", html);
        Assert.Contains("<form id=\"login-form\" method=\"post\" action=\"/login\"", html); // submits without JavaScript

        // The first-party script: no eval-like or inline-handler constructs, and it ships as a same-origin file (script-src 'self').
        var script = await client.GetStringAsync("/static/device-proof.js");
        foreach (var banned in new[] { "eval(", "new Function", "innerHTML", "document.write", "setTimeout(\"", "setInterval(\"", "localStorage", "sessionStorage" })
        {
            Assert.DoesNotContain(banned, script);
        }

        Assert.Contains("generateKey({ name: \"ECDSA\", namedCurve: \"P-256\" }, false", script); // extractable = false
        var theme = await client.GetStringAsync("/theme.css");
        Assert.StartsWith(":root{", theme);
        Assert.DoesNotContain("evil", theme);

        var outPath = Environment.GetEnvironmentVariable("S4_HTML_OUT");
        if (outPath is not null)
        {
            await File.WriteAllTextAsync(outPath, html.Replace("<noscript>", "<noscript>", StringComparison.Ordinal));
        }
    }
}
