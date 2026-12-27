using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.BuildingBlocks.Web;

/// <summary>
/// What a list of the admin and account APIs may be asked for (FR-API-003, AS-API-03): a <c>limit</c> of 1 to 200, the range the contracts give every list, and no <c>sort</c>, since no
/// list has sortable fields. Anything else is 422, never silently changed. A <c>limit</c> that is no number is left to the binding, which answers 400.
/// </summary>
public static class ListQueryRules
{
    public const int MaxPageSize = 200;

    public static IApplicationBuilder UseListQueryRules(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            if (Refusal(http.Request) is { } refusal)
            {
                await ProblemResults.From(refusal).ExecuteAsync(http);
                return;
            }

            await next(http);
        });
    }

    private static Error? Refusal(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) || !(request.Path.StartsWithSegments("/admin/v1") || request.Path.StartsWithSegments("/account/v1")))
        {
            return null;
        }

        if (request.Query.ContainsKey("sort"))
        {
            return Error.Validation("request.sort_unknown", "This list cannot be sorted.");
        }

        return request.Query["limit"].Any(value => int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var limit) && limit is < 1 or > MaxPageSize)
            ? Error.Validation("request.limit_invalid", $"limit must be between 1 and {MaxPageSize}.")
            : null;
    }
}
