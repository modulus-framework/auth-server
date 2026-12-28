namespace Synvro.Modules.Protocol.Contracts;

/// <summary>
/// The <c>acr</c> values (FR-AUT-002, FR-AUT-003; owner decision, <c>open-questions.md</c>): one factor, or two and more. <c>phr</c> (phishing-resistant) is not reached by any
/// method of R1, so it is never claimed.
/// </summary>
public static class AcrValues
{
    public const string SingleFactor = "urn:synvro:acr:sf";
    public const string MultiFactor = "urn:synvro:acr:mfa";
    public const string PhishingResistant = "urn:synvro:acr:phr";

    /// <summary>What a sign-in with these methods reached.</summary>
    public static string Of(IEnumerable<string> amr) => amr.Contains("mfa", StringComparer.Ordinal) ? MultiFactor : SingleFactor;

    /// <summary>
    /// Whether a request's <c>acr_values</c> asks for a second factor: the values are in order of preference, and the first one known here decides. Unknown values are passed over.
    /// Asking for <c>phr</c> gets the most there is; the token then says what was reached.
    /// </summary>
    public static bool AsksForSecondFactor(string? acrValues) =>
        acrValues?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(v => v is SingleFactor or MultiFactor or PhishingResistant) is MultiFactor or PhishingResistant;
}
