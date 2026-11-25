using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Fluid;
using Fluid.Values;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Synvro.Spikes.S4;

/// <summary>Theme tokens reach CSS, so each one is validated to a typed value and the stylesheet is generated from validated values only
/// (never by concatenating tenant text). Anything invalid falls back to the default and is reported.</summary>
public static partial class ThemeTokens
{
    private static readonly Dictionary<string, string> Fonts = new(StringComparer.Ordinal)
    {
        ["system"] = "system-ui, sans-serif",
        ["inter"] = "Inter, system-ui, sans-serif",
        ["noto-sans"] = "'Noto Sans', system-ui, sans-serif",
    };

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex Color();

    [GeneratedRegex(@"^\d{1,2}(px|rem)$")]
    private static partial Regex Size();

    [GeneratedRegex(@"^/assets/[0-9a-f]{32}\.(png|webp|svg)$")]
    private static partial Regex LogoPath();

    public static readonly Dictionary<string, string> Defaults = new()
    {
        ["--color-primary"] = "#1f4fd8",
        ["--color-background"] = "#ffffff",
        ["--color-text"] = "#1b1b1b",
        ["--font-family"] = Fonts["system"],
        ["--radius"] = "6px",
    };

    public static (Dictionary<string, string> Css, List<string> Rejected, string? LogoPath) Validate(IDictionary<string, string> raw)
    {
        var css = new Dictionary<string, string>(Defaults);
        var rejected = new List<string>();
        string? logo = null;
        foreach (var (key, value) in raw)
        {
            var ok = key switch
            {
                "color-primary" or "color-background" or "color-text" => Color().IsMatch(value) && Set(css, "--" + key, value),
                "font-family" => Fonts.TryGetValue(value, out var stack) && Set(css, "--font-family", stack),
                "radius" => Size().IsMatch(value) && Set(css, "--radius", value),
                "logo-path" => LogoPath().IsMatch(value) && (logo = value) is not null,
                _ => false,
            };
            if (!ok)
            {
                rejected.Add(key);
            }
        }

        return (css, rejected, logo);
    }

    private static bool Set(Dictionary<string, string> css, string name, string value)
    {
        css[name] = value;
        return true;
    }

    public static string ToStylesheet(Dictionary<string, string> css) =>
        ":root{" + string.Concat(css.Select(kv => $"{kv.Key}:{kv.Value};")) + "}";
}

public static class AuthPageHost
{
    public const string DeviceProofScript = """
        // First-party device-proof script (ADR-019): non-extractable ECDSA P-256 key in WebCrypto, signs a server challenge. No eval, no inline handlers.
        (function () {
          "use strict";
          var field = document.getElementById("device_proof");
          var form = document.getElementById("login-form");
          if (!field || !form || !window.crypto || !window.crypto.subtle || !window.indexedDB) { return; }
          form.addEventListener("submit", function (event) {
            if (field.value) { return; }
            event.preventDefault();
            window.crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, false, ["sign"]).then(function (pair) {
              var challenge = new TextEncoder().encode(form.getAttribute("data-challenge") || "");
              return window.crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, pair.privateKey, challenge);
            }).then(function (signature) {
              field.value = btoa(String.fromCharCode.apply(null, new Uint8Array(signature)));
              form.submit();
            }).catch(function () { form.submit(); });
          });
        })();
        """;

    public const string AuthCss = "main{max-width:24rem;margin:2rem auto;padding:1rem;font-family:var(--font-family);color:var(--color-text);background:var(--color-background)}button{background:var(--color-primary);color:#fff;border:0;border-radius:var(--radius);padding:.6rem 1rem}label{display:block;margin-top:1rem}input{display:block;width:100%;padding:.5rem}img.logo{max-height:3rem}";

    private const string Page = """
        <!doctype html>
        <html lang="en" dir="ltr">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Sign in to {{ organization.name }}</title>
        <link rel="stylesheet" href="/theme.css" nonce="{{ nonce }}">
        <link rel="stylesheet" href="/static/auth.css" nonce="{{ nonce }}">
        </head>
        <body>
        <main>
        {% if logo %}<img class="logo" src="{{ logo }}" alt="{{ organization.name }} logo">{% endif %}
        <h1>Sign in to {{ organization.name }}</h1>
        <p role="status">{{ message }}</p>
        <form id="login-form" method="post" action="/login" data-challenge="{{ challenge }}">
        <input type="hidden" name="csrf" value="{{ csrf }}">
        <input type="hidden" name="device_proof" id="device_proof" value="">
        <label for="username">Username or email</label>
        <input id="username" name="username" type="text" autocomplete="username webauthn" required>
        <label for="password">Password</label>
        <input id="password" name="password" type="password" autocomplete="current-password" required>
        <button type="submit">Sign in</button>
        </form>
        <noscript><p>JavaScript is optional here.</p></noscript>
        <script nonce="{{ nonce }}" src="/static/device-proof.js"></script>
        </main>
        </body>
        </html>
        """;

    private static readonly FluidParser Parser = new();

    public static string RenderPage(string nonce, string organizationName, string message, string? logo, string challenge, string csrf)
    {
        Parser.TryParse(Page, out var template, out var error);
        var options = new TemplateOptionsBuilder().WithStrictVariables(false).Build();
        var context = new TemplateContext(options);
        context.SetValue("nonce", nonce);
        context.SetValue("organization", new Dictionary<string, object?> { ["name"] = organizationName });
        context.SetValue("message", message);
        context.SetValue("logo", logo ?? string.Empty);
        context.SetValue("challenge", challenge);
        context.SetValue("csrf", csrf);
        return template!.Render(context, System.Text.Encodings.Web.HtmlEncoder.Default);
    }

    public static string Csp(string nonce) =>
        $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'nonce-{nonce}'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";

    public static async Task<IHost> StartAsync(Func<IDictionary<string, string>> themeTokens, Func<string> tenantMessage)
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s => s.AddRouting())
                .Configure(app =>
                {
                    app.Use(async (ctx, next) =>
                    {
                        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
                        ctx.Items["nonce"] = nonce;
                        var h = ctx.Response.Headers;
                        h["Content-Security-Policy"] = Csp(nonce);
                        h["X-Content-Type-Options"] = "nosniff";
                        h["Referrer-Policy"] = "no-referrer";
                        h["Permissions-Policy"] = "accelerometer=(), camera=(), geolocation=(), microphone=(), payment=(), usb=()";
                        h["Cache-Control"] = "no-store";
                        await next();
                    });
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/login", (HttpContext c) =>
                        {
                            var (_, _, logo) = ThemeTokens.Validate(themeTokens());
                            return Results.Content(RenderPage((string)c.Items["nonce"]!, "Acme <Inc>", tenantMessage(), logo, Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)), Guid.NewGuid().ToString("N")), "text/html; charset=utf-8");
                        });
                        e.MapGet("/theme.css", () =>
                        {
                            var (css, _, _) = ThemeTokens.Validate(themeTokens());
                            return Results.Text(ThemeTokens.ToStylesheet(css), "text/css");
                        });
                        e.MapGet("/static/auth.css", () => Results.Text(AuthCss, "text/css"));
                        e.MapGet("/static/device-proof.js", () => Results.Text(DeviceProofScript, "text/javascript"));
                    });
                }))
            .StartAsync();
    }
}
