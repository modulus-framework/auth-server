using Microsoft.OpenApi;

namespace Synvro.Host.Web;

/// <summary>
/// The description of the admin and account APIs made from the code (FR-API-001, AS-API-01). It is committed under <c>docs/architecture/api/generated</c>, where a test
/// keeps it equal to what the code produces and the breaking-change gate compares it with the base branch. The protocol endpoints and the HTML pages are not part of it.
/// </summary>
public static class ApiDescription
{
    public const string Document = "v1";

    public static IServiceCollection AddApiDescription(this IServiceCollection services) =>
        services.AddOpenApi(Document, options =>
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
}
