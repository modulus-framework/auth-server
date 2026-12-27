using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Synvro.BuildingBlocks.Infrastructure;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Health;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Host.Worker;
using Synvro.Bff;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.Consent.Infrastructure;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.UnitsGroups.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;
using Synvro.Modules.Audit.Infrastructure;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;
using Synvro.Modules.PlatformBootstrap.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;

// A web application only to serve /metrics on the internal port; the Worker has no other endpoint.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables("SYNVRO_");
if (string.IsNullOrEmpty(builder.Configuration[WebHostDefaults.ServerUrlsKey]))
{
    builder.WebHost.UseUrls($"http://127.0.0.1:{new MetricsOptions().InternalPort}");
}
// First: published development keys, and a plain OpenBao token outside Development, stop the host (FR-FND-005).
StartupSecurity.Check(builder.Configuration, builder.Environment.IsDevelopment());
// A command of this image instead of the service: the operator destroys an erased organization's secrets and keys with their own OpenBao token (FR-RLM-010).
if (args is [EraseSecretsCli.Name, .. var rest])
{
    return await EraseSecretsCli.RunAsync(rest, builder.Configuration, Console.Out, Console.Error, CancellationToken.None);
}

// The operator puts one given-up event back, recorded in the audit trail (FR-OPS-004).
if (args is [RequeueDeadLetterCli.Name, .. var requeueArguments])
{
    return await RequeueDeadLetterCli.RunAsync(requeueArguments, builder.Configuration, Console.Out, Console.Error, CancellationToken.None);
}

if (args is [RequeueDeadLetterCli.DiscardName, .. var discardArguments])
{
    return await RequeueDeadLetterCli.RunAsync(discardArguments, builder.Configuration, Console.Out, Console.Error, CancellationToken.None, discard: true);
}

builder.ConfigureSynvroShutdown();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning); // otherwise every scrape of /metrics writes several lines
builder.Services.AddSynvroMetrics();
builder.Services.AddHttpClient();
builder.Services.AddSynvroPlatformDependencies();
builder.Services.AddSynvroPersistence(builder.Configuration.GetSection("Database")["ConnectionString"] ?? throw new InvalidOperationException("Setting 'Database:ConnectionString' is required."));
builder.Services.AddSingleton<IOrganizationLister, PostgresOrganizationLister>();
builder.Services.AddProtocolRetention();
// Finishes a sign-out of everyone: revokes the token families of people's sessions (FR-SES-013, AS-SES-28). The request has already set the gate and queued the logouts.
builder.Services.AddPersonTokenSweep();
builder.Services.AddSignOutSweepJob();
// Removes the personal data of people whose 14 days after asking for deletion have passed (FR-USR-009).
builder.Services.AddSingleton<IOrganizationLegalHold, PostgresOrganizationLister>();
builder.Services.AddSingleton<Synvro.Modules.Authorization.Contracts.IOrganizationOwnerDirectory, PostgresOrganizationOwnerDirectory>();
builder.Services.AddSingleton<Synvro.Modules.Authorization.Contracts.ISecurityAdminDirectory, PostgresSecurityAdminDirectory>();
builder.Services.AddSingleton<PostgresPlatformDirectory>();
builder.Services.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource>(sp => sp.GetRequiredService<PostgresPlatformDirectory>());
builder.Services.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory>(sp => sp.GetRequiredService<PostgresPlatformDirectory>());
foreach (var step in new[] { MfaPersonalData.Step, AuthorizationPersonalData.Step, SessionsPersonalData.Step, ConsentPersonalData.Step, ProtocolPersonalData.Step, UsersPersonalData.Removal, UnitsPersonalData.Step, Synvro.Modules.OidcFederation.Infrastructure.FederationPersonalData.Step })
{
    builder.Services.AddSingleton(step);
}

builder.Services.AddAccountDeletionJob();
// Empties registrations nobody confirmed, 7 days after their link ended (FR-USR-002, G-24).
builder.Services.AddRegistrationCleanupJob();
// The daily copies of every audit chain's head, outside the database, and the hourly check of every chain (FR-AUD-002). Without the folder no copies are written and both jobs say so.
// Also the hourly deletion of client addresses past their period (FR-AUD-001).
// Without it client addresses would be kept for ever, so the worker does not start (FR-AUD-001).
var retentionConnection = builder.Configuration.GetSection("Database")["RetentionConnectionString"] is { Length: > 0 } retention
    ? retention
    : throw new InvalidOperationException("Setting 'Database:RetentionConnectionString' is required: the synvro_retention connection that deletes client addresses past their period.");
builder.Services.AddAuditJobs(new AuditAnchorOptions(builder.Configuration[AuditAnchorOptions.Setting]), retentionConnection);
// Deletes delivered outbox events and ended sessions after their period (FR-FND-010).
builder.Services.AddOperationalRetention(retentionConnection);
var openBao = builder.Configuration.GetSection(OpenBaoOptions.Section).Get<OpenBaoOptions>() ?? new OpenBaoOptions();
if (!string.IsNullOrWhiteSpace(openBao.Address))
{
    builder.Services.AddKeyLifecycleModule(openBao);
    builder.Services.AddKeyMaintenanceJob();
}

builder.Services.AddBackchannelLogoutDelivery();
builder.Services.AddNotificationsModule(builder.Configuration);
builder.Services.AddSmtpChannel(builder.Configuration);
builder.Services.AddNotificationDelivery();
Synvro.Modules.ManagementApi.Infrastructure.ManagementApiExtensions.AddWebhookDelivery(builder.Services);
// Removes report files past their day (FR-API-007); the reports are built in the web host, which dispatches the outbox.
Synvro.Modules.ManagementApi.Infrastructure.ManagementApiExtensions.AddReportExpiry(builder.Services, retentionConnection);
// Ends owner recoveries that ran out of time or whose organization left Active (FR-RLM-009).
builder.Services.AddOwnerRecoveryExpiryJob();
// Reports platform administrators added or changed lately, also past the application (FR-FND-009).
builder.Services.AddPlatformAdminWatch();
// Outbox lag and dead letters (FR-OPS-003): in the Worker, so that a web host whose dispatcher stopped is seen.
builder.Services.AddOutboxWatch();
// The erasure of deleted organizations (FR-RLM-010), off unless the operator switches it on. Even while off, the job reports the overdue and the stalled ones.
var switchValue = builder.Configuration[ErasureSettings.EnabledSetting];
var erasureOn = false;
if (!string.IsNullOrEmpty(switchValue) && !bool.TryParse(switchValue, out erasureOn))
{
    throw new InvalidOperationException($"Setting '{ErasureSettings.EnabledSetting}' must be true or false.");
}

// Every module's data step and the key records. A step left out stops the host when erasure is on.
builder.Services.AddOrganizationErasureJob(
    new ErasureSettings(erasureOn, builder.Configuration[ErasureSettings.EraserSetting]),
    [
        UsersErasure.Step, MfaErasure.Step, SessionsErasure.Step, ConsentErasure.Step, BffErasure.Step, ApplicationsErasure.Step, UnitsErasure.Step, Synvro.Modules.OidcFederation.Infrastructure.FederationErasure.Step,
        Synvro.Modules.ManagementApi.Infrastructure.ManagementApiErasure.Step,
        ProtocolErasure.Step, AuthorizationErasure.Step, NotificationsErasure.Step, AuditErasure.Step, CoreErasure.Step, KeyRecordsErasure.Step,
    ]);
builder.Services.AddHostedService<WorkerHeartbeat>();

var app = builder.Build();
_ = app.Services.GetRequiredService<PrometheusRegistry>(); // listens from the start: what is counted before the first scrape is not lost
app.MapSynvroMetrics();
await app.RunAsync();
return 0;
