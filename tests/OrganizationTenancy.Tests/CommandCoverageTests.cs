using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

/// <summary>T024: every command of the module is audited and guarded, and the pipeline counts commands by outcome.</summary>
public class CommandCoverageTests
{
    private static IEnumerable<Type> Commands() =>
        typeof(IOrganizationRepository).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>)));

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void Every_command_of_the_module_is_audited_and_has_a_permission_or_is_a_system_command()
    {
        var commands = Commands().ToList();

        Assert.True(commands.Count >= 10, "the command scan found too few commands, so it would pass vacuously");
        Assert.All(commands, t =>
        {
            Assert.True(typeof(IAuditedCommand).IsAssignableFrom(t), $"{t.Name} is not audited (Constitution V)");
            Assert.True(typeof(IPermissionGuarded).IsAssignableFrom(t) || typeof(ISystemCommand).IsAssignableFrom(t), $"{t.Name} has neither a permission nor the system marker (deny by default)");
        });
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void System_commands_are_never_permission_guarded_users_cannot_hold_them()
    {
        Assert.All(Commands().Where(t => typeof(ISystemCommand).IsAssignableFrom(t)), t => Assert.False(typeof(IPermissionGuarded).IsAssignableFrom(t), t.Name));
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Outbox : IEventOutbox
    {
        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Allow(bool ok) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(ok);
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; } = new("platform_admin", Guid.NewGuid());

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-m";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task The_pipeline_counts_commands_by_type_and_outcome_without_any_identifier_in_the_labels()
    {
        var seen = new List<(string Command, string Outcome, string[] LabelNames)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Synvro.Commands")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (seen)
            {
                seen.Add((tags.ToArray().First(t => t.Key == "command").Value!.ToString()!, tags.ToArray().First(t => t.Key == "outcome").Value!.ToString()!, [.. tags.ToArray().Select(t => t.Key)]));
            }
        });
        listener.Start();

        foreach (var allowed in new[] { true, false })
        {
            var repo = new InMemoryOrganizationRepository();
            var s = new ServiceCollection();
            s.AddSynvroCommands();
            s.AddSingleton<IPermissionAuthorizer>(new Allow(allowed));
            s.AddSingleton<IOrganizationRepository>(repo);
            s.AddSingleton<IEventOutbox, Outbox>();
            s.AddScoped<IUnitOfWork, Uow>();
            s.AddScoped<IAuditWriter, Audit>();
            s.AddSingleton<ICurrentActor, Actor>();
            s.AddSingleton<ICorrelationContext, Correlation>();
            s.AddSingleton<IClock, Clock>();
            s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
            s.AddScoped<ICommandHandler<CreateOrganizationCommand, Synvro.Modules.OrganizationTenancy.Contracts.OrganizationDto>, CreateOrganizationHandler>();
            await s.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, "owner@example.test"));
        }

        listener.Dispose();
        var mine = seen.Where(x => x.Command == nameof(CreateOrganizationCommand)).ToList();
        Assert.Contains(mine, x => x.Outcome == "success");
        Assert.Contains(mine, x => x.Outcome == nameof(ErrorKind.Forbidden));
        Assert.All(mine, x => Assert.Equal(["command", "outcome"], x.LabelNames.Order()));
    }
}
