using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class ReservedSlugTests
{
    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct) { Records.Add(record); return Task.CompletedTask; }
    }

    // Holds exactly the permissions it is given, like the real authorizer: a platform admin without ownership has organization.read only.
    private sealed class Permissions(params string[] allowed) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed.Contains(permission));
    }

    private sealed class StepUp(bool ok) : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(ok);
    }

    private sealed class Actor : ICurrentActor
    {
        public Synvro.BuildingBlocks.Application.Events.EventActor Actor_ { get; } = new("platform_admin", Guid.NewGuid());

        Synvro.BuildingBlocks.Application.Events.EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class PlatformCallerIs(bool yes) : IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(yes);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-5";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Harness
    {
        public Harness(bool owner, bool stepUp = true, bool platformCaller = true)
        {
            var services = new ServiceCollection();
            services.AddSynvroCommands();
            services.AddSingleton<IPlatformCaller>(new PlatformCallerIs(platformCaller));
            services.AddSingleton<IPermissionAuthorizer>(owner ? new Permissions("organization.read", "platform.reserved_slugs.manage") : new Permissions("organization.read"));
            services.AddSingleton<IStepUpVerifier>(new StepUp(stepUp));
            services.AddSingleton<IOrganizationRepository>(Repository);
            services.AddScoped<IUnitOfWork, Uow>();
            services.AddSingleton(Audit);
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<Audit>());
            services.AddSingleton<ICurrentActor, Actor>();
            services.AddSingleton<ICorrelationContext, Correlation>();
            services.AddSingleton<IClock, Clock>();
            services.AddScoped<ICommandHandler<ReplaceReservedSlugsCommand, IReadOnlyList<ReservedSlugDto>>, ReplaceReservedSlugsHandler>();
            services.AddScoped<ReservedSlugReader>();
            var scope = services.BuildServiceProvider().CreateScope();
            Bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
            Reader = scope.ServiceProvider.GetRequiredService<ReservedSlugReader>();
        }

        public InMemoryOrganizationRepository Repository { get; } = new();

        public Audit Audit { get; } = new();

        public ICommandBus Bus { get; }

        public ReservedSlugReader Reader { get; }
    }

    private static List<ReservedSlugDto> Baseline() => [.. ProtectedSlugs.All.Select(s => new ReservedSlugDto(s, "platform", null))];

    // AS-RLM-13: a non-owner platform admin cannot edit the list.
    [Fact]
    [Trait("FR", "FR-RLM-008")]
    [Trait("AS", "AS-RLM-13")]
    public async Task A_non_owner_platform_admin_is_refused_403_and_the_list_is_unchanged()
    {
        var h = new Harness(owner: false);

        var result = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand([.. Baseline(), new ReservedSlugDto("acme-corp", "brand", null)]));

        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Equal(ErrorKind.Forbidden, result.Error.Kind);
        Assert.Empty(h.Repository.ReservedList);
        Assert.Empty(h.Audit.Records);
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    [Trait("AS", "AS-PLT-07")]
    public async Task Read_permission_without_being_a_platform_caller_does_not_show_the_list()
    {
        var h = new Harness(owner: false, platformCaller: false);

        Assert.Equal("authz.denied", (await h.Reader.ListAsync(default)).Error?.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    public async Task The_owner_needs_a_step_up_too()
    {
        var h = new Harness(owner: true, stepUp: false);

        var result = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand(Baseline()));

        Assert.Equal("auth.step_up_required", result.Error.Code);
        Assert.Empty(h.Repository.ReservedList);
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    [Trait("AS", "AS-RLM-13")]
    public async Task The_owner_replaces_the_list_with_an_audit_record_and_a_platform_caller_can_list_it()
    {
        var h = new Harness(owner: true);
        var next = Baseline();
        next.Add(new ReservedSlugDto("acme-corp", "brand protection", DateTimeOffset.Parse("2030-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        var result = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand(next, Synvro.BuildingBlocks.Application.ContentVersion.Of([])));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal("organization.reserved_slugs.replace", Assert.Single(h.Audit.Records).Action);
        Assert.Contains((await h.Reader.ListAsync(default)).Value, s => s.Slug == "acme-corp");
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    public async Task Protected_platform_slugs_cannot_be_removed_or_made_temporary()
    {
        var h = new Harness(owner: true);
        var without = Baseline().Where(s => s.Slug != "auth" && s.Slug != "scim").ToList();
        var temporary = without.Select(s => s.Slug == "api" ? s with { ReservedUntil = DateTimeOffset.UtcNow.AddDays(1) } : s).ToList();

        var result = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand(temporary));

        var removed = result.Error.Details.Where(d => d.Code == "reserved_slugs.protected_slug_removed").Select(d => d.Message).Order().ToList();
        Assert.Equal(["api", "auth", "scim"], removed);
        Assert.Empty(h.Repository.ReservedList);
    }

    [Theory]
    [Trait("FR", "FR-RLM-008")]
    [InlineData("Upper", "reserved_slugs.slug_invalid")]
    [InlineData("-lead", "reserved_slugs.slug_invalid")]
    [InlineData("has space", "reserved_slugs.slug_invalid")]
    [InlineData("a*", "reserved_slugs.slug_invalid")]
    public async Task Malformed_slugs_are_refused(string slug, string code)
    {
        var h = new Harness(owner: true);

        var result = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand([.. Baseline(), new ReservedSlugDto(slug, "x", null)]));

        Assert.Contains(result.Error.Details, d => d.Code == code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    public async Task Duplicates_missing_reasons_and_oversized_lists_are_refused()
    {
        var h = new Harness(owner: true);

        var dup = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand([.. Baseline(), new ReservedSlugDto("auth", "again", null)]));
        var noReason = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand([.. Baseline(), new ReservedSlugDto("brand", " ", null)]));
        var huge = await h.Bus.SendAsync(new ReplaceReservedSlugsCommand([.. Enumerable.Range(0, 1001).Select(i => new ReservedSlugDto($"s{i}", "x", null))]));

        Assert.Contains(dup.Error.Details, d => d.Code == "reserved_slugs.duplicate");
        Assert.Contains(noReason.Error.Details, d => d.Code == "reserved_slugs.reason_required");
        Assert.Equal("reserved_slugs.invalid", huge.Error.Code);
    }
}
