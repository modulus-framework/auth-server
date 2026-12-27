using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// <c>GET</c> and <c>PATCH /account/v1/profile</c> (FR-ACC-001), for the Account Portal's backend: the caller reads and edits their own display name, locale and time zone. The username and the
/// email address are shown and cannot be changed here (changing an address needs a verification flow that is not specified); any other field is refused, so a typo is not silently ignored.
/// </summary>
internal static class AccountProfileApi
{
    private static readonly HashSet<string> Editable = new(["displayName", "locale", "timezone"], StringComparer.Ordinal);

    public static void MapAccountProfileApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/profile", (Delegate)Read).Produces<OwnProfileResponse>().ExcludeFromDescription();
        endpoints.MapPatch("/account/v1/profile", (Delegate)Edit).Produces<OwnProfileResponse>().ExcludeFromDescription();
    }

    private static IResult Unauthenticated() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static OwnProfileResponse Shape(OwnProfile p) => new(p.Username, p.DisplayName, p.Locale, p.Timezone, p.Email, p.EmailVerified);

    private static async Task<IResult> Read(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is null)
        {
            return Unauthenticated();
        }

        return await http.RequestServices.GetRequiredService<IOwnProfilePort>().GetAsync(caller.UserId, http.RequestAborted) is { } profile
            ? Results.Ok(Shape(profile))
            : Unauthenticated();
    }

    private static async Task<IResult> Edit(HttpContext http, [FromBody] JsonElement? body, IOrganizationContextAccessor organization)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is null)
        {
            return Unauthenticated();
        }

        if (body is not { ValueKind: JsonValueKind.Object } fields)
        {
            return ProblemResults.From(Error.Validation("validation.failed", "A JSON object is required."));
        }

        string? Text(string name) => fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        foreach (var property in fields.EnumerateObject())
        {
            if (!Editable.Contains(property.Name))
            {
                return ProblemResults.From(Error.Validation("user.field_unsupported", $"'{property.Name}' cannot be changed here."));
            }

            if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) || (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString()!.Length > 200))
            {
                return ProblemResults.From(Error.Validation("validation.failed", $"'{property.Name}' must be a short text."));
            }
        }

        var result = await http.RequestServices.GetRequiredService<IOwnProfilePort>().UpdateAsync(caller.UserId, Text("displayName"), Text("locale"), Text("timezone"), http.RequestAborted);
        return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(Shape(result.Value));
    }
}
