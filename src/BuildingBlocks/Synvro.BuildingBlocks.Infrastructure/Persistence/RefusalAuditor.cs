using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Stores a refused attempt in a unit of work of its own (AS-AUD-10; owner decisions 2026-11-28, spec 015 section 9): at most <see cref="PerCaller"/> for one caller in one organization,
/// counted for all instances in Valkey (half of it per instance without it, ADR-009), because anyone who can sign in can be refused as often as they like, and every record takes the
/// organization's chain lock. What is over the limit is only counted and logged. Nothing is thrown: a refusal changes nothing, so it stands whether or not it could be recorded.
/// </summary>
public sealed partial class RefusalAuditor(IUnitOfWork unitOfWork, IAuditWriter writer, SharedRateLimiter limiter, ILogger<RefusalAuditor> logger, PlatformScope? platformScope = null) : IRefusalAuditor
{
    internal static readonly RateRule[] PerCaller = [new(10, TimeSpan.FromMinutes(1))];

    private static readonly Meter Meter = new("Synvro.Audit.Refusals");
    private static readonly Counter<long> Limited = Meter.CreateCounter<long>("synvro.audit.refusals.limited.total", description: "Refused attempts not stored in the audit trail because their caller reached the limit");
    private static readonly Counter<long> Failed = Meter.CreateCounter<long>("synvro.audit.refusals.failed.total", description: "Refused attempts that could not be stored in the audit trail");

    internal static void PublishZero()
    {
        Limited.Add(0);
        Failed.Add(0);
    }

    public async Task RecordAsync(AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            // Not cancellable: a caller that goes away must not escape the record.
            var organization = record.OrganizationId?.Value ?? throw new InvalidOperationException("A refused attempt outside an organization has no audit chain to go into.");
            var decision = await limiter.AcquireAsync($"r:{organization}:rl:refusal-audit:{record.Actor.Type}:{record.Actor.Id}", PerCaller, CancellationToken.None);
            if (!decision.Allowed)
            {
                Limited.Add(1);
                LogLimited(logger, record.Action, organization, record.Actor.Type, record.Actor.Id);
                return;
            }

            await unitOfWork.BeginAsync(CancellationToken.None);
            try
            {
                if (record.SecondTrail)
                {
                    // The second trail is another organization's chain, which only the platform role may write to.
                    await (platformScope ?? throw new InvalidOperationException("No platform scope for the second audit trail.")).EnterAsync("audit.refusal.second_trail", CancellationToken.None);
                }

                await writer.WriteAsync(record, CancellationToken.None);
                await unitOfWork.CommitAsync(CancellationToken.None);
            }
            catch
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
#pragma warning disable CA1031 // whatever went wrong, the caller still gets the refusal; it is logged and counted here
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Failed.Add(1);
            LogFailed(logger, ex, record.Action, record.Actor.Type, record.Actor.Id);
        }
    }

    [LoggerMessage(EventId = 95, Level = LogLevel.Warning, Message = "A refused {Action} in organization {OrganizationId} by {ActorType} {ActorId} is not stored: this caller reached the limit for refusal records")]
    private static partial void LogLimited(ILogger logger, string action, Guid organizationId, string actorType, Guid? actorId);

    [LoggerMessage(EventId = 96, Level = LogLevel.Error, Message = "A refused {Action} by {ActorType} {ActorId} could not be stored in the audit trail")]
    private static partial void LogFailed(ILogger logger, Exception exception, string action, string actorType, Guid? actorId);
}

public static class RefusalAuditExtensions
{
    /// <summary>
    /// Records refused commands (AS-AUD-10). Needs <c>AddSynvroPersistence</c> and an <see cref="IRateCounterStore"/>. Only a host that serves callers needs it: without it the command
    /// pipeline records no refusals.
    /// </summary>
    public static IServiceCollection AddRefusalAudit(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSharedRateLimiting();
        services.AddScoped<IRefusalAuditor, RefusalAuditor>();
        services.AddZeroAtStart(RefusalAuditor.PublishZero);
        return services;
    }
}
