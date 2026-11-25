using System.Diagnostics;
using Fluid;
using Fluid.Values;
using Scriban;
using Scriban.Runtime;
using FluidContext = Fluid.TemplateContext;
using ScribanContext = Scriban.TemplateContext;

namespace Synvro.Spikes.S4;

/// <summary>A domain-like object a developer might pass into a model by mistake. Nothing on it may be reachable from a template.</summary>
public sealed class Trap
{
    private readonly string _secret = "SECRET-CANARY";

    public string Secret => _secret;

    public static string StaticSecret => "STATIC-CANARY";

    public override string ToString() => "TRAP-TOSTRING-CANARY";
}

public sealed class TemplateRejectedException(string message) : Exception(message);

/// <summary>The only way into a template: strings, numbers, booleans, dates, dictionaries and lists of those. Anything else is rejected before rendering,
/// because an engine cannot be trusted to hide members (or ToString) of arbitrary objects.</summary>
public static class SafeModel
{
    public static void Validate(object? value, string path = "model")
    {
        switch (value)
        {
            case null or string or bool or int or long or double or decimal or DateTimeOffset:
                return;
            case IDictionary<string, object?> d:
                foreach (var (k, v) in d)
                {
                    Validate(v, path + "." + k);
                }

                return;
            case IEnumerable<object?> l:
                var i = 0;
                foreach (var v in l)
                {
                    Validate(v, path + "[" + i++ + "]");
                }

                return;
            default:
                throw new TemplateRejectedException($"model value at {path} has type {value.GetType().Name}, which is not allowed in a template model");
        }
    }
}

public interface ISandbox
{
    string Name { get; }

    /// <summary>Renders with the allow-listed model; throws TemplateRejectedException on any parse, limit or access problem.</summary>
    string Render(string template, int maxOutputChars = 20_000, IDictionary<string, object?>? model = null, bool skipModelCheck = false);
}

public static class Model
{
    public static Dictionary<string, object?> Allowed() => new()
    {
        ["user"] = new Dictionary<string, object?> { ["display_name"] = "Ada <b>Lovelace</b>", ["email"] = "ada@example.test" },
        ["organization"] = new Dictionary<string, object?> { ["name"] = "Acme" },
        ["link"] = "https://acme.auth.localhost/verify?token=abc",
        ["items"] = new List<object?> { "one", "two" },
    };

    /// <summary>Developer mistake simulated: a domain object in the model.</summary>
    public static Dictionary<string, object?> WithTrap() => new(Allowed()) { ["trap"] = new Trap() };

    public static readonly string[] AllowedFilters = ["escape", "upcase", "downcase", "truncate", "default"];
}

public sealed class FluidSandbox : ISandbox
{
    private static readonly FluidParser Parser = new();

    public string Name => "Fluid 3.0.0";

    public string Render(string template, int maxOutputChars = 20_000, IDictionary<string, object?>? model = null, bool skipModelCheck = false)
    {
        model ??= Model.Allowed();
        if (!skipModelCheck)
        {
            SafeModel.Validate(model);
        }

        if (!Parser.TryParse(template, out var parsed, out var error))
        {
            throw new TemplateRejectedException("parse: " + error);
        }

        // Fluid 3: limits are built in (steps, recursion, output size, collection size). No member access is registered for .NET types, strict variables
        // and strict filters turn unknown names into errors, and the filter set is an explicit allow-list of our own implementations.
        static ValueTask<FluidValue> Str(string v) => ValueTask.FromResult<FluidValue>(StringValue.Create(v));
        var options = new TemplateOptionsBuilder()
            .WithMaxSteps(10_000)
            .WithMaxRecursion(10)
            .WithMaxOutputSize(maxOutputChars)
            .WithMaxCollectionSize(1_000)
            .WithStrictVariables(true)
            .WithStrictFilters(true)
            .WithMemberAccessStrategy(() => new DefaultMemberAccessStrategy()) // no .NET type is registered, so no member of any object is readable
            .ClearFilters()
            .AddFilter("escape", (input, _, c) => Str(System.Net.WebUtility.HtmlEncode(input.ToStringValue(c))))
            .AddFilter("upcase", (input, _, c) => Str(input.ToStringValue(c).ToUpperInvariant()))
            .AddFilter("downcase", (input, _, c) => Str(input.ToStringValue(c).ToLowerInvariant()))
            .AddFilter("truncate", (input, args, c) => Str(input.ToStringValue(c)[..Math.Min(input.ToStringValue(c).Length, (int)args.At(0).ToNumberValue(c))]))
            .AddFilter("default", (input, args, c) => ValueTask.FromResult(input.IsNil() || input.ToStringValue(c).Length == 0 ? args.At(0) : input))
            .Build();

        var context = new FluidContext(options) { };
        foreach (var (k, v) in model)
        {
            context.SetValue(k, FluidValue.Create(v, options));
        }

        try
        {
            using var sw = new StringWriter();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            context.CancellationToken = cts.Token;
            var task = parsed.RenderAsync(sw, System.Text.Encodings.Web.HtmlEncoder.Default, context).AsTask();
            if (!task.Wait(TimeSpan.FromSeconds(3)))
            {
                throw new TemplateRejectedException("timeout");
            }

            var text = sw.ToString();
            return text.Length > maxOutputChars ? throw new TemplateRejectedException("output limit") : text;
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            throw new TemplateRejectedException("render: " + e.InnerException.GetType().Name + ": " + e.InnerException.Message);
        }
        catch (Exception e) when (e is not TemplateRejectedException)
        {
            throw new TemplateRejectedException("render: " + e.GetType().Name + ": " + e.Message);
        }
    }
}

/// <summary>Scriban does not encode output by default; every printed value is HTML-encoded here.</summary>
public sealed class HtmlEncodingContext : ScribanContext
{
    public override string ObjectToString(object? value, bool nested = false) => System.Net.WebUtility.HtmlEncode(base.ObjectToString(value, nested)) ?? string.Empty;
}

public sealed class ScribanSandbox : ISandbox
{
    public string Name => "Scriban 7.6.1";

    public string Render(string template, int maxOutputChars = 20_000, IDictionary<string, object?>? model = null, bool skipModelCheck = false)
    {
        model ??= Model.Allowed();
        if (!skipModelCheck)
        {
            SafeModel.Validate(model);
        }

        var parsed = Scriban.Template.Parse(template);
        if (parsed.HasErrors)
        {
            throw new TemplateRejectedException("parse: " + string.Join("; ", parsed.Messages));
        }

        var context = new HtmlEncodingContext
        {
            LoopLimit = 1000,
            RecursiveLimit = 10,
            OutputLimit = maxOutputChars,
            LimitToString = 2000,
            RegexTimeOut = TimeSpan.FromMilliseconds(100),
            StrictVariables = true,
            EnableRelaxedMemberAccess = false,
            MemberFilter = _ => false,          // no reflection into .NET objects
            TemplateLoader = null,              // no includes
            AutoIndent = false,
        };
        context.BuiltinObject.Clear(); // no built-in functions: filters are an explicit allow-list below
        var globals = new ScriptObject();
        foreach (var (k, v) in model)
        {
            globals[k] = v is Dictionary<string, object?> d ? ToScript(d) : v;
        }

        var safe = new ScriptObject();
        safe.Import("upcase", new Func<string, string>(s => s.ToUpperInvariant()));
        safe.Import("downcase", new Func<string, string>(s => s.ToLowerInvariant()));
        safe.Import("escape", new Func<string, string>(s => System.Net.WebUtility.HtmlEncode(s)));
        context.PushGlobal(globals);
        context.PushGlobal(safe);
        try
        {
            var task = Task.Run(() => parsed.Render(context));
            if (!task.Wait(TimeSpan.FromSeconds(3)))
            {
                throw new TemplateRejectedException("timeout");
            }

            return task.Result;
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            throw new TemplateRejectedException("render: " + e.InnerException.GetType().Name + ": " + e.InnerException.Message);
        }
    }

    private static ScriptObject ToScript(Dictionary<string, object?> d)
    {
        var o = new ScriptObject();
        foreach (var (k, v) in d)
        {
            o[k] = v;
        }

        return o;
    }
}
