using System.Text.RegularExpressions;

namespace Synvro.BuildingBlocks.Domain;

/// <summary>Category of a failure; maps to an HTTP status in the API layer (FR-FND-003).</summary>
public enum ErrorKind
{
    None = 0,
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    PreconditionFailed,
    RateLimited,
    Unavailable,
    Unexpected,
}

/// <summary>One field-level problem inside a validation failure.</summary>
public sealed record ErrorDetail(string Field, string Code, string? Message = null);

/// <summary>A domain or application failure with a stable machine-readable code (for example <c>organization.slug_taken</c>).</summary>
public sealed partial record Error
{
    public static readonly Error None = new();

    private Error()
    {
        Code = string.Empty;
        Message = string.Empty;
        Kind = ErrorKind.None;
    }

    private Error(string code, string message, ErrorKind kind)
    {
        if (!CodePattern().IsMatch(code))
        {
            throw new ArgumentException(
                $"Error codes must be stable lower-case dotted identifiers such as 'organization.slug_taken' (got '{code}').",
                nameof(code));
        }

        Code = code;
        Message = message;
        Kind = kind;
    }

    public string Code { get; }

    public string Message { get; }

    public ErrorKind Kind { get; }

    public IReadOnlyList<ErrorDetail> Details { get; private init; } = [];

    public static Error Validation(string code, string message) => new(code, message, ErrorKind.Validation);

    public static Error Validation(string code, string message, IReadOnlyList<ErrorDetail> details) =>
        new(code, message, ErrorKind.Validation) { Details = details };

    public static Error Unauthorized(string code, string message) => new(code, message, ErrorKind.Unauthorized);

    public static Error Forbidden(string code, string message) => new(code, message, ErrorKind.Forbidden);

    public static Error NotFound(string code, string message) => new(code, message, ErrorKind.NotFound);

    public static Error Conflict(string code, string message) => new(code, message, ErrorKind.Conflict);

    public static Error PreconditionFailed(string code, string message) => new(code, message, ErrorKind.PreconditionFailed);

    public static Error RateLimited(string code, string message) => new(code, message, ErrorKind.RateLimited);

    public static Error Unavailable(string code, string message) => new(code, message, ErrorKind.Unavailable);

    public static Error Unexpected(string code, string message) => new(code, message, ErrorKind.Unexpected);

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z0-9_]+)*$")]
    private static partial Regex CodePattern();
}
