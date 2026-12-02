using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Synvro.Bff;

public static class ConsoleAssets
{
    private const string NoncePlaceholder = "__CSP_NONCE__";

    /// <summary>
    /// Only the Console's own files: no inline script, no other origin, no framing (ADR-007). A library that adds a style element at run time (Radix, to lock scrolling) must give it the nonce
    /// of the page; no other inline style element is allowed.
    /// </summary>
    public static string Policy(string? nonce) =>
        "default-src 'none'; script-src 'self'; style-src 'self'" + (nonce is null ? string.Empty : $" 'nonce-{nonce}'") +
        "; img-src 'self'; font-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>
    /// Serves the built Console under <c>/console/</c> on the hosts that have a Console, with a fall back to <c>index.html</c> for the app's own paths. <paramref name="directory"/> is the
    /// build output; a host configured with one that has no <c>index.html</c> does not start.
    /// </summary>
    public static IApplicationBuilder UseSynvroConsoleAssets(this IApplicationBuilder app, string directory) => app.UseAssets(directory, BffProfile.Console);

    /// <summary>The same for the Account Portal under <c>/account/</c>, on organization hosts only; its callback, BFF and API paths are left to the backend. Same policy, same headers.</summary>
    public static IApplicationBuilder UseSynvroAccountAssets(this IApplicationBuilder app, string directory) => app.UseAssets(directory, BffProfile.Account);

    private static IApplicationBuilder UseAssets(this IApplicationBuilder app, string directory, BffProfile profile)
    {
        var prefix = profile.ReturnRoot.TrimEnd('/');
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        if (!File.Exists(Path.Combine(root, "index.html")))
        {
            throw new InvalidOperationException($"Setting '{profile.AssetsSetting}' must name the built application (a directory with index.html).");
        }

        var files = new PhysicalFileProvider(root); // refuses paths that leave the directory
        var index = File.ReadAllText(Path.Combine(root, "index.html"));
        var types = new FileExtensionContentTypeProvider();
        return app.Use(async (http, next) =>
        {
            if (!(HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) || !http.Request.Path.StartsWithSegments(prefix, StringComparison.Ordinal, out var rest)
                || profile.BackendPaths.Any(p => http.Request.Path.StartsWithSegments(p, StringComparison.Ordinal)))
            {
                await next(http);
                return;
            }

            if (await BffEndpoints.TenantAsync(http, profile) is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (!rest.HasValue)
            {
                http.Response.Redirect(prefix + "/");
                return;
            }

            var requested = rest.Value!.TrimStart('/');
            var file = files.GetFileInfo(requested);
            var asset = requested.Length > 0 && !requested.Equals("index.html", StringComparison.OrdinalIgnoreCase) && file.Exists && !file.IsDirectory;
            if (!asset && Path.HasExtension(requested) && !requested.Equals("index.html", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            if (!asset)
            {
                // The page carries this response's nonce, so it is made anew every time and never stored.
                var nonce = BffRequest.Random();
                var page = System.Text.Encoding.UTF8.GetBytes(index.Replace(NoncePlaceholder, nonce, StringComparison.Ordinal));
                headers.ContentSecurityPolicy = Policy(nonce);
                headers.CacheControl = "no-store";
                http.Response.ContentType = "text/html; charset=utf-8";
                http.Response.ContentLength = page.Length;
                if (HttpMethods.IsGet(http.Request.Method))
                {
                    await http.Response.Body.WriteAsync(page, http.RequestAborted);
                }

                return;
            }

            headers.ContentSecurityPolicy = Policy(null);
            // File names under assets/ carry a content hash; everything else is checked again each time.
            headers.CacheControl = requested.StartsWith("assets/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache";
            http.Response.ContentType = types.TryGetContentType(file.Name, out var type) ? type : "application/octet-stream";
            http.Response.ContentLength = file.Length;
            if (HttpMethods.IsGet(http.Request.Method))
            {
                await http.Response.SendFileAsync(file, http.RequestAborted);
            }
        });
    }
}
