using Synvro.BuildingBlocks.Web;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Synvro.BuildingBlocks.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

public static class HttpFoundationExtensions
{
    /// <summary>Registers correlation ids and RFC 9457 problem details (FR-FND-003, FR-FND-004).</summary>
    public static IServiceCollection AddSynvroHttp(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The framework logs the full request URL (query string included) at Information; query strings can carry tokens or codes (Constitution IV).
        services.AddLogging(logging => logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));
        services.AddScoped<ICorrelationContext, CorrelationContext>();
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            var problem = context.ProblemDetails;
            var status = problem.Status ?? context.HttpContext.Response.StatusCode;
            problem.Status = status;
            if (!problem.Extensions.ContainsKey("code"))
            {
                problem.Extensions["code"] = ProblemResults.CodeFor(status);
            }

            problem.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
            problem.Extensions["correlationId"] = context.HttpContext.RequestServices.GetRequiredService<ICorrelationContext>().Id;
        });
        return services;
    }

    /// <summary>First middleware of the pipeline: client address, correlation id, then exception handling and status-code problem bodies.</summary>
    public static IApplicationBuilder UseSynvroHttp(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        TrustedProxies.Use(app); // before anything that asks who the client is (rate limits, audit)
        app.Use(async (context, next) =>
        {
            using var client = ClientAddress.Use(context.Connection.RemoteIpAddress);
            await next(context);
        });
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        return app;
    }
}
