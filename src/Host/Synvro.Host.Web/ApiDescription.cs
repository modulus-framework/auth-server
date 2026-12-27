using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;

namespace Synvro.Host.Web;

/// <summary>
/// The description of the admin and account APIs made from the code (FR-API-001, AS-API-01). It is committed under <c>docs/architecture/api/generated</c>, where a test
/// keeps it equal to what the code produces and the breaking-change gate compares it with the base branch. The protocol endpoints and the HTML pages are not part of it.
/// </summary>
public static class ApiDescription
{
    public const string Document = "v1";

    public static IServiceCollection AddApiDescription(this IServiceCollection services) =>
        services.AddSingleton<ServedDescription>().AddOpenApi(Document, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.ShouldInclude = api => api.RelativePath is { } path
                && (path.StartsWith("admin/", StringComparison.Ordinal) || path.StartsWith("account/", StringComparison.Ordinal));
            // The server's JSON settings also read a number written as a string, but it only ever writes numbers, and the contracts say numbers.
            options.AddSchemaTransformer((schema, _, _) =>
            {
                if (schema.Type is { } type && (type & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0 && (type & JsonSchemaType.String) != 0)
                {
                    schema.Type = type & ~JsonSchemaType.String;
                    schema.Pattern = null;
                }

                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo { Title = "Synvro Identity API", Version = "1" };
                // Where it is served from is the installation's business, and would make the committed file depend on the machine that wrote it.
                document.Servers = [];
                return Task.CompletedTask;
            });
        });

    /// <summary><c>GET /admin/v1/openapi.json</c>: the description of what this installation serves, for a holder of <c>api.read</c>.</summary>
    public static IEndpointRouteBuilder MapApiDescription(this IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/v1/openapi.json", async (
            HttpContext http, IPermissionAuthorizer authorizer, ServedDescription description, [FromKeyedServices(Document)] IOpenApiDocumentProvider provider, CancellationToken ct) =>
        {
            if (!await authorizer.IsAllowedAsync("api.read", ct))
            {
                return ProblemResults.From(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
            }

            var (content, tag) = await description.GetAsync(provider, ct);
            // Only for who may read it, and asked again each time: the answer to that is often "not changed".
            http.Response.Headers.CacheControl = "private, no-cache";
            return Results.Bytes(content, "application/json", entityTag: tag);
        }).Produces<JsonElement>();
        return app;
    }

    /// <summary>The routes do not change while the host runs, so the document is written once.</summary>
    internal sealed class ServedDescription
    {
        private (byte[] Content, EntityTagHeaderValue Tag)? _written;

        public async Task<(byte[] Content, EntityTagHeaderValue Tag)> GetAsync(IOpenApiDocumentProvider provider, CancellationToken cancellationToken)
        {
            if (_written is { } written)
            {
                return written;
            }

            // Two first callers may both write it; the results are the same.
            var document = await provider.GetOpenApiDocumentAsync(cancellationToken);
            var content = Encoding.UTF8.GetBytes(await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1, cancellationToken));
            var result = (content, new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(SHA256.HashData(content))}\""));
            _written = result;
            return result;
        }
    }
}
