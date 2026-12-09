using DevDash.Contracts;
using DevDash.Core.Cleanup;
using DevDash.Hub;
using DevDash.Hub.Alerts;
using DevDash.Hub.Api;
using DevDash.Hub.Auth;
using DevDash.Hub.Backup;
using DevDash.Hub.Components;
using DevDash.Hub.Data;
using DevDash.Hub.GitHub;
using DevDash.Hub.Mcp;
using DevDash.Hub.Services;
using DevDash.Hub.T3;
using DevDash.Hub.Updates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// `restore <backup.zip>`, with the hub stopped: puts a backup back into the data directory and exits (docs/backup.md).
if (args.Length > 0 && args[0] == BackupRestore.Command)
{
    var restore = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
    var dataDirectory = HubPaths.DataDirectory(restore.Environment, restore.Configuration.GetSection(HubOptions.SectionName).Get<HubOptions>() ?? new HubOptions());
    return BackupRestore.Run(args, dataDirectory, DateTimeOffset.UtcNow, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<HubOptions>(builder.Configuration.GetSection(HubOptions.SectionName));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<GitHubOptions>(builder.Configuration.GetSection(GitHubOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);

// ---- storage: SQLite through EF Core ------------------------------------------------------------
builder.Services.AddDbContextFactory<DevDashDbContext>((services, options) =>
{
    var connection = builder.Configuration.GetConnectionString("DevDash");
    if (string.IsNullOrWhiteSpace(connection))
    {
        var dir = HubPaths.DataDirectory(services.GetRequiredService<IHostEnvironment>(), services.GetRequiredService<IOptions<HubOptions>>().Value);
        connection = $"Data Source={Path.Combine(dir, "devdash.db")}";
    }

    options.UseSqlite(connection);
});

// Data-protection keys (antiforgery, Blazor circuits) live next to the database so they survive
// container rebuilds instead of being regenerated in the container's home directory.
var hubOptionsAtStartup = builder.Configuration.GetSection(HubOptions.SectionName).Get<HubOptions>() ?? new HubOptions();
builder.Services.AddDataProtection()
    .SetApplicationName("DevDash")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(HubPaths.DataDirectory(builder.Environment, hubOptionsAtStartup), "keys")));

// ---- auth ---------------------------------------------------------------------------------------
// Browser users and agents authenticate differently. The browser side goes through
// IBrowserIdentityProvider so phase 4 can swap in Tailscale identity headers.
var authMode = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()?.Mode ?? "LocalDev";
if (authMode.Equals("LocalDev", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IBrowserIdentityProvider, LocalDevIdentityProvider>();
}
else if (authMode.Equals("Tailscale", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IBrowserIdentityProvider, TailscaleIdentityProvider>();
}
else
{
    throw new InvalidOperationException($"Auth:Mode '{authMode}' is not supported. Use 'LocalDev' or 'Tailscale'.");
}

builder.Services.AddAuthentication(BrowserAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, BrowserAuthenticationHandler>(BrowserAuthenticationHandler.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, AgentKeyAuthenticationHandler>(AgentKeyAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder(BrowserAuthenticationHandler.SchemeName).RequireAuthenticatedUser().Build())
    .AddPolicy(ApiEndpoints.AgentPolicy, policy => policy
        .AddAuthenticationSchemes(AgentKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireClaim(AgentKeyAuthenticationHandler.KeyIdClaim));
builder.Services.AddSingleton<ApiKeyService>();

// ---- dashboard state ----------------------------------------------------------------------------
builder.Services.AddSingleton<DashboardNotifier>();
builder.Services.AddSingleton<SnapshotStore>();
builder.Services.AddSingleton<DevDash.Hub.History.HistoryStore>();
builder.Services.AddSingleton<IDescriptionProvider, DefaultDescriptionProvider>();
builder.Services.AddSingleton<RepoCatalog>();
builder.Services.AddSingleton(_ => new CleanupEngine());
builder.Services.AddSingleton<ActionSignals>();
builder.Services.AddSingleton<ActionQueue>();
builder.Services.AddSingleton<RefreshService>();
builder.Services.AddScoped<RefreshBoard>();
builder.Services.AddSingleton<TombstoneStore>();
builder.Services.AddScoped<ActionBoard>();
builder.Services.AddScoped<CatchUpBoard>(); // "bring up to date" batches on the Local page (§31)
builder.Services.AddHostedService<ActionExpiryService>();
builder.Services.AddSingleton<FindingsService>();
builder.Services.AddSingleton<SafetyService>();
builder.Services.AddSingleton<NavCounts>();
builder.Services.AddSingleton<RepoNotes>();

// ---- backups and housekeeping (§26) ---------------------------------------------------------------
builder.Services.AddSingleton<BackupService>();
builder.Services.AddSingleton<HubPruning>();
builder.Services.AddHostedService<MaintenanceWorker>();

// ---- GitHub -------------------------------------------------------------------------------------
builder.Services.AddSingleton<IGitHubTokenProvider, GitHubTokenProvider>();
builder.Services.AddHttpClient<GitHubClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<GitHubStore>();
builder.Services.AddSingleton<GitHubPoller>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GitHubPoller>());

// ---- T3 Code threads and GitHub issues (0.7.0) ---------------------------------------------------
builder.Services.AddT3Integration();

// ---- alerts --------------------------------------------------------------------------------------
// No request logging for this client: the addresses it posts to are secrets (a webhook id, an ntfy topic).
// Every connection is checked after DNS: never a link-local or cloud metadata address.
builder.Services.AddHttpClient<AlertSender>(c => c.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(AlertAddressGuard.CreateHandler)
    .RemoveAllLoggers();
builder.Services.AddSingleton<AlertSettings>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddHostedService<AlertWorker>();

// ---- agent releases and updates -----------------------------------------------------------------
builder.Services.AddHttpClient<ReleaseClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<ReleaseStore>();
builder.Services.AddSingleton<ReleasePoller>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReleasePoller>());
builder.Services.AddSingleton<AgentUpdates>();

// ---- MCP server for Claude (§19) ------------------------------------------------------------------
builder.Services.AddDevDashMcp();

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = SnapshotSchema.JsonOptions.DefaultIgnoreCondition;
});

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(circuits =>
    {
        // A tab whose laptop slept, or a phone that locked, comes back to the same page with what was typed in it:
        // a half-written prompt, unsaved settings, a new key still on screen. The default keeps a dropped circuit for
        // about three minutes. One person with a tab or two open costs little to keep overnight (PLAN.md §30).
        circuits.DisconnectedCircuitRetentionPeriod = TimeSpan.FromHours(12);
        circuits.DisconnectedCircuitMaxRetained = 20;
    });

var app = builder.Build();

// Create the schema, make sure an agent key exists, and load the last known state.
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync())
{
    // EnsureCreated does nothing for a database made by an earlier version, so this also adds what it lacks, and
    // refuses one this hub cannot use (written by a newer hub, or missing what it cannot add) before anything reads it.
    try
    {
        var added = await SchemaUpgrade.UpgradeAsync(db);
        if (added.Count > 0)
        {
            app.Logger.LogInformation("Added to the existing database: {Names}", string.Join(", ", added));
        }
    }
    catch (SchemaMismatchException ex)
    {
        app.Logger.LogCritical("The hub cannot start on this database: {Reason}", ex.Message);
        Console.Error.WriteLine($"The hub cannot start on this database: {ex.Message}");
        return 1;
    }
}

await app.Services.GetRequiredService<ApiKeyService>().EnsureSeedKeyAsync();
await app.Services.GetRequiredService<SnapshotStore>().LoadAsync();
await app.Services.GetRequiredService<GitHubStore>().LoadAsync();
await app.Services.GetRequiredService<ReleaseStore>().LoadAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

// Friendly not-found page for browsers. API and agent calls keep their plain status codes.
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/mcp"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseSameOriginGuard();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapDevDashApi();

// A backup, for a signed-in browser user (the fallback policy): only a file the backups folder has, by its exact name.
app.MapGet("/backups/{name}", (string name, BackupService backups) =>
    backups.OpenRead(name) is { } stream
        ? Results.File(stream, "application/zip", name)
        : Results.NotFound());
app.MapDevDashMcp();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
return 0;

public partial class Program;
