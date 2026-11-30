using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Fluid;
using Fluid.Values;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>
/// The sandboxed template engine (FR-NTF-003, spike S4 decision: Fluid). Only plain strings enter the model, no .NET member is readable, filters are our own allow-list, variables and filters are strict,
/// and steps, output size and time are limited. A static scan rejects unknown variables, filters and tags at save, so a bad template is never stored (AS-NTF-04).
/// </summary>
public static partial class TemplateEngine
{
    private static readonly FluidParser Parser = new();

    private static readonly TemplateOptions Options = BuildOptions();

    private static TemplateOptions BuildOptions()
    {
        static ValueTask<FluidValue> Str(string v) => ValueTask.FromResult<FluidValue>(StringValue.Create(v));
        return new TemplateOptionsBuilder()
            .WithMaxSteps(5_000)
            .WithMaxRecursion(5)
            .WithMaxOutputSize(TemplateRules.MaxBody)
            .WithMaxCollectionSize(100)
            .WithStrictVariables(true)
            .WithStrictFilters(true)
            .WithMemberAccessStrategy(() => new DefaultMemberAccessStrategy())
            .ClearFilters()
            .AddFilter("escape", (input, _, c) => Str(WebUtility.HtmlEncode(input.ToStringValue(c))))
            .AddFilter("upcase", (input, _, c) => Str(input.ToStringValue(c).ToUpperInvariant()))
            .AddFilter("downcase", (input, _, c) => Str(input.ToStringValue(c).ToLowerInvariant()))
            .AddFilter("truncate", (input, args, c) => Str(input.ToStringValue(c)[..Math.Min(input.ToStringValue(c).Length, Math.Clamp((int)args.At(0).ToNumberValue(c), 0, 10_000))]))
            .AddFilter("default", (input, args, c) => ValueTask.FromResult(input.IsNil() || input.ToStringValue(c).Length == 0 ? args.At(0) : input))
            .Build();
    }

    /// <summary>Reasons the content cannot be saved for this key; empty when it is acceptable.</summary>
    public static IReadOnlyList<string> Validate(string key, TemplateContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        // Every way an organization saves or previews a template comes through here.
        var allowed = TemplateRules.IsKnownKey(key) ? TemplateRules.AllowedVariables(key) : null;
        if (allowed is null)
        {
            return [$"Unknown template key '{key}'."];
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(content.Subject) || content.Subject.Length > TemplateRules.MaxSubject)
        {
            errors.Add($"The subject is required and at most {TemplateRules.MaxSubject} characters.");
        }

        if (string.IsNullOrWhiteSpace(content.BodyHtml) || content.BodyHtml.Length > TemplateRules.MaxBody || content.BodyText?.Length > TemplateRules.MaxBody)
        {
            errors.Add($"The bodies are required (HTML) and at most {TemplateRules.MaxBody} characters.");
        }

        foreach (var (part, text) in new[] { ("subject", content.Subject), ("bodyHtml", content.BodyHtml), ("bodyText", content.BodyText) })
        {
            if (!string.IsNullOrEmpty(text))
            {
                Scan(part, text, allowed, errors);
            }
        }

        errors.AddRange(LinkTemplateRules.Check(key, content));
        if (errors.Count == 0)
        {
            try
            {
                Render(key, content, SampleModel(allowed));
            }
            catch (TemplateRejectedException ex)
            {
                errors.Add(ex.Message);
            }
        }

        return errors;
    }

    /// <summary>Renders subject, HTML (values HTML-encoded) and text (plain). The subject never contains line breaks.</summary>
    public static RenderedMessage Render(string key, TemplateContent content, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(variables);
        var allowed = TemplateRules.AllowedVariables(key) ?? throw new TemplateRejectedException($"Unknown template key '{key}'.");
        var model = BuildModel(allowed, variables);
        var subject = RenderPart(content.Subject, model, NullEncoder.Default);
        return new RenderedMessage(
            LineBreaks().Replace(subject, " ").Trim(),
            RenderPart(content.BodyHtml, model, HtmlEncoder.Default),
            content.BodyText is null ? null : RenderPart(content.BodyText, model, NullEncoder.Default));
    }

    /// <summary>Every allowed variable is present (empty when the caller gave none), so only names outside the allow-list can fail under strict variables.</summary>
    private static Dictionary<string, object?> BuildModel(IReadOnlySet<string> allowed, IReadOnlyDictionary<string, string> variables)
    {
        var model = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in allowed)
        {
            var value = variables.TryGetValue(name, out var v) ? v : string.Empty;
            var parts = name.Split('.');
            var level = model;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!level.TryGetValue(parts[i], out var next))
                {
                    next = new Dictionary<string, object?>(StringComparer.Ordinal);
                    level[parts[i]] = next;
                }

                level = (Dictionary<string, object?>)next!;
            }

            level[parts[^1]] = value;
        }

        return model;
    }

    private static Dictionary<string, string> SampleModel(IReadOnlySet<string> allowed) => allowed.ToDictionary(n => n, n => "sample-" + n, StringComparer.Ordinal);

    private static string RenderPart(string template, Dictionary<string, object?> model, TextEncoder encoder)
    {
        if (!Parser.TryParse(template, out var parsed, out var error))
        {
            throw new TemplateRejectedException("The template does not parse: " + error);
        }

        var context = new TemplateContext(Options);
        foreach (var (name, value) in model)
        {
            context.SetValue(name, FluidValue.Create(value, Options));
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            context.CancellationToken = cts.Token;
            using var writer = new StringWriter();
            var task = parsed.RenderAsync(writer, encoder, context).AsTask();
            if (!task.Wait(TimeSpan.FromSeconds(3)))
            {
                throw new TemplateRejectedException("The template took too long to render.");
            }

            return writer.ToString();
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            throw new TemplateRejectedException("The template cannot be rendered: " + Describe(e.InnerException));
        }
        catch (Exception e) when (e is not TemplateRejectedException)
        {
            throw new TemplateRejectedException("The template cannot be rendered: " + Describe(e));
        }
    }

    private static string Describe(Exception e) => e is TemplateRejectedException ? e.Message : e.GetType().Name;

    private static void Scan(string part, string text, IReadOnlySet<string> allowed, List<string> errors)
    {
        foreach (Match output in OutputTag().Matches(text))
        {
            CheckExpression(part, output.Groups[1].Value, allowed, errors);
        }

        foreach (Match tag in LogicTag().Matches(text))
        {
            var body = tag.Groups[1].Value.Trim();
            var name = body.Split([' ', '\t', '\r', '\n'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (!TemplateRules.Tags.Contains(name))
            {
                errors.Add($"{part}: the tag '{name}' is not allowed.");
            }
            else if (name is "if" or "elsif" or "unless")
            {
                CheckExpression(part, body[name.Length..], allowed, errors);
            }
        }
    }

    private static void CheckExpression(string part, string expression, IReadOnlySet<string> allowed, List<string> errors)
    {
        var pieces = StripStrings().Replace(expression, "''").Split('|');
        foreach (Match word in Identifier().Matches(pieces[0]))
        {
            if (!Keyword().IsMatch(word.Value) && !allowed.Contains(word.Value))
            {
                errors.Add($"{part}: the variable '{word.Value}' is not allowed.");
            }
        }

        foreach (var filter in pieces.Skip(1))
        {
            var name = filter.Split(':', 2)[0].Trim();
            if (!TemplateRules.Filters.Contains(name))
            {
                errors.Add($"{part}: the filter '{name}' is not allowed.");
            }
        }
    }

    [GeneratedRegex(@"\{\{-?(.*?)-?\}\}", RegexOptions.Singleline, matchTimeoutMilliseconds: 200)]
    private static partial Regex OutputTag();

    [GeneratedRegex(@"\{%-?(.*?)-?%\}", RegexOptions.Singleline, matchTimeoutMilliseconds: 200)]
    private static partial Regex LogicTag();

    [GeneratedRegex(@"'[^']*'|""[^""]*""", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex StripStrings();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"^(and|or|contains|true|false|nil|empty|blank)$")]
    private static partial Regex Keyword();

    [GeneratedRegex(@"[\r\n]+", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex LineBreaks();
}

public sealed class TemplateRejectedException(string message) : Exception(message);
