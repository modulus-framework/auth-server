using System.Text.RegularExpressions;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

/// <summary>Correlation id rules (FR-FND-004): a well-formed incoming id is kept, anything else is replaced.</summary>
public static partial class CorrelationId
{
    public const string HeaderName = "X-Correlation-Id";

    [GeneratedRegex(@"^[A-Za-z0-9._-]{8,64}$")]
    private static partial Regex WellFormed();

    /// <summary>Well-formed: 8-64 characters of <c>[A-Za-z0-9._-]</c> that do not look like a JWT. A client that puts a bearer token in this header
    /// must not see it echoed, logged or propagated (Constitution IV), so token-shaped values are replaced like malformed ones.</summary>
    public static bool IsWellFormed(string? value) => value is not null && WellFormed().IsMatch(value) && !value.StartsWith("eyJ", StringComparison.Ordinal);

    public static string Generate() => Guid.CreateVersion7().ToString("N");
}

internal sealed class CorrelationContext : Synvro.BuildingBlocks.Application.ICorrelationContext
{
    public string Id { get; set; } = CorrelationId.Generate();
}
