using Synvro.BuildingBlocks.Infrastructure;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Health;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Host.Worker;
using Synvro.Modules.Audit.Infrastructure;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;
using Synvro.Modules.Protocol.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddEnvironmentVariables("SYNVRO_");
// First: published development keys, and a plain OpenBao token outside Development, stop the host (FR-FND-005).
StartupSecurity.Check(builder.Configuration, builder.Environment.IsDevelopment());
builder.ConfigureSynvroShutdown();
builder.Services.AddHttpClient();
builder.Services.AddSynvroPlatformDependencies();
builder.Services.AddSynvroPersistence(builder.Configuration.GetSection("Database")["ConnectionString"] ?? throw new InvalidOperationException("Setting 'Database:ConnectionString' is required."));
builder.Services.AddSingleton<IOrganizationLister, PostgresOrganizationLister>();
builder.Services.AddProtocolRetention();
// The daily copies of every audit chain's head, outside the database (FR-AUD-002). Without the folder none are written and the job says so.
builder.Services.AddAuditAnchorExport(new AuditAnchorOptions(builder.Configuration[AuditAnchorOptions.Setting]));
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
builder.Services.AddHostedService<WorkerHeartbeat>();

var host = builder.Build();
await host.RunAsync();
