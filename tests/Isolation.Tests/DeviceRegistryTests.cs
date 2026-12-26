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

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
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

        public void Dispose() => _key.Dispose();
    }

    private readonly Clock _clock = new();

    private async Task<T> InAsync<T>(Guid organization, Func<NpgsqlUnitOfWork, DeviceEnrollment, Task<T>> work)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        var service = new DeviceEnrollment(new PostgresDeviceStore(uow), uow, new OutboxAuditWriter(uow), new PostgresEventOutbox(uow), new Correlation(), _clock);
        return await work(uow, service);
    }

    private Task<DeviceChallenge> ChallengeAsync(Guid organization, Guid user) => InAsync(organization, (_, s) => s.ChallengeAsync(organization, user, DeviceProofPurpose.Enroll, default));

    private Task<Result<Guid>> EnrollAsync(Guid organization, Guid user, DevicePublicKey key, DeviceProof proof, string label = "Laptop") =>
        InAsync(organization, (_, s) => s.RequestAsync(organization, user, Issuer, new DeviceEnrollmentRequest(key, proof, label), default));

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
}
