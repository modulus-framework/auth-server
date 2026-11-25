using Microsoft.AspNetCore.Http;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.BuildingBlocks.Web;

/// <summary>Maps domain errors to RFC 9457 problem responses with a stable <c>code</c> (FR-FND-003).</summary>
public static class ProblemResults
{
    public static IResult From(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var extensions = new Dictionary<string, object?> { ["code"] = error.Code };
        if (error.Details.Count > 0)
        {
            extensions["errors"] = error.Details.Select(d => new { field = d.Field, code = d.Code, message = d.Message }).ToList();
        }

        return Results.Problem(statusCode: StatusFor(error.Kind), title: error.Message, extensions: extensions);
    }

    public static int StatusFor(ErrorKind kind) => kind switch
    {
        ErrorKind.Validation => StatusCodes.Status422UnprocessableEntity,
        ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        ErrorKind.NotFound => StatusCodes.Status404NotFound,
        ErrorKind.Conflict => StatusCodes.Status409Conflict,
        ErrorKind.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
        ErrorKind.RateLimited => StatusCodes.Status429TooManyRequests,
        ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static string CodeFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "request.invalid",
        StatusCodes.Status401Unauthorized => "auth.unauthenticated",
        StatusCodes.Status403Forbidden => "authz.denied",
        StatusCodes.Status404NotFound => "resource.not_found",
        StatusCodes.Status405MethodNotAllowed => "request.method_not_allowed",
        StatusCodes.Status409Conflict => "state.conflict",
        StatusCodes.Status412PreconditionFailed => "concurrency.stale",
        StatusCodes.Status415UnsupportedMediaType => "request.unsupported_media_type",
        StatusCodes.Status422UnprocessableEntity => "validation.failed",
        StatusCodes.Status429TooManyRequests => "rate_limit.exceeded",
        StatusCodes.Status503ServiceUnavailable => "service.unavailable",
        _ => "internal.error",
    };
}
