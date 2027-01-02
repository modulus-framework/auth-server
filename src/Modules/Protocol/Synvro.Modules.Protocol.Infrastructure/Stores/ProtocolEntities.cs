using OpenIddict.EntityFrameworkCore.Models;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

// OpenIddict's own entity shapes with an organization column (FR-OID-008, spike S1 E5). Internal to the Protocol module: nothing outside this project sees them.

public sealed class OidcApplication : OpenIddictEntityFrameworkCoreApplication<Guid, OidcAuthorization, OidcToken>
{
    public Guid OrganizationId { get; set; }
}

public sealed class OidcAuthorization : OpenIddictEntityFrameworkCoreAuthorization<Guid, OidcApplication, OidcToken>
{
    public Guid OrganizationId { get; set; }

    /// <summary>The SSO session (module 011) the family was created under; ending the session revokes it.</summary>
    public Guid? SessionId { get; set; }
}

/// <summary>A single-use identifier already seen (<c>consumed_tokens</c>): the <c>jti</c> of a client assertion, until it expires.</summary>
public sealed class ConsumedTokenRow
{
    public Guid OrganizationId { get; set; }

    public string TokenId { get; set; } = "";

    public DateTimeOffset ConsumedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class OidcScope : OpenIddictEntityFrameworkCoreScope<Guid>
{
    public Guid OrganizationId { get; set; }
}

public sealed class OidcToken : OpenIddictEntityFrameworkCoreToken<Guid, OidcApplication, OidcAuthorization>
{
    public Guid OrganizationId { get; set; }
}

/// <summary>A live session of a deleted person whose application is still to be told (migration 0009). The Worker writes it with SQL; the web host signs and removes it.</summary>
public sealed class PendingLogoutRow
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid SessionId { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string Subject { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A queued logout token of OIDC Back-Channel Logout 1.0 (migration 0005); the worker reads and updates it with SQL of its own, this entity only writes the row inside the request.</summary>
public sealed class BackchannelLogoutRow
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid SessionId { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string Endpoint { get; set; } = string.Empty;

    public string? LogoutToken { get; set; }

    public string Status { get; set; } = "Pending";

    public int Attempts { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}
