using Synvro.Gates;

namespace Synvro.Gates.Tests;

public class LicenseGateTests
{
    private const string Inventory = """
        | Component | Purpose | Licence (claimed) | Status | Version (locked) | Notes |
        |---|---|---|---|---|---|
        | xunit | Tests | Apache-2.0 | Declared | 2.9.3 | locked |
        | Npgsql | PostgreSQL driver | PostgreSQL licence | Declared | 10.0.4 | locked |
        | Some.Copyleft | Something | GPL-3.0 | Claimed | 1.0.0 | |
        | Tool.Dual | Something | MIT / Apache-2.0 | Claimed | 1.0.0 | |
        """;

    private static string Props(params (string Id, string Version)[] packages) =>
        "<Project><ItemGroup>" + string.Concat(packages.Select(p => $"<PackageVersion Include=\"{p.Id}\" Version=\"{p.Version}\" />")) + "</ItemGroup></Project>";

    // --- AS-FND-08: a PR adding a dependency outside the licence allow-list fails the licence gate.
    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-08")]
    public void A_package_with_a_licence_outside_the_allow_list_fails_the_gate()
    {
        var violations = LicenseGate.Check(Props(("xunit", "2.9.3"), ("Some.Copyleft", "1.0.0")), Inventory, LicenseGate.DefaultAllowList);

        var violation = Assert.Single(violations);
        Assert.Contains("Some.Copyleft", violation, StringComparison.Ordinal);
        Assert.Contains("GPL-3.0", violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-08")]
    public void A_package_missing_from_the_inventory_fails_the_gate()
    {
        var violations = LicenseGate.Check(Props(("Unlisted.Package", "1.2.3")), Inventory, LicenseGate.DefaultAllowList);

        Assert.Contains(violations, v => v.Contains("Unlisted.Package", StringComparison.Ordinal) && v.Contains("inventory", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-08")]
    public void Allow_listed_packages_pass_including_dual_and_named_licences()
    {
        var violations = LicenseGate.Check(Props(("xunit", "2.9.3"), ("Npgsql", "10.0.4"), ("Tool.Dual", "1.0.0")), Inventory, LicenseGate.DefaultAllowList);

        Assert.Empty(violations);
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-08")]
    public void The_locked_version_must_match_the_inventory()
    {
        var violations = LicenseGate.Check(Props(("xunit", "9.9.9")), Inventory, LicenseGate.DefaultAllowList);

        Assert.Contains(violations, v => v.Contains("xunit", StringComparison.Ordinal) && v.Contains("9.9.9", StringComparison.Ordinal));
    }
}

public class OpenApiDiffTests
{
    private const string Old = """
        openapi: 3.1.0
        paths:
          /things:
            get:
              operationId: listThings
              parameters:
                - name: limit
                  in: query
                  required: false
                  schema: { type: integer }
              responses:
                '200':
                  description: ok
                  content:
                    application/json:
                      schema:
                        $ref: '#/components/schemas/Thing'
            post:
              operationId: createThing
              requestBody:
                content:
                  application/json:
                    schema:
                      $ref: '#/components/schemas/ThingWrite'
              responses:
                '201': { description: created }
        components:
          schemas:
            Thing:
              type: object
              required: [id, name]
              properties:
                id: { type: string }
                name: { type: string }
                status: { type: string, enum: [a, b] }
            ThingWrite:
              type: object
              required: [name]
              properties:
                name: { type: string }
        """;

    // --- AS-FND-09: a PR that removes a field from an OpenAPI response fails the breaking-change check.
    private const string Common = """
        components:
          parameters:
            IfMatch: { name: If-Match, in: header, required: true, schema: { type: string } }
            Trace: { name: X-Trace, in: header, required: false, schema: { type: string } }
        """;

    private const string NoParameters = """
        paths:
          /things:
            put:
              responses: {}
        """;

    private static string With(string reference, bool onPath = false) => onPath
        ? $"paths:\n  /things:\n    parameters:\n      - $ref: '{reference}'\n    put:\n      responses: {{}}\n"
        : $"paths:\n  /things:\n    put:\n      parameters:\n        - $ref: '{reference}'\n      responses: {{}}\n";

    private static string? Shared(string file) => file == "../common.yaml" ? Common : null;

    [Theory]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_required_parameter_from_a_shared_file_is_breaking(bool onPath)
    {
        var found = OpenApiDiff.FindBreakingChanges(NoParameters, With("../common.yaml#/components/parameters/IfMatch", onPath), Shared, Shared);
        Assert.Contains(found, b => b.Contains("If-Match", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void An_optional_shared_parameter_is_not_breaking_and_one_that_cannot_be_read_is_reported()
    {
        Assert.Empty(OpenApiDiff.FindBreakingChanges(NoParameters, With("../common.yaml#/components/parameters/Trace"), Shared, Shared));

        // Fails closed: a reference the gate cannot follow could hide anything.
        foreach (var reference in new[] { "../missing.yaml#/components/parameters/IfMatch", "../common.yaml#/components/parameters/Nothing" })
        {
            Assert.Contains(OpenApiDiff.FindBreakingChanges(NoParameters, With(reference), Shared, Shared), b => b.Contains("cannot be resolved", StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void Removing_a_response_field_is_a_breaking_change()
    {
        var changed = Old.Replace("        name: { type: string }\n        status:", "        status:", StringComparison.Ordinal);

        var breaking = OpenApiDiff.FindBreakingChanges(Old, changed);

        Assert.Contains(breaking, b => b.Contains("name", StringComparison.Ordinal) && b.Contains("response", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void A_response_property_that_stops_being_required_is_breaking_and_a_request_property_that_does_is_not()
    {
        var relaxed = Old.Replace("required: [id, name]", "required: [id]", StringComparison.Ordinal);
        var dropped = Old.Replace("      required: [id, name]\n", string.Empty, StringComparison.Ordinal);
        var easierRequest = Old.Replace("      required: [name]\n", string.Empty, StringComparison.Ordinal);
        var stricterResponse = Old.Replace("required: [id, name]", "required: [id, name, status]", StringComparison.Ordinal);

        var found = Assert.Single(OpenApiDiff.FindBreakingChanges(Old, relaxed));
        Assert.Contains("'name' is no longer required", found, StringComparison.Ordinal);
        Assert.Equal(2, OpenApiDiff.FindBreakingChanges(Old, dropped).Count);
        Assert.Empty(OpenApiDiff.FindBreakingChanges(Old, easierRequest));
        Assert.Empty(OpenApiDiff.FindBreakingChanges(Old, stricterResponse));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void A_removed_response_property_is_reported_once()
    {
        var removed = Old.Replace("required: [id, name]", "required: [id]", StringComparison.Ordinal)
            .Replace("        name: { type: string }\n        status:", "        status:", StringComparison.Ordinal);

        Assert.Contains("was removed", Assert.Single(OpenApiDiff.FindBreakingChanges(Old, removed)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void Adding_a_response_field_or_an_optional_parameter_is_not_breaking()
    {
        var changed = Old.Replace("        status: { type: string, enum: [a, b] }", "        status: { type: string, enum: [a, b] }\n        extra: { type: string }", StringComparison.Ordinal)
            .Replace("          schema: { type: integer }", "          schema: { type: integer }\n        - name: q\n          in: query\n          required: false\n          schema: { type: string }", StringComparison.Ordinal);

        Assert.Empty(OpenApiDiff.FindBreakingChanges(Old, changed));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void Removing_an_operation_or_path_is_breaking()
    {
        var withoutPost = Old.Replace("    post:", "    x-removed:", StringComparison.Ordinal);

        Assert.Contains(OpenApiDiff.FindBreakingChanges(Old, withoutPost), b => b.Contains("POST /things", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void A_new_required_request_property_or_parameter_is_breaking()
    {
        var requiredProp = Old.Replace("      required: [name]\n      properties:\n        name: { type: string }", "      required: [name, color]\n      properties:\n        name: { type: string }\n        color: { type: string }", StringComparison.Ordinal);
        var requiredParam = Old.Replace("          required: false\n", "          required: true\n", StringComparison.Ordinal);

        Assert.Contains(OpenApiDiff.FindBreakingChanges(Old, requiredProp), b => b.Contains("color", StringComparison.Ordinal));
        Assert.Contains(OpenApiDiff.FindBreakingChanges(Old, requiredParam), b => b.Contains("limit", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void Removing_an_enum_value_from_a_response_or_changing_a_type_is_breaking()
    {
        var enumChanged = Old.Replace("enum: [a, b]", "enum: [a]", StringComparison.Ordinal);
        var typeChanged = Old.Replace("id: { type: string }", "id: { type: integer }", StringComparison.Ordinal);

        Assert.NotEmpty(OpenApiDiff.FindBreakingChanges(Old, enumChanged));
        Assert.NotEmpty(OpenApiDiff.FindBreakingChanges(Old, typeChanged));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    [Trait("AS", "AS-FND-09")]
    public void An_unchanged_document_has_no_breaking_changes()
    {
        Assert.Empty(OpenApiDiff.FindBreakingChanges(Old, Old));
    }
}

// The shapes of a document generated from the code (FR-API-001): a nullable value is a list of types, or a oneOf of null and a reference.
public class GeneratedDocumentDiffTests
{
    private static string Document(string nickname, string owner, string person = "name: { type: string }, mail: { type: string }") => $$"""
        openapi: 3.1.1
        paths:
          /things:
            get:
              responses:
                "200":
                  content:
                    application/json:
                      schema:
                        type: object
                        properties:
                          nickname: {{nickname}}
                          owner: {{owner}}
        components:
          schemas:
            Person: { type: object, properties: { {{person}} } }
        """;

    private const string Text = "{ type: ['null', string] }";
    private const string Ref = "{ oneOf: [ { type: 'null' }, { $ref: '#/components/schemas/Person' } ] }";

    [Fact]
    [Trait("FR", "FR-API-001")]
    [Trait("AS", "AS-API-01")]
    public void A_change_of_type_is_seen_when_the_type_is_a_list()
    {
        var found = OpenApiDiff.FindBreakingChanges(Document(Text, Ref), Document("{ type: ['null', integer] }", Ref));

        Assert.Contains("nickname", Assert.Single(found), StringComparison.Ordinal);
        Assert.Empty(OpenApiDiff.FindBreakingChanges(Document(Text, Ref), Document("{ type: [string, 'null'] }", Ref)));
    }

    [Fact]
    [Trait("FR", "FR-API-001")]
    [Trait("AS", "AS-API-01")]
    public void A_field_removed_behind_a_nullable_reference_is_breaking()
    {
        var found = OpenApiDiff.FindBreakingChanges(Document(Text, Ref), Document(Text, Ref, person: "name: { type: string }"));

        Assert.Contains("owner: property 'mail' was removed", Assert.Single(found), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-API-001")]
    [Trait("AS", "AS-API-01")]
    public void A_response_value_that_may_now_be_null_is_breaking()
    {
        var sure = "{ $ref: '#/components/schemas/Person' }";

        Assert.Contains("owner", Assert.Single(OpenApiDiff.FindBreakingChanges(Document(Text, sure), Document(Text, Ref))), StringComparison.Ordinal);
        Assert.Empty(OpenApiDiff.FindBreakingChanges(Document(Text, Ref), Document(Text, Ref)));
    }
}

public class NpmLicenseGateTests
{
    private const string Lockfile = """
        {
          "name": "synvro-web",
          "lockfileVersion": 3,
          "packages": {
            "": { "name": "synvro-web" },
            "node_modules/react": { "version": "19.3.1", "license": "MIT" },
            "node_modules/react-dom": { "version": "19.3.1", "license": "MIT" },
            "node_modules/left-pad": { "version": "1.0.0", "license": "WTFPL" },
            "node_modules/mystery": { "version": "2.0.0" },
            "node_modules/dual": { "version": "3.0.0", "license": "(MIT OR Apache-2.0)" },
            "node_modules/dev-tool": { "version": "4.0.0", "license": "MPL-2.0", "dev": true }
          }
        }
        """;

    // AS-FND-08 analogue for the web workspace: a transitive npm dependency outside the allow-list fails.
    [Fact]
    [Trait("FR", "FR-FND-007")]
    public void A_transitive_npm_package_outside_the_allow_list_fails_the_gate()
    {
        var violations = LicenseGate.CheckNpm(Lockfile, LicenseGate.DefaultAllowList);

        var violation = Assert.Single(violations, v => v.Contains("left-pad", StringComparison.Ordinal));
        Assert.Contains("WTFPL", violation, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    public void An_npm_package_with_an_undeclared_licence_fails_the_gate()
    {
        var violations = LicenseGate.CheckNpm(Lockfile, LicenseGate.DefaultAllowList);

        Assert.Contains(violations, v => v.Contains("mystery", StringComparison.Ordinal) && v.Contains("no licence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    public void Disjunctive_npm_licences_pass_when_any_spdx_id_is_allow_listed()
    {
        var violations = LicenseGate.CheckNpm(Lockfile, LicenseGate.DefaultAllowList);

        Assert.DoesNotContain(violations, v => v.Contains("dual", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-FND-007")]
    public void Allow_listed_dev_and_production_packages_pass()
    {
        var violations = LicenseGate.CheckNpm(Lockfile, LicenseGate.DefaultAllowList);

        Assert.DoesNotContain(violations, v => v.Contains("react", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains("dev-tool", StringComparison.Ordinal));
    }
}
