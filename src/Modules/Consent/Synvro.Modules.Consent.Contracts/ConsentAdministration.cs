namespace Synvro.Modules.Consent.Contracts;

/// <summary>Data of the consent events: ids only.</summary>
public sealed record ConsentChanged(Guid UserId, Guid ApplicationId);

public static class ConsentEventTypes
{
    public const string Granted = "consent.granted";

    public const string Revoked = "consent.revoked";
}

/// <summary><c>Consent</c> of the contract, as an administrator sees it.</summary>
public sealed record ConsentDto(Guid Id, Guid UserId, Guid ApplicationId, string ApplicationName, IReadOnlyList<string> GrantedScopes, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt);

public sealed record ConsentPageDto(IReadOnlyList<ConsentDto> Items, string? NextCursor);

/// <summary>One line of the report: an application and how many people agreed to it, or a person and how many applications they agreed to.</summary>
public sealed record ConsentReportItemDto(Guid Id, string? ApplicationName, long Consents);

public sealed record ConsentReportDto(string GroupBy, IReadOnlyList<ConsentReportItemDto> Items, bool Truncated, DateTimeOffset GeneratedAt);
