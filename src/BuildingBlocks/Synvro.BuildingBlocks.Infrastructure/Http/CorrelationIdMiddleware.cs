using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Synvro.BuildingBlocks.Application;
using Microsoft.Extensions.Logging;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

internal sealed class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlation)
    {
        var supplied = context.Request.Headers[CorrelationId.HeaderName].ToString();
        var id = CorrelationId.IsWellFormed(supplied) ? supplied : CorrelationId.Generate();
        ((CorrelationContext)correlation).Id = id;

        // Set the header when the response starts so it survives the exception handler clearing the response.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationId.HeaderName] = id;
            return Task.CompletedTask;
        });

        Activity.Current?.SetTag("correlation_id", id);

        using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = id }))
        {
            await next(context);
        }
    }
}
