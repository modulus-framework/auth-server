using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Isolation.Tests;

/// <summary>The token claims of a person read from the real database (FR-AZ-001, AS-AZ-18, AS-AZ-21), as the application role under row level security.</summary>
public sealed partial class GroupRoleTests
{
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-18")]
    [Trait("AS", "AS-AZ-21")]
    public async Task Claims_name_the_custom_roles_and_groups_of_a_person_and_of_no_other_organization()
    {
        await using var w = await WorldAsync();
        var parent = await w.GroupAsync("Finance");
        var child = await w.GroupAsync("Payroll", parent.Id);
        var person = await w.PersonAsync();
        await w.Ok(w.Owner, new AddGroupMemberCommand(child.Id, person));
        var clerk = await w.Ok(w.Owner, new CreateCustomRoleCommand("Clerk", null, ["unit.member.manage"], null));
        Assert.True((await w.SetRolesAsync(w.Owner, parent.Id, clerk.Id, "auditor")).IsSuccess);
        var resolver = w.Services.GetRequiredService<IClaimsResolver>();
        string[] scopes = [ClaimScopes.Roles, ClaimScopes.Permissions, ClaimScopes.Groups];

        var claims = await resolver.ResolveAsync(w.Org, person, scopes, default);

        // The built-in role and the catalogue permission stay out.
        Assert.Equal(["Clerk"], claims.Roles);
        Assert.Empty(claims.Permissions!);
        Assert.Equal(["Finance", "Payroll"], claims.Groups);

        var elsewhere = await resolver.ResolveAsync(Guid.CreateVersion7(), person, scopes, default);
        Assert.Empty(elsewhere.Roles!);
        Assert.Empty(elsewhere.Groups!);

        await w.Ok(w.Owner, new RemoveGroupMemberCommand(child.Id, person));
        var after = await resolver.ResolveAsync(w.Org, person, scopes, default);
        Assert.Empty(after.Roles!);
        Assert.Empty(after.Groups!);
    }
}
