using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

public static class OptionsExtensions
{
    /// <summary>
    /// Binds a configuration section to <typeparamref name="TOptions"/> and validates it at start-up (fail fast).
    /// A failure names each setting (for example <c>Database:Port</c>) and never its value.
    /// </summary>
    public static IServiceCollection AddValidatedOptions<TOptions>(this IServiceCollection services, string section)
        where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        services.AddOptions<TOptions>().Configure<IConfiguration>((options, configuration) => configuration.GetSection(section).Bind(options));
        services.AddSingleton<IValidateOptions<TOptions>>(new SectionValidator<TOptions>(section));
        services.AddHostedService(sp => new StartupValidation<TOptions>(sp.GetRequiredService<IOptions<TOptions>>()));
        return services;
    }

    private sealed class SectionValidator<TOptions>(string section) : IValidateOptions<TOptions>
        where TOptions : class
    {
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            var results = new List<ValidationResult>();
            if (Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true))
            {
                return ValidateOptionsResult.Success;
            }

            var failures = results.SelectMany(r =>
                (r.MemberNames.Any() ? r.MemberNames : [string.Empty]).Select(m =>
                    $"Setting '{(m.Length == 0 ? section : $"{section}:{m}")}' is invalid: {r.ErrorMessage}"));
            return ValidateOptionsResult.Fail(failures);
        }
    }

    private sealed class StartupValidation<TOptions>(IOptions<TOptions> options) : IHostedService
        where TOptions : class
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                _ = options.Value;
            }
            catch (OptionsValidationException ex)
            {
                throw new OptionsStartupException(string.Join(Environment.NewLine, ex.Failures), ex);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
