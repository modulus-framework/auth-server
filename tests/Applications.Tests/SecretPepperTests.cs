using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.Applications.Infrastructure;

namespace Synvro.Modules.Applications.Tests;

/// <summary>FR-FND-005, AS-FND-11: the client-secret pepper is mandatory and versioned: each stored hash names its pepper, and retired peppers keep verifying.</summary>
public class SecretPepperTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    private static ClientSecrets Secrets(ClientSecretPepperOptions options)
    {
        var services = new ServiceCollection();
        services.AddApplicationsModule(options);
        return new ClientSecrets((IClientSecretPepperSource)services.Single(d => d.ServiceType == typeof(IClientSecretPepperSource)).ImplementationInstance!);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    public void A_secret_hashed_with_the_old_pepper_still_verifies_after_rotation_and_new_ones_use_the_new_pepper()
    {
        var before = Secrets(new ClientSecretPepperOptions(Key(1))).Issue(Now)!.Value;

        var rotated = Secrets(new ClientSecretPepperOptions(Key(2), "2", new Dictionary<string, string?> { ["1"] = Key(1) }));
        var after = rotated.Issue(Now)!.Value;

        Assert.Equal(1, before.Credential.PepperId);
        Assert.Equal(2, after.Credential.PepperId);
        Assert.True(rotated.Verify(before.Secret, before.Credential));
        Assert.True(rotated.Verify(after.Secret, after.Credential));
        Assert.False(Secrets(new ClientSecretPepperOptions(Key(2), "2")).Verify(before.Secret, before.Credential));
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("canary-not-base64!!")]
    [InlineData("Y2FuYXJ5LXRvby1zaG9ydA==")]
    public void The_module_cannot_be_registered_without_a_usable_pepper(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddApplicationsModule(new ClientSecretPepperOptions(value)));

        Assert.Contains("Applications:SecretPepper", error.Message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [InlineData("0", null, "Applications:SecretPepperId")]
    [InlineData("40000", null, "Applications:SecretPepperId")]
    [InlineData("two", null, "Applications:SecretPepperId")]
    [InlineData("2", "2", "Applications:RetiredSecretPeppers:2")]
    [InlineData("2", "x", "Applications:RetiredSecretPeppers:x")]
    public void An_invalid_pepper_id_is_refused(string id, string? retiredId, string setting)
    {
        var retired = retiredId is null ? null : new Dictionary<string, string?> { [retiredId] = Key(1) };

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddApplicationsModule(new ClientSecretPepperOptions(Key(2), id, retired)));

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
    }
}
