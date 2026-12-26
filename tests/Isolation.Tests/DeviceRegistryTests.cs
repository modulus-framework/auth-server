using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>The device registry (FR-SES-005, FR-SES-010, AS-SES-07, AS-SES-15; ADR-019): a device is enrolled by proving possession of its key. Real PostgreSQL, application role.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class DeviceRegistryTests(PostgresFixture pg)
{
    private const string Issuer = "https://d.auth.localhost/";

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "d", new Uri("https://d.auth.localhost/"));
    }

    private sealed class Admin(Guid? id = null) : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", id ?? Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-device";
    }

    private sealed class NoTokens : Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker
    {
        public Task<int> RevokeForSessionAsync(Guid organization, Guid session, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed record Acting(string Type, Guid Id) : ICurrentActor
    {
        public EventActor Actor => new(Type, Id);
    }

    private sealed class Clock : IClock
    {
        public TimeSpan Ahead { get; set; }

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed class Key : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public DevicePublicKey Public
        {
            get
            {
                var p = _key.ExportParameters(false);
                return new("EC", "P-256", Url(p.Q.X!), Url(p.Q.Y!));
            }
        }

        public DeviceProof Sign(DeviceChallenge challenge, Guid user, string issuer = Issuer) => new(
            challenge.Id, challenge.Nonce,
            Url(_key.SignData(Encoding.UTF8.GetBytes(DeviceProofs.Message(DeviceProofPurpose.Enroll, issuer, user, challenge.Id, challenge.Nonce)), HashAlgorithmName.SHA256)));

        private static string Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>What an approving device signs: the challenge, the person and the device being approved (ADR-019).</summary>
        public string SignApproval(DeviceChallenge challenge, Guid user, Guid target, string issuer = Issuer) =>
            Url(_key.SignData(Encoding.UTF8.GetBytes(DeviceProofs.ApprovalMessage(issuer, user, challenge.Id, challenge.Nonce, target)), HashAlgorithmName.SHA256));

        public void Dispose() => _key.Dispose();
    }

    private Task<Result<DeviceChallenge>> ApprovalChallengeAsync(Guid organization, Guid user, Guid approver, Guid target) =>
        InAsync(organization, (_, s) => s.ApprovalChallengeAsync(organization, user, approver, target, default));

    private Task<Result<DeviceDto>> ApproveFromAsync(Guid organization, Guid user, Guid target, Guid approver, Guid challenge, string signature) =>
        InAsync(organization, (_, s) => s.ApproveAsync(organization, user, Issuer, target, new DeviceApproval(approver, challenge, signature), default));

    /// <summary>A person with an Approved device (the approver) and a Pending one, enrolled with the keys returned.</summary>
    private async Task<(Guid Approver, Key ApproverKey, Guid Target, Key TargetKey)> ApproverAndPendingAsync(Guid organization, Guid user)
    {
        var approverKey = new Key();
        var targetKey = new Key();
        var approver = await EnrolledAsync(organization, user, approverKey);
        Assert.True((await DecideAsync(organization, user, approver, DeviceDecision.Approve)).IsSuccess);
        var target = await EnrolledAsync(organization, user, targetKey);
        return (approver, approverKey, target, targetKey);
    }

    private readonly Clock _clock = new();

    private async Task<T> InAsync<T>(Guid organization, Func<NpgsqlUnitOfWork, DeviceEnrollment, Task<T>> work)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        var service = new DeviceEnrollment(new PostgresDeviceStore(uow), uow, new OutboxAuditWriter(uow), new PostgresEventOutbox(uow), new Correlation(), _clock);
        return await work(uow, service);
    }

    private Task<DeviceChallenge> ChallengeAsync(Guid organization, Guid user) => InAsync(organization, (_, s) => s.ChallengeAsync(organization, user, DeviceProofPurpose.Enroll, default));

    private Task<Result<Guid>> EnrollAsync(Guid organization, Guid user, DevicePublicKey key, DeviceProof proof, string label = "Laptop", string? code = null) =>
        InAsync(organization, (_, s) => s.RequestAsync(organization, user, Issuer, new DeviceEnrollmentRequest(key, proof, label, code), default));

    private sealed class Users(bool exists = true) : IUserDirectory
    {
        public Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(exists);
    }

    private async Task<EnrollmentCodeDto> IssueAsync(Guid organization, Guid user)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var handler = new IssueEnrollmentCodeHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Admin(), new Users(), _clock);
        var result = await handler.HandleAsync(new IssueEnrollmentCodeCommand(user), default);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        await uow.CommitAsync(default);
        return result.Value;
    }

    private async Task<string> ScalarWithCodeAsync(string sql, Guid organization, Guid user, string code)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        command.Parameters.AddWithValue("u", user);
        command.Parameters.AddWithValue("c", code);
        return (await command.ExecuteScalarAsync())?.ToString() ?? string.Empty;
    }

    private async Task SetApprovalAsync(Guid organization, string approval, int version = 0)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var handler = new ReplaceDevicePolicyHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Admin(), new PostgresEventOutbox(uow), new Correlation(), _clock);
        var result = await handler.HandleAsync(new ReplaceDevicePolicyCommand(DeviceModes.Monitor, approval, 3, null, version), default);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        await uow.CommitAsync(default);
    }

    private async Task<Result<Guid>> EnrollWithCodeAsync(Guid organization, Guid user, Key key, string? code)
    {
        var challenge = await ChallengeAsync(organization, user);
        return await EnrollAsync(organization, user, key.Public, key.Sign(challenge, user), "Laptop", code);
    }

    private async Task<Guid> EnrolledAsync(Guid organization, Guid user, Key key)
    {
        var challenge = await ChallengeAsync(organization, user);
        var result = await EnrollAsync(organization, user, key.Public, key.Sign(challenge, user));
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    private async Task<Result<DeviceDecided>> DecideAsync(Guid organization, Guid user, Guid device, DeviceDecision decision)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var handler = new DecideDeviceHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Admin(), new PostgresEventOutbox(uow), new Correlation(), _clock, new NoTokens());
        var result = await handler.DecideAsync(user, device, decision, default);
        if (result.IsSuccess)
        {
            await uow.CommitAsync(default);
        }

        return result;
    }

    private async Task<IReadOnlyList<DeviceDto>> ListAsync(Guid organization, Guid user) =>
        await InAsync(organization, (_, s) => s.ListOwnAsync(organization, user, default));

    private async Task<string> StateAsync(Guid organization, Guid user, Guid device) => (await ListAsync(organization, user)).Single(d => d.Id == device).State;

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        return (await command.ExecuteScalarAsync())?.ToString() ?? string.Empty;
    }

    [Fact]
    [Trait("FR", "FR-SES-005")]
    [Trait("FR", "FR-SES-012")]
    [Trait("AS", "AS-SES-17")]
    public async Task A_proven_key_becomes_a_pending_device_and_neither_the_key_nor_the_label_leaves_its_row()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using var key = new Key();

        var id = await EnrolledAsync(organization, user, key);

        var device = Assert.Single(await ListAsync(organization, user));
        Assert.Equal((id, "Pending", "Laptop", "webcrypto-p256"), (device.Id, device.State, device.Label, device.ProofType));
        Assert.Equal(43, device.KeyThumbprint.Length);
        var queued = await ScalarAsync("SELECT string_agg(payload::text, ' ') FROM core.outbox_messages WHERE organization_id = @o", organization);
        Assert.Contains(id.ToString(), queued, StringComparison.Ordinal);
        Assert.DoesNotContain(key.Public.X, queued, StringComparison.Ordinal);
        Assert.DoesNotContain("Laptop", queued, StringComparison.Ordinal);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.enrollment_request'", organization));
    }

    [Theory]
    [Trait("FR", "FR-SES-005")]
    [Trait("AS", "AS-SES-07")]
    [InlineData("another key signs")]
    [InlineData("another person's challenge")]
    [InlineData("another issuer")]
    [InlineData("the challenge was used")]
    [InlineData("the challenge is old")]
    [InlineData("no such challenge")]
    public async Task Without_proof_of_possession_of_the_key_nothing_is_registered(string how)
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        using var key = new Key();
        using var thief = new Key();
        var challenge = await ChallengeAsync(organization, how == "another person's challenge" ? other : user);
        var proof = how switch
        {
            "another key signs" => thief.Sign(challenge, user),
            "another issuer" => key.Sign(challenge, user, "https://elsewhere.auth.localhost/"),
            "no such challenge" => key.Sign(challenge with { Id = Guid.CreateVersion7() }, user),
            _ => key.Sign(challenge, user),
        };
        if (how == "the challenge was used")
        {
            await EnrollAsync(organization, user, key.Public, thief.Sign(challenge, user)); // a wrong signature spends it too
        }

        if (how == "the challenge is old")
        {
            _clock.Ahead = TimeSpan.FromSeconds(61);
        }

        var result = await EnrollAsync(organization, user, key.Public, proof);

        Assert.Equal("device.proof_invalid", result.Error.Code);
        Assert.Empty(await ListAsync(organization, user));
    }

    [Fact]
    [Trait("FR", "FR-SES-005")]
    public async Task A_key_that_is_not_a_point_on_the_curve_or_a_label_that_cannot_be_shown_is_refused()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using var key = new Key();
        var broken = key.Public with { Y = key.Public.X };

        Assert.Equal("device.proof_invalid", (await EnrollAsync(organization, user, broken, key.Sign(await ChallengeAsync(organization, user), user))).Error.Code);
        Assert.Equal("device.label_invalid", (await EnrollAsync(organization, user, key.Public, key.Sign(await ChallengeAsync(organization, user), user), "a\nb")).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-SES-010")]
    [Trait("AS", "AS-SES-15")]
    public async Task A_person_holds_at_most_three_devices_and_one_key_serves_one_registration()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        using Key first = new(), second = new(), third = new(), fourth = new();
        var id = await EnrolledAsync(organization, user, first);
        await EnrolledAsync(organization, user, second);
        await EnrolledAsync(organization, user, third);

        var full = await EnrollAsync(organization, user, fourth.Public, fourth.Sign(await ChallengeAsync(organization, user), user));
        Assert.Equal("device.limit_reached", full.Error.Code);
        var again = await EnrollAsync(organization, other, first.Public, first.Sign(await ChallengeAsync(organization, other), other));
        Assert.Equal("device.key_registered", again.Error.Code);

        Assert.True((await DecideAsync(organization, user, id, DeviceDecision.Reject)).IsSuccess);
        await EnrolledAsync(organization, user, fourth);
    }

    [Fact]
    [Trait("FR", "FR-SES-010")]
    public async Task A_device_moves_only_along_its_state_machine()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using var key = new Key();
        var id = await EnrolledAsync(organization, user, key);

        async Task StepAsync(DeviceDecision decision, string? state)
        {
            var result = await DecideAsync(organization, user, id, decision);
            Assert.Equal(state is null ? "device.state_invalid" : null, result.IsFailure ? result.Error.Code : null);
            if (state is not null)
            {
                Assert.Equal(state, await StateAsync(organization, user, id));
            }
        }

        await StepAsync(DeviceDecision.Suspend, null);
        await StepAsync(DeviceDecision.Reinstate, null);
        await StepAsync(DeviceDecision.Approve, "Approved");
        await StepAsync(DeviceDecision.Approve, "Approved"); // again is no error
        await StepAsync(DeviceDecision.Reject, null);
        await StepAsync(DeviceDecision.Suspend, "Suspended");
        await StepAsync(DeviceDecision.Approve, null);
        await StepAsync(DeviceDecision.Reinstate, "Approved");
        await StepAsync(DeviceDecision.Revoke, "Revoked");
        await StepAsync(DeviceDecision.Reinstate, null);
        await StepAsync(DeviceDecision.Approve, null);
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task A_request_nobody_decided_expires_after_three_days()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using var key = new Key();
        var id = await EnrolledAsync(organization, user, key);

        _clock.Ahead = TimeSpan.FromHours(72);

        Assert.Equal("Expired", await StateAsync(organization, user, id));
        Assert.Equal("device.state_invalid", (await DecideAsync(organization, user, id, DeviceDecision.Approve)).Error.Code);
    }

    [Theory]
    [Trait("FR", "FR-SES-006")]
    [Trait("AS", "AS-SES-08")]
    [InlineData("user", true)]
    [InlineData("platform_admin", true)]
    [InlineData("client", false)]
    public async Task Only_a_person_with_an_approved_device_of_their_own_can_enforce(string type, bool accepted)
    {
        Guid organization = Guid.CreateVersion7(), person = Guid.CreateVersion7();
        using var key = new Key();
        var id = await EnrolledAsync(organization, person, key);
        Assert.True((await DecideAsync(organization, person, id, DeviceDecision.Approve)).IsSuccess);
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var handler = new ReplaceDevicePolicyHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Acting(type, person), new PostgresEventOutbox(uow), new Correlation(), _clock);

        var result = await handler.HandleAsync(new ReplaceDevicePolicyCommand("enforce", "admin", 3, "lock down", 0), default);

        Assert.Equal(accepted ? null : "device.self_lockout", result.IsFailure ? result.Error.Code : null);
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task An_administrator_cannot_approve_a_device_of_their_own_but_another_administrator_can()
    {
        Guid organization = Guid.CreateVersion7(), admin = Guid.CreateVersion7();
        using var key = new Key();
        var id = await EnrolledAsync(organization, admin, key);

        await using (var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization)))
        {
            await uow.BeginAsync(default);
            var self = new DecideDeviceHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Acting("user", admin), new PostgresEventOutbox(uow), new Correlation(), _clock, new NoTokens());
            var refused = await self.DecideAsync(admin, id, DeviceDecision.Approve, default);
            Assert.Equal("device.self_approval", refused.Error.Code);
            await uow.RollbackAsync(default);
        }

        Assert.Equal("Pending", await StateAsync(organization, admin, id));
        Assert.True((await DecideAsync(organization, admin, id, DeviceDecision.Reject)).IsSuccess, "a person may still turn down their own request");
        var other = await EnrolledAsync(organization, admin, new Key());
        Assert.True((await DecideAsync(organization, admin, other, DeviceDecision.Approve)).IsSuccess, "another administrator's decision is not a self-approval");
    }

    [Fact]
    [Trait("FR", "FR-SES-010")]
    public async Task A_person_revokes_their_own_device_only_and_another_organization_sees_none()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        using var key = new Key();
        var id = await EnrolledAsync(organization, user, key);

        Assert.Null(await InAsync(organization, (_, s) => s.RevokeOwnAsync(organization, other, id, default)));
        Assert.Empty(await ListAsync(Guid.CreateVersion7(), user));
        Assert.Equal("device.not_found", (await DecideAsync(Guid.CreateVersion7(), user, id, DeviceDecision.Approve)).Error.Code);
        Assert.Equal("device.not_found", (await DecideAsync(organization, other, id, DeviceDecision.Approve)).Error.Code);

        Assert.NotNull(await InAsync(organization, (_, s) => s.RevokeOwnAsync(organization, user, id, default)));
        Assert.Equal("Rejected", await StateAsync(organization, user, id)); // it had not been approved yet
        Assert.Null(await InAsync(organization, (_, s) => s.RevokeOwnAsync(organization, user, id, default)));
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-14")]
    public async Task A_code_approves_the_device_it_is_used_with_once_and_is_stored_hashed()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using Key first = new(), second = new();
        var issued = await IssueAsync(organization, user);

        Assert.Matches("^[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{5}-[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{5}$", issued.Code);
        Assert.Equal("1", await ScalarWithCodeAsync("SELECT count(*) FROM sessions.device_enrollment_codes WHERE organization_id = @o AND user_id = @u AND code_hash = sha256(convert_to(replace(@c, '-', ''), 'UTF8'))", organization, user, issued.Code));
        Assert.Equal("0", await ScalarWithCodeAsync("SELECT count(*) FROM sessions.device_enrollment_codes WHERE organization_id = @o AND convert_to(@c, 'UTF8') = code_hash", organization, user, issued.Code));

        var id = await EnrollWithCodeAsync(organization, user, first, issued.Code);

        Assert.True(id.IsSuccess, id.IsFailure ? id.Error.Code : null);
        Assert.Equal("Approved", await StateAsync(organization, user, id.Value));
        Assert.Equal("device.enrollment_code_invalid", (await EnrollWithCodeAsync(organization, user, second, issued.Code)).Error.Code);
        Assert.Single(await ListAsync(organization, user));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.enrollment_code_use'", organization));
    }

    [Theory]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-14")]
    [InlineData("another person's code")]
    [InlineData("an expired code")]
    [InlineData("a mistyped code")]
    public async Task A_code_of_another_person_an_expired_one_or_a_wrong_one_approves_nothing(string how)
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        using var key = new Key();
        var issued = await IssueAsync(organization, how == "another person's code" ? other : user);
        var code = how == "a mistyped code" ? (issued.Code[..^1] + (issued.Code[^1] == 'A' ? 'B' : 'A')) : issued.Code;
        if (how == "an expired code")
        {
            _clock.Ahead = TimeSpan.FromHours(25);
        }

        var result = await EnrollWithCodeAsync(organization, user, key, code);

        Assert.Equal("device.enrollment_code_invalid", result.Error.Code);
        Assert.Empty(await ListAsync(organization, user));
        _clock.Ahead = TimeSpan.Zero;
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-14")]
    public async Task Where_codes_are_the_approval_a_request_without_one_is_refused_and_a_code_still_works()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        using Key without = new(), with = new();
        await SetApprovalAsync(organization, "enrollment-code");

        Assert.Equal("device.enrollment_code_required", (await EnrollWithCodeAsync(organization, user, without, null)).Error.Code);
        Assert.Empty(await ListAsync(organization, user));

        var issued = await IssueAsync(organization, user);
        Assert.True((await EnrollWithCodeAsync(organization, user, with, issued.Code)).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-14")]
    public async Task A_code_is_issued_only_to_a_person_of_the_organization()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var handler = new IssueEnrollmentCodeHandler(new PostgresDeviceStore(uow), new Accessor(organization), new Admin(), new Users(exists: false), _clock);

        Assert.Equal("user.not_found", (await handler.HandleAsync(new IssueEnrollmentCodeCommand(user), default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task Only_a_registration_left_waiting_is_published_as_waiting()
    {
        const string Waiting = "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'device.enrollment_requested' AND payload::text ~* '\"waiting\" ?: ?true'";
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();

        Assert.True((await EnrollWithCodeAsync(organization, user, new Key(), (await IssueAsync(organization, user)).Code)).IsSuccess);
        Assert.Equal("0", await ScalarAsync(Waiting, organization));

        await EnrolledAsync(organization, user, new Key());
        Assert.Equal("1", await ScalarAsync(Waiting, organization));
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task An_approved_device_of_the_same_person_approves_a_pending_one_with_a_signed_challenge_once()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SetApprovalAsync(organization, "existing-device");
        var (approver, approverKey, target, _) = await ApproverAndPendingAsync(organization, user);

        var challenge = await ApprovalChallengeAsync(organization, user, approver, target);
        Assert.True(challenge.IsSuccess, challenge.IsFailure ? challenge.Error.Code : null);
        var approved = await ApproveFromAsync(organization, user, target, approver, challenge.Value.Id, approverKey.SignApproval(challenge.Value, user, target));

        Assert.True(approved.IsSuccess, approved.IsFailure ? approved.Error.Code : null);
        Assert.Equal("Approved", await StateAsync(organization, user, target));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.approve_by_device'", organization));
    }

    [Theory]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    [InlineData("the challenge is used again for another device")]
    [InlineData("the challenge names another device")]
    [InlineData("another approver signs")]
    [InlineData("the target's own key signs")]
    public async Task A_challenge_approves_only_the_device_and_approver_it_was_made_for_and_only_once(string how)
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SetApprovalAsync(organization, "existing-device");
        var (approver, approverKey, target, targetKey) = await ApproverAndPendingAsync(organization, user);
        var other = await EnrolledAsync(organization, user, new Key());
        var (otherApprover, otherApproverKey, _, _) = await ApproverAndPendingAsync(organization, Guid.CreateVersion7());
        if (how == "the challenge is used again for another device")
        {
            var first = await ApprovalChallengeAsync(organization, user, approver, target);
            Assert.True((await ApproveFromAsync(organization, user, target, approver, first.Value.Id, approverKey.SignApproval(first.Value, user, target))).IsSuccess);
            var again = await ApprovalChallengeAsync(organization, user, approver, other);
            Assert.True(again.IsSuccess);
            var reused = await ApproveFromAsync(organization, user, other, approver, first.Value.Id, approverKey.SignApproval(first.Value, user, other));
            Assert.Equal("device.proof_invalid", reused.Error.Code);
            Assert.Equal("Pending", await StateAsync(organization, user, other));
            return;
        }

        var challenge = await ApprovalChallengeAsync(organization, user, approver, target);
        Assert.True(challenge.IsSuccess);
        var result = how switch
        {
            "the challenge names another device" => await ApproveFromAsync(organization, user, other, approver, challenge.Value.Id, approverKey.SignApproval(challenge.Value, user, other)),
            "another approver signs" => await ApproveFromAsync(organization, user, target, otherApprover, challenge.Value.Id, otherApproverKey.SignApproval(challenge.Value, user, target)),
            _ => await ApproveFromAsync(organization, user, target, approver, challenge.Value.Id, targetKey.SignApproval(challenge.Value, user, target)),
        };

        Assert.Equal("device.proof_invalid", result.Error.Code);
        Assert.Equal("Pending", await StateAsync(organization, user, target));
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task Only_an_approved_device_of_the_same_person_that_is_not_the_target_can_ask_for_or_give_an_approval()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SetApprovalAsync(organization, "existing-device");
        var (approver, _, target, _) = await ApproverAndPendingAsync(organization, user);
        var pending = await EnrolledAsync(organization, user, new Key());
        var (strangerApprover, _, _, _) = await ApproverAndPendingAsync(organization, Guid.CreateVersion7());

        Assert.Equal("device.approver_invalid", (await ApprovalChallengeAsync(organization, user, pending, target)).Error.Code);
        Assert.Equal("device.approver_invalid", (await ApprovalChallengeAsync(organization, user, target, target)).Error.Code);
        Assert.Equal("device.approver_invalid", (await ApprovalChallengeAsync(organization, user, strangerApprover, target)).Error.Code);
        Assert.Equal("device.not_found", (await ApprovalChallengeAsync(organization, user, approver, Guid.CreateVersion7())).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task An_approval_challenge_expires_after_a_minute()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SetApprovalAsync(organization, "existing-device");
        var (approver, approverKey, target, _) = await ApproverAndPendingAsync(organization, user);
        var challenge = await ApprovalChallengeAsync(organization, user, approver, target);

        _clock.Ahead = TimeSpan.FromSeconds(61);

        Assert.Equal("device.proof_invalid", (await ApproveFromAsync(organization, user, target, approver, challenge.Value.Id, approverKey.SignApproval(challenge.Value, user, target))).Error.Code);
        Assert.Equal("Pending", await StateAsync(organization, user, target));
    }

    [Theory]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    [InlineData("admin")]
    [InlineData("enrollment-code")]
    public async Task Where_the_organization_approves_otherwise_no_device_approves_another_even_with_a_challenge_from_before(string approval)
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SetApprovalAsync(organization, "existing-device");
        var (approver, approverKey, target, _) = await ApproverAndPendingAsync(organization, user);
        var challenge = await ApprovalChallengeAsync(organization, user, approver, target);

        await SetApprovalAsync(organization, approval, version: 1);

        Assert.Equal("device.approval_mode_forbidden", (await ApprovalChallengeAsync(organization, user, approver, target)).Error.Code);
        var approved = await ApproveFromAsync(organization, user, target, approver, challenge.Value.Id, approverKey.SignApproval(challenge.Value, user, target));
        Assert.Equal("device.approval_mode_forbidden", approved.Error.Code);
        Assert.Equal("Pending", await StateAsync(organization, user, target));
    }
}
