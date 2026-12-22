using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Application;

/// <summary>The registry of FR-MFA-008. Two methods with one id would make one of them unreachable and the other ambiguous, so the registry refuses them when it is made.</summary>
public sealed class AuthenticatorRegistry : IAuthenticatorRegistry
{
    private readonly IReadOnlyList<IAuthenticator> _all;

    public AuthenticatorRegistry(IEnumerable<IAuthenticator> authenticators)
    {
        ArgumentNullException.ThrowIfNull(authenticators);
        _all = [.. authenticators];
        var duplicate = _all.GroupBy(a => a.Descriptor.MethodId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"Two authenticators have the method id '{duplicate.Key}'.", nameof(authenticators));
        }
    }

    public IReadOnlyList<IAuthenticator> All => _all;

    public IAuthenticator? Find(string methodId) => _all.FirstOrDefault(a => string.Equals(a.Descriptor.MethodId, methodId, StringComparison.Ordinal));

    public IReadOnlyList<IAuthenticator> With(AuthenticatorRole role) => [.. _all.Where(a => a.Descriptor.Roles.Contains(role))];

    public async Task<IReadOnlyList<IAuthenticator>> EnrolledAsync(Guid organizationId, Guid userId, AuthenticatorRole role, CancellationToken cancellationToken)
    {
        var enrolled = new List<IAuthenticator>();
        foreach (var method in With(role))
        {
            if (await method.IsEnrolledAsync(organizationId, userId, cancellationToken))
            {
                enrolled.Add(method);
            }
        }

        // OrderByDescending is stable: equal strength keeps the order of registration.
        return [.. enrolled.OrderByDescending(a => a.Descriptor.Assurance.Strength)];
    }
}

/// <summary>TOTP (RFC 6238) as an authenticator: the module's own service behind the contract.</summary>
public sealed class TotpAuthenticator(IMfaService service) : IAuthenticator
{
    public const string MethodId = "totp";

    private static readonly AuthenticatorDescriptor Described = new(
        MethodId,
        FactorType.Possession,
        [AuthenticatorRole.Secondary],
        [AuthenticatorCeremony.Enroll, AuthenticatorCeremony.Verify, AuthenticatorCeremony.Remove],
        AuthenticatorAssurance.None,
        ["otp", "mfa"],
        new AuthenticatorLimits(5, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)),
        new AuthenticatorAuditActions("user.mfa.enroll", "user.mfa.remove", "user.mfa.verify"));

    public static AuthenticatorDescriptor Describe() => Described;

    public AuthenticatorDescriptor Descriptor => Described;

    public bool Recognizes(string? response) => Totp.LooksLikeCode(response);

    public Task<bool> IsEnrolledAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => service.HasActiveTotpAsync(organizationId, userId, cancellationToken);

    public async Task<AuthenticatorEnrollment?> BeginEnrollAsync(Guid organizationId, Guid userId, EnrollmentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return await service.BeginTotpEnrollmentAsync(organizationId, userId, context.Issuer, context.AccountName, cancellationToken) is { } started
            ? new AuthenticatorEnrollment(new Dictionary<string, string> { ["secret"] = started.Secret, ["uri"] = started.OtpAuthUri })
            : null;
    }

    public Task<MfaOutcome> CompleteEnrollAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) =>
        service.ConfirmTotpEnrollmentAsync(organizationId, userId, response, cancellationToken);

    public Task<MfaOutcome> VerifyAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) =>
        service.VerifyTotpAsync(organizationId, userId, response, cancellationToken);

    public Task<MfaOutcome> RemoveAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) =>
        service.RemoveTotpAsync(organizationId, userId, response, cancellationToken);
}

/// <summary>Recovery codes as an authenticator of the recovery role. "Enrolling" generates a new set (and ends the old one); they are shown once, as <c>codes</c>, separated by spaces.</summary>
public sealed class RecoveryCodeAuthenticator(IMfaService service) : IAuthenticator
{
    public const string MethodId = "recovery_code";

    private static readonly AuthenticatorDescriptor Described = new(
        MethodId,
        FactorType.Possession,
        [AuthenticatorRole.Recovery],
        [AuthenticatorCeremony.Enroll, AuthenticatorCeremony.Verify],
        AuthenticatorAssurance.None,
        ["mfa"],
        new AuthenticatorLimits(5, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)),
        new AuthenticatorAuditActions("user.mfa.recovery_codes.regenerate", "user.mfa.remove", "user.mfa.verify"));

    public static AuthenticatorDescriptor Describe() => Described;

    public AuthenticatorDescriptor Descriptor => Described;

    /// <summary>Anything that is not an app code: the same split the sign-in has always made.</summary>
    public bool Recognizes(string? response) => !Totp.LooksLikeCode(response);

    public async Task<bool> IsEnrolledAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => await service.RemainingRecoveryCodesAsync(organizationId, userId, cancellationToken) > 0;

    public async Task<AuthenticatorEnrollment?> BeginEnrollAsync(Guid organizationId, Guid userId, EnrollmentContext context, CancellationToken cancellationToken) =>
        await service.RegenerateRecoveryCodesAsync(organizationId, userId, cancellationToken) is { } codes
            ? new AuthenticatorEnrollment(new Dictionary<string, string> { ["codes"] = string.Join(' ', codes) })
            : null;

    /// <summary>The codes exist once they were generated; there is nothing to confirm.</summary>
    public Task<MfaOutcome> CompleteEnrollAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => Task.FromResult(MfaOutcome.Success);

    public Task<MfaOutcome> VerifyAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) =>
        service.VerifyRecoveryCodeAsync(organizationId, userId, response, cancellationToken);

    public Task<MfaOutcome> RemoveAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Recovery codes are replaced, not removed.");
}
