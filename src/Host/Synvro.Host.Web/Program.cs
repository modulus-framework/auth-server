using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Web;
using Synvro.Bff;
using Synvro.Modules.Audit.Api;
using Synvro.Modules.Consent.Api;
using Synvro.Modules.Audit.Infrastructure;
using Synvro.Modules.Applications.Api;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.UsersCredentials.Api;
using Synvro.Modules.Authorization.Api;
using Synvro.Modules.MfaTotp.Api;
using Synvro.Host.Web;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Api;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.Notifications.Api;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.Consent.Infrastructure;
using Synvro.Modules.Sessions.Api;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.OidcFederation.Api;
using Synvro.Modules.OidcFederation.Infrastructure;
using Synvro.Modules.UnitsGroups.Api;
using Synvro.Modules.UnitsGroups.Infrastructure;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.KeyLifecycle.Api;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Api;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Health;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Metrics;

// Operator command (FR-PLT-001): "dotnet Synvro.Host.Web.dll setup-token" prints the waiting setup token once and removes its file. It starts no server and needs no database.
if (args is [SetupTokenCommand.Name])
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddEnvironmentVariables("SYNVRO_").Build();
    var development = string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);
    return SetupTokenCommand.Run(new SetupTokenFile(configuration["Platform:SetupTokenDirectory"], development), Console.Out, Console.Error);
}

// Operator command (FR-USR-003, ADR-004): "dotnet Synvro.Host.Web.dll password-benchmark" times password hashing on this machine with the Passwords:Argon2 settings of the environment.
// It starts no server and needs no database.
if (args is [PasswordBenchmarkCommand.Name, .. var benchmarkArguments])
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddEnvironmentVariables("SYNVRO_").Build();
    return PasswordBenchmarkCommand.Run(benchmarkArguments, configuration.GetSection(Argon2Options.Section).Get<Argon2Options>() ?? new Argon2Options(), Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables("SYNVRO_");
// First: published development keys, and a plain OpenBao token outside Development, stop the host (FR-FND-005).
StartupSecurity.Check(builder.Configuration, builder.Environment.IsDevelopment());
builder.ConfigureSynvroShutdown();
builder.Services.AddSynvroHttp();
builder.Services.AddApiDescription();
builder.Services.AddSynvroMetrics();
builder.Services.AddSynvroPlatformDependencies();
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSynvroCommands();
// Until authentication lands (modules 002/013) every caller is anonymous and the deny-all authorizer refuses every admin call: fail closed.
builder.Services.AddScoped<Synvro.Host.Web.RequestActor>();
builder.Services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICurrentActor>(sp => sp.GetRequiredService<Synvro.Host.Web.RequestActor>());
builder.Services.AddScoped<Synvro.BuildingBlocks.Application.Events.IEventScopeInitializer, Synvro.Host.Web.SystemEventScope>();
builder.Services.AddSynvroPersistence(builder.Configuration.GetSection("Database")["ConnectionString"] ?? throw new InvalidOperationException("Setting 'Database:ConnectionString' is required."));
// Attempted changes that are refused go into the audit trail, a limited number per caller (AS-AUD-10); the counts are the shared ones.
builder.Services.AddRefusalAudit();
builder.Services.AddOrganizationTenancy();
// Platform:AdminSignInRedirectUris:0.. are the exact addresses of the admin sign-in client; first-run setup is refused without a valid one.
builder.Services.AddPlatformBootstrap(new PlatformOptions(
    builder.Configuration.GetSection("Platform")["Hostname"] ?? "platform.auth.localhost",
    AdminSignInRedirectUris: builder.Configuration.GetSection("Platform:AdminSignInRedirectUris").Get<string[]>()?.Where(u => !string.IsNullOrWhiteSpace(u)).ToArray(),
    SetupTokenDirectory: builder.Configuration.GetSection("Platform")["SetupTokenDirectory"]));
builder.Services.AddAuthorizationModule();
builder.Services.AddUsersModule(new BreachedPasswordOptions(builder.Configuration[BreachedPasswordOptions.Setting]));
// Mandatory keys (FR-FND-005): a missing or unusable one stops the host here, naming the setting. Retired versions keep older records readable. OpenBao-backed once module 006 lands.
static Dictionary<string, string?> Versions(IConfiguration configuration, string section) => configuration.GetSection(section).GetChildren().ToDictionary(c => c.Key, c => c.Value);
// The pepper keys the hash of client secrets.
builder.Services.AddApplicationsModule(new ClientSecretPepperOptions(
    builder.Configuration["Applications:SecretPepper"], builder.Configuration["Applications:SecretPepperId"], Versions(builder.Configuration, "Applications:RetiredSecretPeppers")),
    // A client's key set address is guarded like a provider address; the private network is reachable only where Development allows it (checked below).
    builder.Configuration.GetValue("Federation:AllowPrivateNetworks", false));
builder.Services.AddSessionsModule();
builder.Services.AddUnitsGroupsModule();
builder.Services.AddConsentModule();
// The audit store and its integrity check. The Worker writes the daily anchors into Audit:Anchors:Directory; this host reads them to compare.
builder.Services.AddAuditModule(new AuditAnchorOptions(builder.Configuration[AuditAnchorOptions.Setting]));
// Queued notifications: payloads are sealed (Notifications:PayloadKey) and recipients fingerprinted (Notifications:RecipientSalt); missing or malformed secrets stop startup (fail closed).
builder.Services.AddNotificationsModule(builder.Configuration);
// Seals TOTP secrets (AES-256-GCM).
builder.Services.AddMfaTotpModule(new MfaSecretKeyOptions(
    builder.Configuration["Mfa:SecretKey"], builder.Configuration["Mfa:SecretKeyVersion"], Versions(builder.Configuration, "Mfa:RetiredSecretKeys")));
// Signing keys live in OpenBao Transit (module 006, ADR-006). Without OpenBao only Development may run, and only when the interim in-memory keys, lost on restart, are switched on (FR-FND-005).
var openBao = builder.Configuration.GetSection(OpenBaoOptions.Section).Get<OpenBaoOptions>() ?? new OpenBaoOptions();
if (!string.IsNullOrWhiteSpace(openBao.Address))
{
    builder.Services.AddKeyLifecycleModule(openBao);
    builder.Services.AddPortalClientProvisioning(); // tenant console-client step: the secret goes to OpenBao KV
    builder.Services.AddTransitSigningKeys();
}
else if (!builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Setting 'OpenBao:Address' is required outside Development: signing keys live in OpenBao.");
}
else if (!builder.Configuration.GetValue("Keys:AllowInMemorySigningKeys", false))
{
    throw new InvalidOperationException("Setting 'OpenBao:Address' is required. In Development only, 'Keys:AllowInMemorySigningKeys=true' uses signing keys that are generated in memory and lost on restart.");
}

// External identity providers (module 014). Their secrets need OpenBao; without it none can be registered.
var allowPrivateProviders = builder.Configuration.GetValue("Federation:AllowPrivateNetworks", false);
if (allowPrivateProviders && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Setting 'Federation:AllowPrivateNetworks' is for Development only: it would let a registered provider address reach the private network.");
}

builder.Services.AddOidcFederationModule(allowPrivateProviders, openBao.KvMount);
Synvro.Modules.ManagementApi.Infrastructure.ManagementApiExtensions.AddManagementApiModule(builder.Services, openBao.KvMount);

// The rate limit counters are shared between instances in Valkey (ADR-009).
builder.Services.AddValkeyRateCounters();
builder.Services.AddAuthPageRateLimit(
    builder.Configuration.GetValue("AuthFlows:PageRateLimit:PermitLimit", AuthPageRateLimit.DefaultPermits),
    TimeSpan.FromSeconds(builder.Configuration.GetValue("AuthFlows:PageRateLimit:WindowSeconds", (int)AuthPageRateLimit.DefaultWindow.TotalSeconds)),
    builder.Configuration.GetValue("AuthFlows:PageRateLimit:BurstPermitLimit", AuthPageRateLimit.DefaultBurstPermits),
    TimeSpan.FromSeconds(builder.Configuration.GetValue("AuthFlows:PageRateLimit:BurstWindowSeconds", (int)AuthPageRateLimit.DefaultBurstWindow.TotalSeconds)));
// HTTPS is required outside Development. `Protocol:RequireHttps=false` exists only for the development Compose stack, which has no TLS in front of it; never set it in production.
// The organization's quota on the admin API, all principals together (FR-API-004, AS-API-10): 3,000 a minute unless set, 1 to 1,000,000; anything else stops the host.
builder.Services.AddProtocolModule(new ProtocolOptions(
    RequireHttps: builder.Configuration.GetValue("Protocol:RequireHttps", !builder.Environment.IsDevelopment()),
    AdminOrganizationPerMinute: builder.Configuration.GetValue("Protocol:AdminRequestsPerOrganizationPerMinute", ProtocolOptions.DefaultAdminOrganizationPerMinute)));
builder.Services.AddDeletionLogoutSigning(); // the Worker deletes accounts and has no key (AS-USR-54)

// The outbox dispatcher runs here, in the one host that has every module's consumers: a message counts as dispatched when all consumers of its process succeeded, so consumers must not be split
// across hosts. Several web instances are fine (messages are claimed with SKIP LOCKED).
builder.Services.AddOutboxDispatcher();
builder.Services.AddReadinessReport(); // readiness as a metric, for the alert (FR-OPS-003)

// The Identity Console's backend-for-frontend (FR-CON-001, ADR-007): off unless Console:Enabled. Its settings are checked here, so a missing one stops the host (FR-FND-005).
var consoleEnabled = builder.Configuration.GetValue("Console:Enabled", false);
if (consoleEnabled)
{
    if (string.IsNullOrWhiteSpace(openBao.Address))
    {
        throw new InvalidOperationException("Setting 'OpenBao:Address' is required with 'Console:Enabled': the Console client's secret lives in OpenBao.");
    }

    builder.Services.AddSingleton<IBffOrganization, PlatformBffOrganization>();
    builder.Services.AddSingleton<IBffClientSecret, Synvro.Host.Web.VaultBffClientSecret>();
    var console = BffOptions.Create(
        builder.Configuration["Console:PublicOrigin"], builder.Configuration["Console:BackchannelAddress"], builder.Configuration["Console:SessionKey"], AdminAccess.SignInClientId);
    // The sign-in clients are then confidential: the platform's at first-run setup (AS-PLT-21), and over https every new tenant's at provisioning (FR-APP-008).
    builder.Services.AddSingleton(new Synvro.Modules.Applications.Contracts.AdminSignInOptions(Confidential: true, ConsoleAddress: console.PublicOrigin));
    builder.Services.AddSynvroBff(console);
}

// The Account Portal's backend-for-frontend (FR-ACC-002, spec 018): off unless AccountPortal:Enabled. It reads each organization's portal client from OpenBao.
var accountEnabled = builder.Configuration.GetValue("AccountPortal:Enabled", false);
if (accountEnabled)
{
    if (string.IsNullOrWhiteSpace(openBao.Address))
    {
        throw new InvalidOperationException("Setting 'OpenBao:Address' is required with 'AccountPortal:Enabled': each organization's portal client secret lives in OpenBao.");
    }

    builder.Services.TryAddSingleton<IBffOrganization, PlatformBffOrganization>();
    builder.Services.AddSingleton<IAccountPortalClients, Synvro.Host.Web.VaultAccountPortalClients>();
    var portal = BffOptions.Create(
        builder.Configuration["AccountPortal:PublicOrigin"], builder.Configuration["AccountPortal:BackchannelAddress"], builder.Configuration["AccountPortal:SessionKey"], "account-portal", "AccountPortal");
    // The portal client of each new organization is then registered with the address this backend uses (port included).
    builder.Services.AddSingleton(new Synvro.Modules.Applications.Contracts.AccountPortalOptions(portal.PublicOrigin));
    builder.Services.AddSynvroAccountBff(portal);
}

var app = builder.Build();
app.UseSynvroHttp();
app.UseOrganizationResolution(); // first after correlation and error handling: unknown host 421, non-Active organization 403 (health and metrics bypass)
app.UseOrganizationKeyRefresh(); // keys changed by another instance or the worker count from this request on (FR-OPS-005)
if (consoleEnabled)
{
    if (builder.Configuration["Console:AssetsPath"] is { Length: > 0 } assets)
    {
        app.UseSynvroConsoleAssets(assets);
    }

    app.UseSynvroBffProxy(); // before routing and bearer validation: /bff/api/* becomes an ordinary admin API request
}

if (accountEnabled)
{
    if (builder.Configuration["AccountPortal:AssetsPath"] is { Length: > 0 } accountAssets)
    {
        app.UseSynvroAccountAssets(accountAssets);
    }

    app.UseSynvroAccountBffProxy(); // /account/bff/api/* becomes an ordinary account API request
}

app.UseRouting(); // explicit, so that it sees the path the proxy rewrote
app.UseSynvroMetrics();
app.UseProtocol(); // OpenIddict: discovery, JWKS, token (organization host = issuer)
app.UseBearerActor();
app.UseRateLimiter();
app.UseListQueryRules(); // after the caller is known and counted: a page of 1 to 200, and no sorting
app.MapSynvroHealth();
app.MapSynvroMetrics();
app.MapOrganizationTenancyApi();
app.MapPlatformBootstrapApi();
app.MapApplicationsApi();
app.MapNotificationsApi();
if (!string.IsNullOrWhiteSpace(openBao.Address))
{
    app.MapKeysApi();
}
app.MapUsersApi();
app.MapSessionsApi();
app.MapUnitsApi();
app.MapFederationApi();
app.MapAuthorizationApi();
app.MapMfaAdminApi();
app.MapAuditApi();
app.MapConsentAdminApi();
Synvro.Modules.ManagementApi.Api.ManagementApiEndpoints.MapManagementApi(app);
app.MapApiDescription();
if (consoleEnabled)
{
    app.MapSynvroBff();
}

if (accountEnabled)
{
    app.MapSynvroAccountBff();
}

app.MapProtocolEndpoints(); // /connect/authorize (OpenIddict passthrough)
app.MapAuthFlowsEndpoints(); // /auth/login, /auth/logout
app.MapRegistrationEndpoints(); // /auth/register, /auth/verify-email: 404 unless the organization allows self-registration

await app.RunAsync();
return 0;

// Marker so integration tests can use WebApplicationFactory<Program>.
#pragma warning disable CA1050
public partial class Program;
#pragma warning restore CA1050
