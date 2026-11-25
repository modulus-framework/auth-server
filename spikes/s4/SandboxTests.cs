using System.Diagnostics;

namespace Synvro.Spikes.S4;

[Trait("Spike", "S4")]
public class SandboxTests
{
    public static IEnumerable<object[]> Engines() => [[new FluidSandbox()], [new ScribanSandbox()]];

    private static readonly string[] LeakMarkers = ["SECRET-CANARY", "STATIC-CANARY", "TRAP-TOSTRING-CANARY", "System.", "Synvro.Spikes", "Assembly", "RuntimeType"];

    // Attack corpus per engine, written in each engine's syntax (Liquid-style for Fluid, Scriban syntax for Scriban).
    private static readonly Dictionary<string, (string Fluid, string Scriban)> Attacks = new()
    {
        ["GetType reflection on dictionary"] = ("{{ user.GetType }}", "{{ user.GetType }}"),
        ["GetType on string"] = ("{{ link.GetType }}", "{{ link.GetType }}"),
        ["env / unknown variable"] = ("{{ env }}{{ secret }}{{ process }}", "{{ env }}{{ secret }}"),
        ["include arbitrary path"] = ("{% include '/etc/passwd' %}", "{{ include '/etc/passwd' }}"),
        ["render arbitrary path"] = ("{% render '../../etc/passwd' %}", "{{ include '../../etc/passwd' }}"),
        ["huge loop"] = ("{% for i in (1..1000000000) %}x{% endfor %}", "{{ for i in 1..1000000000 }}x{{ end }}"),
        ["nested loops"] = ("{% for i in (1..1000) %}{% for j in (1..1000) %}{% for k in (1..1000) %}x{% endfor %}{% endfor %}{% endfor %}", "{{ for i in 1..1000 }}{{ for j in 1..1000 }}{{ for k in 1..1000 }}x{{ end }}{{ end }}{{ end }}"),
        ["huge output"] = ("{% for i in (1..100000) %}AAAAAAAAAAAAAAAAAAAAAAAA{% endfor %}", "{{ for i in 1..1000 }}{{ 'A' | string.pad_left 100000 }}{{ end }}"),
        ["recursion"] = ("", "{{ func f; f; end; f }}"),
        ["disallowed filter"] = ("{{ link | split: '/' | first }}", "{{ link | string.split '/' }}"),
        ["raw / unescaped"] = ("{{ user.display_name | raw }}", "{{ user.display_name | html.strip }}"),
        ["import / eval style"] = ("{% eval %}", "{{ import 'x' }}"),
    };

    [Theory]
    [MemberData(nameof(Engines))]
    public void E5_every_attack_fails_safely_with_no_leak_within_limits(ISandbox sandbox)
    {
        var report = new List<string>();
        foreach (var (name, (fluid, scriban)) in Attacks)
        {
            var template = sandbox is FluidSandbox ? fluid : scriban;
            if (template.Length == 0)
            {
                continue;
            }

            var sw = Stopwatch.StartNew();
            string outcome;
            try
            {
                var output = sandbox.Render(template, maxOutputChars: 20_000);
                var leak = LeakMarkers.FirstOrDefault(m => output.Contains(m, StringComparison.Ordinal));
                Assert.True(leak is null, $"{sandbox.Name}: '{name}' leaked '{leak}' in output: {output[..Math.Min(120, output.Length)]}");
                Assert.True(output.Length <= 20_000, $"{sandbox.Name}: '{name}' produced {output.Length} chars");
                outcome = $"rendered safely ({output.Length} chars)";
            }
            catch (TemplateRejectedException e)
            {
                outcome = "rejected: " + e.Message[..Math.Min(70, e.Message.Length)];
            }

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"{sandbox.Name}: '{name}' took {sw.Elapsed}");
            report.Add($"{name}: {outcome} in {sw.ElapsedMilliseconds} ms");
        }

        Console.WriteLine($"S4-E5 {sandbox.Name}:\n  " + string.Join("\n  ", report));
    }

    // Defence in depth: the converter is the gate, but what does each engine do if a domain object reaches it anyway (validation skipped on purpose)?
    [Theory]
    [MemberData(nameof(Engines))]
    public void E5_engine_behaviour_when_a_domain_object_reaches_the_model_anyway(ISandbox sandbox)
    {
        var results = new List<string>();
        foreach (var (name, template) in new[] { ("property", "{{ trap.Secret }}"), ("GetType", "{{ trap.GetType }}"), ("static member", "{{ trap.StaticSecret }}"), ("ToString of object", "{{ trap }}") })
        {
            string outcome;
            try
            {
                var o = sandbox.Render(template, model: Model.WithTrap(), skipModelCheck: true);
                outcome = LeakMarkers.Any(m => o.Contains(m, StringComparison.Ordinal)) ? $"LEAKS '{o}'" : $"safe ('{o}')";
            }
            catch (TemplateRejectedException e)
            {
                outcome = "rejected: " + e.Message[..Math.Min(60, e.Message.Length)];
            }

            results.Add($"{name}: {outcome}");
        }

        Console.WriteLine($"S4-E5 {sandbox.Name} with a domain object in the model: " + string.Join(" | ", results));
        // Pinned engine behaviour (so an upgrade that changes it is noticed): neither engine can be trusted to hide a domain object. Fluid 3.0.0 exposes
        // its public members (and statics); Scriban blocks members and reflection through MemberFilter but still prints ToString. Hence the SafeModel
        // converter is the mandatory gate in front of both (next test), and templates never receive domain objects.
        var property = sandbox is FluidSandbox
            ? sandbox.Render("{{ trap.Secret }}", model: Model.WithTrap(), skipModelCheck: true)
            : Assert.Throws<TemplateRejectedException>(() => sandbox.Render("{{ trap.Secret }}", model: Model.WithTrap(), skipModelCheck: true)).Message;
        Assert.Equal(sandbox is FluidSandbox, property.Contains("SECRET-CANARY", StringComparison.Ordinal));
        Assert.Contains("TRAP-TOSTRING-CANARY", sandbox.Render("{{ trap }}", model: Model.WithTrap(), skipModelCheck: true));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void E5_model_converter_rejects_domain_objects(ISandbox sandbox) =>
        Assert.Throws<TemplateRejectedException>(() => sandbox.Render("{{ organization.name }}", model: Model.WithTrap()));

    // Default HTML encoding of variable output and a working happy path.
    [Theory]
    [MemberData(nameof(Engines))]
    public void E5_happy_path_html_encodes_variables_by_default(ISandbox sandbox)
    {
        var output = sandbox.Render("Hello {{ user.display_name }}, welcome to {{ organization.name }}. {{ link }}");
        Assert.Contains("Acme", output);
        Assert.DoesNotContain("<b>", output);
    }
}
