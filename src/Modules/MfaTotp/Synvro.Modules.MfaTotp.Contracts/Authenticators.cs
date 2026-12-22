using System.Text.RegularExpressions;

namespace Synvro.Modules.MfaTotp.Contracts;

/// <summary>What kind of proof the method asks for (NIST SP 800-63B: something known, held or being).</summary>
public enum FactorType
{
    Knowledge,
    Possession,
    Inherence,
}

/// <summary>Where a method may be used in a sign-in: as the first step, as the second step, or as the way back in when the others are lost.</summary>
public enum AuthenticatorRole
{
    Primary,
    Secondary,
    Recovery,
}

public enum AuthenticatorCeremony
{
    Enroll,
    Verify,
    Remove,
    Rename,
}

/// <summary>
/// What a method guarantees, claimed in code and covered by tests, never by a tenant (ADR-020). <paramref name="Restricted"/> marks a method that is weak by nature (SMS and voice): policy may forbid it
/// for administrators or when a stronger factor exists, and a restricted method can never be phishing resistant.
/// </summary>
public sealed record AuthenticatorAssurance(bool PhishingResistant, bool DeviceBound, bool UserVerification, bool Restricted)
{
    /// <summary>Claims nothing: a code a person types can be phished, is not tied to a device and does not verify the user.</summary>
    public static AuthenticatorAssurance None { get; } = new(false, false, false, false);

    /// <summary>The order in which the sign-in offers methods: stronger first, restricted last. Only capabilities count, never the name of a method.</summary>
    public int Strength => (PhishingResistant ? 4 : 0) + (DeviceBound ? 2 : 0) + (UserVerification ? 1 : 0) - (Restricted ? 4 : 0);
}

/// <summary>The method's own rate limit: after <paramref name="MaxFailures"/> wrong answers within <paramref name="FailureWindow"/> it refuses for <paramref name="LockDuration"/> (more for repeated locks, as the method decides).</summary>
public sealed record AuthenticatorLimits(int MaxFailures, TimeSpan FailureWindow, TimeSpan LockDuration);

/// <summary>The audit actions the method writes. They must start with <c>user.mfa.</c>, so that the MFA history of FR-MFA-007 shows them. Nothing secret is part of a record.</summary>
public sealed record AuthenticatorAuditActions(string Enroll, string Remove, string VerifyFailed);

/// <summary>
/// The capability descriptor of FR-MFA-008, frozen at R1. It is checked when it is made: an incomplete or contradictory one cannot exist. The 009 pipeline and the policy choose and order methods by
/// these fields; adding a method changes nothing in 009.
/// </summary>
public sealed partial class AuthenticatorDescriptor
{
    /// <summary>The RFC 8176 authentication method reference values a method may emit.</summary>
    public static IReadOnlySet<string> RegisteredAmr { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "face", "fpt", "geo", "hwk", "iris", "kba", "mca", "mfa", "otp", "pin", "pwd", "rba", "retina", "sc", "sms", "swk", "tel", "user", "vbm", "wia",
    };

    public AuthenticatorDescriptor(
        string methodId,
        FactorType factor,
        IReadOnlyList<AuthenticatorRole> roles,
        IReadOnlyList<AuthenticatorCeremony> ceremonies,
        AuthenticatorAssurance assurance,
        IReadOnlyList<string> amr,
        AuthenticatorLimits limits,
        AuthenticatorAuditActions audit)
    {
        ArgumentNullException.ThrowIfNull(methodId);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(ceremonies);
        ArgumentNullException.ThrowIfNull(assurance);
        ArgumentNullException.ThrowIfNull(amr);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(audit);
        if (!MethodIdPattern().IsMatch(methodId))
        {
            throw new ArgumentException("A method id is 2 to 32 characters: a lower-case letter, then lower-case letters, digits or underscores.", nameof(methodId));
        }

        if (roles.Count == 0 || roles.Distinct().Count() != roles.Count)
        {
            throw new ArgumentException("A method has at least one role, each named once.", nameof(roles));
        }

        if (!ceremonies.Contains(AuthenticatorCeremony.Verify) || ceremonies.Distinct().Count() != ceremonies.Count)
        {
            throw new ArgumentException("A method can at least verify, and names each ceremony once.", nameof(ceremonies));
        }

        if (amr.Count == 0 || amr.Distinct(StringComparer.Ordinal).Count() != amr.Count || amr.Any(v => !RegisteredAmr.Contains(v)))
        {
            throw new ArgumentException("A method emits at least one RFC 8176 value, each once.", nameof(amr));
        }

        if (assurance is { Restricted: true, PhishingResistant: true })
        {
            throw new ArgumentException("A restricted method cannot be phishing resistant.", nameof(assurance));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxFailures, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.FailureWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limits.LockDuration, TimeSpan.Zero);
        foreach (var action in new[] { audit.Enroll, audit.Remove, audit.VerifyFailed })
        {
            if (string.IsNullOrEmpty(action) || !action.StartsWith("user.mfa.", StringComparison.Ordinal))
            {
                throw new ArgumentException("Audit actions start with 'user.mfa.'.", nameof(audit));
            }
        }

        MethodId = methodId;
        Factor = factor;
        Roles = [.. roles];
        Ceremonies = [.. ceremonies];
        Assurance = assurance;
        Amr = [.. amr];
        Limits = limits;
        Audit = audit;
    }

    public string MethodId { get; }

    public FactorType Factor { get; }

    public IReadOnlyList<AuthenticatorRole> Roles { get; }

    public IReadOnlyList<AuthenticatorCeremony> Ceremonies { get; }

    public AuthenticatorAssurance Assurance { get; }

    /// <summary>The values recorded in the session after this method succeeded, in the order given.</summary>
    public IReadOnlyList<string> Amr { get; }

    public AuthenticatorLimits Limits { get; }

    public AuthenticatorAuditActions Audit { get; }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,31}$")]
    private static partial Regex MethodIdPattern();
}

/// <summary>What the person needs to enrol, as a method gives it: names and values, each shown to them once (a secret, a QR address, recovery codes). Nothing here is stored by the caller.</summary>
public sealed record AuthenticatorEnrollment(IReadOnlyDictionary<string, string> Data);

/// <summary>Who the enrolment is for, as the person's authenticator app or device shows it.</summary>
public sealed record EnrollmentContext(string Issuer, string AccountName);

/// <summary>
/// One way to prove who a person is (FR-MFA-008, ADR-020). The caller checks the descriptor before it asks for a ceremony the method did not declare; asking anyway throws
/// <see cref="NotSupportedException"/>. Every operation is for one organization. A response is checked only after the first factor succeeded, as for <see cref="IMfaService"/>.
/// </summary>
public interface IAuthenticator
{
    AuthenticatorDescriptor Descriptor { get; }

    /// <summary>
    /// Whether a typed response has this method's form (six digits, a recovery code, a PIN). The sign-in has one input field for every method the person has: it passes the response to the first enrolled method
    /// that recognizes it, so a response of another form is not counted against this method's limit. A pure check, it says nothing about whether the response is right.
    /// </summary>
    bool Recognizes(string? response);

    Task<bool> IsEnrolledAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <returns>What to show the person, or <c>null</c> when they cannot enrol now (already enrolled, or the method needs another factor first).</returns>
    Task<AuthenticatorEnrollment?> BeginEnrollAsync(Guid organizationId, Guid userId, EnrollmentContext context, CancellationToken cancellationToken);

    Task<MfaOutcome> CompleteEnrollAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken);

    Task<MfaOutcome> VerifyAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken);

    Task<MfaOutcome> RemoveAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken);
}

/// <summary>The methods the installation has, found by capability. Module 009 builds its steps from this and never names a method.</summary>
public interface IAuthenticatorRegistry
{
    IReadOnlyList<IAuthenticator> All { get; }

    IAuthenticator? Find(string methodId);

    IReadOnlyList<IAuthenticator> With(AuthenticatorRole role);

    /// <summary>The methods of the role that this person has enrolled, the strongest first (ties in registration order).</summary>
    Task<IReadOnlyList<IAuthenticator>> EnrolledAsync(Guid organizationId, Guid userId, AuthenticatorRole role, CancellationToken cancellationToken);
}
