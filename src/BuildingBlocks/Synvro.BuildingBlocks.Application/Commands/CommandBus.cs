using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.Application.Commands;

public static class CommandBusExtensions
{
    /// <summary>Registers the command bus and the deny-all default authorizer (module 013 replaces it).</summary>
    public static IServiceCollection AddSynvroCommands(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ICommandBus, CommandBus>();
        services.TryAddSingleton<IPermissionAuthorizer, DenyAllPermissionAuthorizer>();
        services.TryAddSingleton<IStepUpVerifier, DenyAllStepUpVerifier>();
        services.TryAddSingleton<IPlatformCaller, DenyAllPlatformCaller>();
        return services;
    }
}

internal sealed class CommandBus(IServiceProvider services) : ICommandBus
{
    internal static readonly Meter CommandMeter = new("Synvro.Commands");

    /// <summary>Commands by type and outcome. Labels are the command type name and <c>success</c> or the error kind: no ids, no organization, no user data (low cardinality, Constitution IV).</summary>
    internal static readonly Counter<long> Commands = CommandMeter.CreateCounter<long>("synvro.commands.total", description: "Commands by type and outcome");

    private static readonly ConcurrentDictionary<(Type Command, Type Response), object> Invokers = new();

    public Task<Result<TResponse>> SendAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var invoker = (CommandInvoker<TResponse>)Invokers.GetOrAdd(
            (command.GetType(), typeof(TResponse)),
            key => Activator.CreateInstance(typeof(CommandInvoker<,>).MakeGenericType(key.Command, key.Response))!);
        return MeasureAsync(invoker.InvokeAsync(services, command, cancellationToken), command.GetType().Name);
    }

    private static async Task<Result<TResponse>> MeasureAsync<TResponse>(Task<Result<TResponse>> pending, string commandName)
    {
        try
        {
            var result = await pending;
            Commands.Add(1, new KeyValuePair<string, object?>("command", commandName), new KeyValuePair<string, object?>("outcome", result.IsSuccess ? "success" : result.Error.Kind.ToString()));
            return result;
        }
        catch
        {
            Commands.Add(1, new KeyValuePair<string, object?>("command", commandName), new KeyValuePair<string, object?>("outcome", "exception"));
            throw;
        }
    }
}

internal abstract class CommandInvoker<TResponse>
{
    public abstract Task<Result<TResponse>> InvokeAsync(IServiceProvider services, ICommand<TResponse> command, CancellationToken cancellationToken);
}

/// <summary>
/// The command pipeline (FR-FND-006), in this order: organization context, validation, authorization, step-up, idempotency,
/// unit of work (handler, then audit in the same transaction, then commit), and last the work that follows a commit.
/// </summary>
internal sealed class CommandInvoker<TCommand, TResponse> : CommandInvoker<TResponse>
    where TCommand : ICommand<TResponse>
{
    public override async Task<Result<TResponse>> InvokeAsync(IServiceProvider services, ICommand<TResponse> command, CancellationToken cancellationToken)
    {
        var typed = (TCommand)command;

        // 1. Organization context: fail closed before anything else runs.
        var organization = services.GetService<IOrganizationContextAccessor>()?.Current;
        if (command is IOrganizationScopedCommand && organization is null)
        {
            throw new OrganizationContextMissingException();
        }

        // 2. Validation: no transaction, no audit on failure.
        var details = services.GetServices<IValidator<TCommand>>().SelectMany(v => v.Validate(typed)).ToList();
        if (details.Count > 0)
        {
            return Result.Failure<TResponse>(Error.Validation("validation.failed", "One or more fields are invalid.", details));
        }

        // 3. Authorization: deny by default.
        if (command is IPermissionGuarded required)
        {
            var authorizer = services.GetRequiredService<IPermissionAuthorizer>();
            var allowed = required is IResourceScoped scoped
                ? await authorizer.IsAllowedAsync(required.Permission, scoped.Scope, cancellationToken)
                : await authorizer.IsAllowedAsync(required.Permission, cancellationToken);
            if (!allowed)
            {
                return await RefusedAsync(services, typed, organization, Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
            }
        }

        if (command is ISystemCommand && services.GetRequiredService<ICurrentActor>().Actor.Type != ISystemCommand.SystemActorType)
        {
            return await RefusedAsync(services, typed, organization, Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        // 3b. Step-up: privileged commands need a recent strong authentication.
        if ((command is IRequiresStepUp || command is IRequiresStepUpWhen { RequiresStepUp: true }) && !await services.GetRequiredService<IStepUpVerifier>().IsSatisfiedAsync(cancellationToken))
        {
            return await RefusedAsync(services, typed, organization, Error.Forbidden("auth.step_up_required", "A recent strong authentication is required for this action."));
        }

        // 4. Idempotency.
        var key = (command as IIdempotentCommand)?.IdempotencyKey;
        if (key?.Length > IdempotencyLimits.MaxKeyLength)
        {
            return Result.Failure<TResponse>(Error.Validation("idempotency.key_invalid", $"An idempotency key has at most {IdempotencyLimits.MaxKeyLength} characters."));
        }

        var hash = string.IsNullOrEmpty(key) ? null : RequestHash(command, services.GetRequiredService<ICurrentActor>().Actor);
        var store = hash is null ? null : services.GetRequiredService<IIdempotencyStore>();

        // 5. Unit of work: handler, audit and idempotency record commit or roll back together.
        var uow = services.GetRequiredService<IUnitOfWork>();
        await uow.BeginAsync(cancellationToken);
        Error? refusal = null;
        Result<TResponse>? committed = null;
        try
        {
            if (store is not null && await store.ClaimAsync(key!, cancellationToken) is { } existing)
            {
                await uow.RollbackAsync(cancellationToken);
                return existing.RequestHash == hash
                    ? Result.Success((TResponse)existing.Response)
                    : Result.Failure<TResponse>(Error.Validation("idempotency.key_reuse", "The idempotency key was already used with a different request."));
            }

            var handler = services.GetRequiredService<ICommandHandler<TCommand, TResponse>>();
            var result = await handler.HandleAsync(typed, cancellationToken);
            if (result.IsFailure)
            {
                await uow.RollbackAsync(cancellationToken);
                if (result.Error.Kind != ErrorKind.Forbidden)
                {
                    return result;
                }

                refusal = result.Error;
            }
            else
            {
                if (command is IAuditedCommand audited)
                {
                    var subject = audited.DescribeAudit(result.Value!, organization?.OrganizationId);
                    var record = new AuditRecord(
                        audited.AuditAction,
                        organization?.OrganizationId,
                        services.GetRequiredService<ICurrentActor>().Actor,
                        services.GetRequiredService<ICorrelationContext>().Id,
                        services.GetRequiredService<IClock>().UtcNow,
                        subject.Target,
                        subject.Roles,
                        Claims: subject.Claims);
                    var writer = services.GetRequiredService<IAuditWriter>();
                    await writer.WriteAsync(record, cancellationToken);
                    if (await SecondRecordAsync(services, typed, record, cancellationToken) is { } second)
                    {
                        await writer.WriteAsync(second, cancellationToken);
                    }
                }

                if (store is not null)
                {
                    var kept = typed is IReplaysWithoutSecrets<TResponse> once ? once.ForReplay(result.Value!) : result.Value!;
                    await store.SaveAsync(key!, new IdempotencyRecord(hash!, kept!), cancellationToken);
                }

                await uow.CommitAsync(cancellationToken);
                committed = result;
            }
        }
        catch
        {
            await uow.RollbackAsync(cancellationToken);
            throw;
        }

        // 6. Work that has to follow the commit. Outside the block above: there is nothing left to roll back.
        if (committed is not null)
        {
            foreach (var after in services.GetServices<IAfterCommit<TCommand>>())
            {
                await after.RunAsync(typed, CancellationToken.None);
            }

            return committed;
        }

        // A rule of the handler refused access. Recorded here, after the rollback, which would otherwise take the record with it.
        return await RefusedAsync(services, typed, organization, refusal!);
    }

    /// <summary>
    /// A refused attempt (AS-AUD-10): recorded under the command's audit action, or its permission when it has none. A caller without an id, and a command with neither name, are not
    /// recorded.
    /// </summary>
    private static async Task<Result<TResponse>> RefusedAsync(IServiceProvider services, TCommand command, IOrganizationContext? organization, Error error)
    {
        var audited = command as IAuditedCommand;
        var action = audited?.AuditAction ?? (command as IPermissionGuarded)?.Permission;
        if (action is not null && services.GetService<IRefusalAuditor>() is { } auditor && services.GetRequiredService<ICurrentActor>().Actor is { Id: not null } actor)
        {
            var record = new AuditRecord(
                action,
                organization?.OrganizationId,
                actor,
                services.GetRequiredService<ICorrelationContext>().Id,
                services.GetRequiredService<IClock>().UtcNow,
                audited?.Attempted(organization?.OrganizationId).Target,
                Refusal: error.Code);
            await auditor.RecordAsync(record);
            if (await SecondRecordAsync(services, command, record, CancellationToken.None) is { } second)
            {
                await auditor.RecordAsync(second);
            }
        }

        return Result.Failure<TResponse>(error);
    }

    /// <summary>The copy of a record for the second trail, when the command has one and the caller may write into it. A command that declares one without a finder throws.</summary>
    private static async Task<AuditRecord?> SecondRecordAsync(IServiceProvider services, TCommand command, AuditRecord record, CancellationToken cancellationToken)
    {
        if (command is not IAuditedInTwoTrails)
        {
            return null;
        }

        var other = await services.GetRequiredService<ISecondAuditTrail<TCommand>>().FindAsync(command, cancellationToken);
        return other is null || other == record.OrganizationId ? null : record with { OrganizationId = other, SecondTrail = true };
    }

    // The kind of command and the caller are part of the request: a key never hands one caller what was answered to another.
    private static string RequestHash(ICommand<TResponse> command, EventActor actor) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object?[] { command.GetType().FullName, actor.Type, actor.Id, command })));
}
