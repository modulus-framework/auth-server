using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Notifications.Application;

namespace Synvro.Modules.Notifications.Tests;

/// <summary>Owner decision 2026-11-25 (gap G-16): whoever controls an organization's mail server or templates can read or redirect its password-reset links, so changing either needs a step-up.</summary>
public class MailChangeProtectionTests
{
    [Theory]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-09")]
    [InlineData(typeof(PutEmailSettingsCommand))]
    [InlineData(typeof(PutTemplateCommand))]
    public void Changing_mail_settings_or_a_template_needs_a_step_up(Type command) => Assert.True(typeof(IRequiresStepUp).IsAssignableFrom(command));
}
