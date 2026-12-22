using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Tests;

/// <summary>The authenticator contract (FR-MFA-008, ADR-020): descriptors are validated and code-defined, the registry orders by capability, and TOTP and recovery codes are delivered through it.</summary>
public sealed class AuthenticatorContractTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private static AuthenticatorDescriptor Descriptor(
        string id = "test_otp",
        AuthenticatorRole[]? roles = null,
        AuthenticatorCeremony[]? ceremonies = null,
        AuthenticatorAssurance? assurance = null,
        string[]? amr = null,
        AuthenticatorLimits? limits = null,
        AuthenticatorAuditActions? audit = null) =>
        new(id, FactorType.Possession, roles ?? [AuthenticatorRole.Secondary], ceremonies ?? [AuthenticatorCeremony.Enroll, AuthenticatorCeremony.Verify], assurance ?? AuthenticatorAssurance.None,
            amr ?? ["otp"], limits ?? new AuthenticatorLimits(5, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)), audit ?? new AuthenticatorAuditActions("user.mfa.test_enroll", "user.mfa.test_remove", "user.mfa.verify"));

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public void A_descriptor_that_over_claims_or_is_incomplete_is_refused_at_creation()
    {
        Assert.NotNull(Descriptor());
        Assert.Throws<ArgumentException>(() => Descriptor(id: "TOTP"));
        Assert.Throws<ArgumentException>(() => Descriptor(id: "a"));
        Assert.Throws<ArgumentException>(() => Descriptor(roles: []));
        Assert.Throws<ArgumentException>(() => Descriptor(ceremonies: [AuthenticatorCeremony.Enroll])); // a method that cannot verify is not an authenticator
        Assert.Throws<ArgumentException>(() => Descriptor(amr: []));
        Assert.Throws<ArgumentException>(() => Descriptor(amr: ["otp", "otp"]));
        Assert.Throws<ArgumentException>(() => Descriptor(amr: ["made_up"])); // RFC 8176 values only
        Assert.Throws<ArgumentException>(() => Descriptor(assurance: new AuthenticatorAssurance(PhishingResistant: true, DeviceBound: false, UserVerification: false, Restricted: true))); // SMS-like and phishing resistant at once
        Assert.Throws<ArgumentException>(() => Descriptor(audit: new AuthenticatorAuditActions("user.sign_in", "user.mfa.x", "user.mfa.verify"))); // the history reads user.mfa.*
        Assert.Throws<ArgumentOutOfRangeException>(() => Descriptor(limits: new AuthenticatorLimits(0, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1))));
        Assert.Throws<ArgumentOutOfRangeException>(() => Descriptor(limits: new AuthenticatorLimits(5, TimeSpan.Zero, TimeSpan.FromMinutes(1))));
    }

    private sealed class Fake(AuthenticatorDescriptor descriptor, bool enrolled = true, MfaOutcome verify = MfaOutcome.Success) : IAuthenticator
    {
        public AuthenticatorDescriptor Descriptor { get; } = descriptor;

        public bool Recognizes(string? response) => true;

        public Task<bool> IsEnrolledAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(enrolled);

        public Task<AuthenticatorEnrollment?> BeginEnrollAsync(Guid organizationId, Guid userId, EnrollmentContext context, CancellationToken cancellationToken) =>
            Task.FromResult<AuthenticatorEnrollment?>(new AuthenticatorEnrollment(new Dictionary<string, string> { ["challenge"] = "x" }));

        public Task<MfaOutcome> CompleteEnrollAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => Task.FromResult(MfaOutcome.Success);

        public Task<MfaOutcome> VerifyAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => Task.FromResult(verify);

        public Task<MfaOutcome> RemoveAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => Task.FromResult(MfaOutcome.Success);
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public void The_registry_refuses_two_methods_with_one_id_and_finds_methods_by_role()
    {
        var a = new Fake(Descriptor("method_a"));
        var recovery = new Fake(Descriptor("method_r", roles: [AuthenticatorRole.Recovery]));
        var registry = new AuthenticatorRegistry([a, recovery]);

        Assert.Throws<ArgumentException>(() => new AuthenticatorRegistry([a, new Fake(Descriptor("method_a"))]));
        Assert.Same(a, registry.Find("method_a"));
        Assert.Null(registry.Find("nope"));
        Assert.Equal(["method_a"], registry.With(AuthenticatorRole.Secondary).Select(m => m.Descriptor.MethodId));
        Assert.Equal(["method_r"], registry.With(AuthenticatorRole.Recovery).Select(m => m.Descriptor.MethodId));
        Assert.Empty(registry.With(AuthenticatorRole.Primary));
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public async Task The_enrolled_methods_of_a_user_are_ordered_by_assurance_never_by_name_and_only_those_enrolled_are_listed()
    {
        var restricted = new Fake(Descriptor("aaa_sms", assurance: new AuthenticatorAssurance(false, false, false, Restricted: true), amr: ["sms"]));
        var plain = new Fake(Descriptor("bbb_plain"));
        var strong = new Fake(Descriptor("zzz_key", assurance: new AuthenticatorAssurance(PhishingResistant: true, DeviceBound: true, UserVerification: true, Restricted: false), amr: ["hwk"]));
        var absent = new Fake(Descriptor("ccc_absent"), enrolled: false);
        var registry = new AuthenticatorRegistry([restricted, plain, absent, strong]);

        var listed = await registry.EnrolledAsync(Org, User, AuthenticatorRole.Secondary, default);

        Assert.Equal(["zzz_key", "bbb_plain", "aaa_sms"], listed.Select(m => m.Descriptor.MethodId));
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public void TOTP_and_recovery_codes_are_described_through_the_contract_with_the_amr_values_the_login_already_records()
    {
        var totp = TotpAuthenticator.Describe();
        var recovery = RecoveryCodeAuthenticator.Describe();

        Assert.Equal(("totp", FactorType.Possession), (totp.MethodId, totp.Factor));
        Assert.Equal([AuthenticatorRole.Secondary], totp.Roles);
        Assert.Equal(["otp", "mfa"], totp.Amr);
        Assert.Contains(AuthenticatorCeremony.Remove, totp.Ceremonies);
        Assert.Equal(AuthenticatorAssurance.None, totp.Assurance); // a phone app code can be phished: it claims nothing more

        Assert.Equal(("recovery_code", FactorType.Possession), (recovery.MethodId, recovery.Factor));
        Assert.Equal([AuthenticatorRole.Recovery], recovery.Roles);
        Assert.Equal(["mfa"], recovery.Amr);
        Assert.DoesNotContain(AuthenticatorCeremony.Remove, recovery.Ceremonies);
        Assert.Equal(AuthenticatorAssurance.None, recovery.Assurance);

        Assert.StartsWith("user.mfa.", totp.Audit.Enroll, StringComparison.Ordinal);
        Assert.Equal("user.mfa.verify", totp.Audit.VerifyFailed);
        Assert.Equal("user.mfa.recovery_codes.regenerate", recovery.Audit.Enroll); // the same names the history already shows
    }

    /// <summary>Records which operation of the module's own service each ceremony of the contract reaches.</summary>
    private sealed class Service : IMfaService
    {
        public List<string> Calls { get; } = [];

        public Task<TotpEnrollment?> BeginTotpEnrollmentAsync(Guid o, Guid u, string issuer, string account, CancellationToken c) { Calls.Add($"begin {issuer} {account}"); return Task.FromResult<TotpEnrollment?>(new TotpEnrollment("SECRET", "otpauth://totp/x")); }

        public Task<MfaOutcome> ConfirmTotpEnrollmentAsync(Guid o, Guid u, string? code, CancellationToken c) { Calls.Add($"confirm {code}"); return Task.FromResult(MfaOutcome.Success); }

        public Task<MfaOutcome> VerifyTotpAsync(Guid o, Guid u, string? code, CancellationToken c) { Calls.Add($"verify {code}"); return Task.FromResult(MfaOutcome.Invalid); }

        public Task<bool> HasActiveTotpAsync(Guid o, Guid u, CancellationToken c) => Task.FromResult(true);

        public Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(Guid o, Guid u, CancellationToken c) { Calls.Add("regenerate"); return Task.FromResult<IReadOnlyList<string>?>(["AAAA-AAAA-AAAA-AAAA", "BBBB-BBBB-BBBB-BBBB"]); }

        public Task<MfaOutcome> VerifyRecoveryCodeAsync(Guid o, Guid u, string? code, CancellationToken c) { Calls.Add($"recovery {code}"); return Task.FromResult(MfaOutcome.Success); }

        public Task<int> RemainingRecoveryCodesAsync(Guid o, Guid u, CancellationToken c) => Task.FromResult(3);

        public Task<string> CreateLoginChallengeAsync(Guid o, Guid u, CancellationToken c) => throw new NotSupportedException();

        public Task<Guid?> ResolveEnrollmentChallengeAsync(Guid o, string? t, CancellationToken c) => throw new NotSupportedException();

        public Task<bool> CompleteEnrollmentChallengeAsync(Guid o, string? t, CancellationToken c) => throw new NotSupportedException();

        public Task<Guid?> ResolveLoginChallengeAsync(Guid o, string? t, CancellationToken c) => throw new NotSupportedException();

        public Task<bool> ConsumeLoginChallengeAsync(Guid o, string? t, CancellationToken c) => throw new NotSupportedException();

        public Task<LoginChallengeResult> VerifyLoginChallengeAsync(Guid o, string? t, string? code, CancellationToken c) => throw new NotSupportedException();

        public Task<MfaOutcome> RemoveTotpAsync(Guid o, Guid u, string? code, CancellationToken c) { Calls.Add($"remove {code}"); return Task.FromResult(MfaOutcome.Success); }
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public async Task The_ceremonies_of_the_contract_reach_the_service_of_the_module_and_the_recovery_codes_are_shown_once_in_the_enrolment()
    {
        var service = new Service();
        var totp = new TotpAuthenticator(service);
        var recovery = new RecoveryCodeAuthenticator(service);

        var begun = await totp.BeginEnrollAsync(Org, User, new EnrollmentContext("Acme", "ada"), default);
        Assert.Equal("SECRET", begun!.Data["secret"]);
        Assert.Equal("otpauth://totp/x", begun.Data["uri"]);
        Assert.Equal(MfaOutcome.Success, await totp.CompleteEnrollAsync(Org, User, "123456", default));
        Assert.Equal(MfaOutcome.Invalid, await totp.VerifyAsync(Org, User, "654321", default));
        Assert.Equal(MfaOutcome.Success, await totp.RemoveAsync(Org, User, "111111", default));
        Assert.True(await totp.IsEnrolledAsync(Org, User, default));

        var codes = await recovery.BeginEnrollAsync(Org, User, new EnrollmentContext("Acme", "ada"), default);
        Assert.Equal("AAAA-AAAA-AAAA-AAAA BBBB-BBBB-BBBB-BBBB", codes!.Data["codes"]);
        Assert.Equal(MfaOutcome.Success, await recovery.CompleteEnrollAsync(Org, User, null, default));
        Assert.Equal(MfaOutcome.Success, await recovery.VerifyAsync(Org, User, "AAAA-AAAA-AAAA-AAAA", default));
        Assert.True(await recovery.IsEnrolledAsync(Org, User, default));
        await Assert.ThrowsAsync<NotSupportedException>(() => recovery.RemoveAsync(Org, User, "x", default)); // not a declared ceremony

        Assert.Equal(["begin Acme ada", "confirm 123456", "verify 654321", "remove 111111", "regenerate", "recovery AAAA-AAAA-AAAA-AAAA"], service.Calls);
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public void Totp_and_recovery_codes_split_what_a_person_types_between_them()
    {
        var totp = new TotpAuthenticator(new Service());
        var recovery = new RecoveryCodeAuthenticator(new Service());
        Assert.True(totp.Recognizes("123456"));
        Assert.False(recovery.Recognizes("123456"));
        Assert.False(totp.Recognizes("ABCD-EFGH-JKLM-NPQR"));
        Assert.True(recovery.Recognizes("ABCD-EFGH-JKLM-NPQR"));
    }
}
