using MatDock.Core;
using MatDock.Core.Configuration;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Web.Api;
using MatDock.Web.Mcp;
using MatDock.Web.Infrastructure;
using MatDock.Web.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Configuration / options
// ---------------------------------------------------------------------------
builder.Services.Configure<MatDockOptions>(builder.Configuration.GetSection(MatDockOptions.SectionName));

// Resolve the data directory before the container is built (needed for keys + SQLite path).
// In Docker the compose/Dockerfile sets MatDock__DataPath=/data explicitly; the standalone EXE and
// local runs fall back to an App_Data folder next to the application.
var configuredDataPath = builder.Configuration[$"{MatDockOptions.SectionName}:DataPath"];
var dataPath = !string.IsNullOrWhiteSpace(configuredDataPath)
    ? configuredDataPath
    : Path.Combine(builder.Environment.ContentRootPath, "App_Data");

var appPaths = new AppPaths(dataPath);
appPaths.EnsureCreated();
// The cookies carry the id of this installation, so two MatDocks on one host (cookies ignore the port) keep their own sign-in.
var instanceId = appPaths.InstanceId();
// A restore of MatDock itself that was prepared before the last stop takes its place now, before anything opens the database or reads the keys.
var restored = MatDock.Core.Backups.SelfBackupRestore.ApplyPending(appPaths);
builder.Services.AddSingleton(appPaths);
builder.Services.PostConfigure<MatDockOptions>(options => options.DataPath = dataPath);

var sessionLifetimeDays = builder.Configuration.GetValue($"{MatDockOptions.SectionName}:SessionLifetimeDays", 30);

// ---------------------------------------------------------------------------
// Infrastructure services
// ---------------------------------------------------------------------------

// Data Protection keys live on the mounted volume so cookies + encrypted secrets survive restarts.
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("MatDock")
    .PersistKeysToFileSystem(new DirectoryInfo(appPaths.KeysPath));

// Optional: the key ring itself encrypted with a certificate that lives outside the data volume (a Docker secret, for example), so a copy of the
// volume alone does not open the stored passwords. MatDock__KeyCertificate = path of a PFX, MatDock__KeyCertificatePassword = its password.
if (builder.Configuration["MatDock:KeyCertificate"] is { Length: > 0 } keyCertificatePath)
{
    var keyCertificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
        keyCertificatePath, builder.Configuration["MatDock:KeyCertificatePassword"]);
    dataProtection.ProtectKeysWithCertificate(keyCertificate).UnprotectKeysWithAnyCertificate(keyCertificate);
}

// The .env of the stacks is encrypted in the database and decrypted when read (StackSecretsInterceptor).
builder.Services.AddDbContext<MatDockDbContext>((sp, options) =>
    options.UseMatDockSqlite(appPaths.SqliteConnectionString)
        .AddInterceptors(MatDock.Core.Security.StackSecretsInterceptor.Shared));

builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<ICurrentUserAccessor, HttpCurrentUserAccessor>();
builder.Services.AddSingleton<MatDock.Web.Infrastructure.SetupState>();

// Honour X-Forwarded-* from a TLS-terminating reverse proxy so Request.IsHttps is correct and the
// auth cookie is marked Secure when the client connection is HTTPS.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Every sender, or only the proxies of MatDock__TrustedProxies.
    if (TrustedProxies.Apply(options, builder.Configuration[TrustedProxies.Setting]) is { } problem)
    {
        throw new InvalidOperationException(problem);
    }
});

builder.Services.AddMatDockCore();
builder.Services.AddScoped<MatDock.Web.Support.AppLaunchpadService>();
builder.Services.AddSingleton<MatDock.Web.Support.HostReadings>();
builder.Services.AddScoped<MatDock.Web.Support.StackHome>();
builder.Services.AddScoped<MatDock.Web.Api.UpdateOverview>();
builder.Services.AddScoped<MatDock.Web.Search.GlobalSearch>();
// MatDock as an MCP server (/mcp) for an AI client, with the keys of the API (a read key sees only the tools that change nothing).
builder.Services.AddMatDockMcp();
builder.Services.AddSingleton<MatDock.Web.Support.AppLogos>();
// The description of the machine API (/api/v1 only, not the platform endpoints or the pages).
builder.Services.AddOpenApi("v1", options =>
{
    options.ShouldInclude = description => description.RelativePath?.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase) == true;
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "MatDock API";
        document.Info.Version = MatDock.Web.Api.MatDockApi.ApiVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        document.Info.Description = "The engine API of MatDock. Every call needs a key: X-Api-Key or Authorization: Bearer (MatDock__Api__Key, or System → API keys; "
            + "a read key may only GET). ?environment= takes the id or the name of an environment; without it the local one.";
        return Task.CompletedTask;
    });
});
builder.Services.AddSingleton<MatDock.Web.Support.Toolkit>();
// Every timed task (backups, bundles, sync jobs, prune, reports) runs through the Schedules; webhooks start syncs directly.
builder.Services.AddHostedService<ScheduleRunnerService>();
builder.Services.AddHostedService<BackupRecoveryService>();
builder.Services.AddHostedService<EnvironmentHealthMonitor>();
builder.Services.AddHostedService<ContainerAlertMonitor>();
builder.Services.AddHostedService<UpdateAutomationService>();
builder.Services.AddHostedService<HostUpdateMonitor>();
builder.Services.AddHostedService<HostMetricsSampler>();
builder.Services.AddHostedService<SelfHandoverCompletion>();

// ---------------------------------------------------------------------------
// The Mat platform contract (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions
// (the package MatPlatform, a copy in MatPlatform/; DockPlatform describes MatDock and supplies the values), and the optional
// sign-in through MatIdentity (MATIDENTITY_*). The key of the platform endpoints is MAT_API_KEY; without it the engine key
// of /api/v1 (MatDock__Api__Key) is the key there too, so one key serves a caller that only knows the engine key.
// ---------------------------------------------------------------------------
var engineKey = builder.Configuration[$"{MatDockOptions.SectionName}:Api:Key"];
if (string.IsNullOrWhiteSpace(builder.Configuration[MatPlatformSettings.ApiKeyVariable]) && !string.IsNullOrWhiteSpace(engineKey))
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [MatPlatformSettings.ApiKeyVariable] = engineKey.Trim() });
}

// Mail through MatSMTP (MATSMTP_*, MatDesign docs/PLATFORM.md): set = every mail of MatDock goes through it and the server settings are fixed.
var matSmtp = MatSmtpSettings.From(builder.Configuration);
builder.Services.AddSingleton(matSmtp);
builder.Services.AddSingleton<MatDock.Core.Notifications.IMailRelaySource, MatSmtpRelaySource>();

var platform = builder.AddMatPlatform<DockPlatform>(o => DockPlatform.Describe(o, matSmtp));

// ---------------------------------------------------------------------------
// Authentication / authorization
// ---------------------------------------------------------------------------
builder.Services.AddAuthentication(AuthConstants.CookieScheme)
    .AddCookie(AuthConstants.CookieScheme, options =>
    {
        options.Cookie.Name = "matdock.auth." + instanceId;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.ExpireTimeSpan = TimeSpan.FromDays(Math.Max(1, sessionLifetimeDays));
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = SessionValidation.ValidateAsync;
    })
    // Sign-in through MatIdentity, only when MATIDENTITY_AUTHORITY is set (nothing changes without it).
    .AddMatIdentitySignIn<DockIdentityUsers>(platform, options =>
    {
        options.CookieScheme = AuthConstants.CookieScheme;
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
    });
// The form token and the one-time messages too: with the names of another MatDock on the same host its forms failed and its messages got lost.
builder.Services.AddAntiforgery(options => options.Cookie.Name = "matdock.af." + instanceId);
builder.Services.Configure<Microsoft.AspNetCore.Mvc.CookieTempDataProviderOptions>(options => options.Cookie.Name = "matdock.msg." + instanceId);

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole(nameof(UserRole.Admin)));
    // Backstop: any endpoint without an explicit policy (e.g. a future minimal-API map) still requires
    // an authenticated user. Razor Pages keep their AuthorizeFolder conventions; AllowAnonymous still wins.
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// ---------------------------------------------------------------------------
// Razor Pages (secure by default; open only the account pages)
// ---------------------------------------------------------------------------
builder.Services.AddRazorPages(options =>
{
    // Secure by default; open only the pages needed before/around login.
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Setup");
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Account/Logout");
    options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
    options.Conventions.AllowAnonymousToPage("/StatusCode");
    options.Conventions.AuthorizeFolder("/Users", "AdminOnly");
    options.Conventions.AuthorizeFolder("/Updates", "AdminOnly");
    options.Conventions.AuthorizePage("/Images/Load", "AdminOnly");
    options.Conventions.AuthorizePage("/Images/Pull", "AdminOnly");
    options.Conventions.AuthorizeFolder("/Settings", "AdminOnly");
    // The role "User" looks at everything and starts/stops/restarts containers; everything that reaches the hosts beyond
    // that is for admins. Environments hold the SSH secrets and decide which hosts MatDock drives (a Local environment is
    // the Docker socket of MatDock's own host); the list stays visible.
    options.Conventions.AuthorizePage("/Environments/Edit", "AdminOnly");
    options.Conventions.AuthorizePage("/Environments/Migrate", "AdminOnly");
    options.Conventions.AuthorizePage("/Environments/Cleanup", "AdminOnly");
    // A volume with driver options can bind any host path (type=none, o=bind, device=/) → admins only.
    options.Conventions.AuthorizePage("/Volumes/Create", "AdminOnly");
    // Backups hold the data of every volume and the .env of the stacks; restoring overwrites volumes and stacks.
    options.Conventions.AuthorizeFolder("/Backups", "AdminOnly");
    // The volume file explorer can read/write arbitrary files inside volumes → admins only.
    options.Conventions.AuthorizePage("/Volumes/Files", "AdminOnly");
    options.Conventions.AuthorizePage("/Volumes/FileEdit", "AdminOnly");
    // The same file browser for the file system of a container (docker exec), under its own address.
    options.Conventions.AddPageRoute("/Volumes/Files", "Containers/Files");
    options.Conventions.AddPageRoute("/Volumes/FileEdit", "Containers/FileEdit");
    // Prune permanently deletes unused volumes/networks → admins only.
    options.Conventions.AuthorizePage("/Volumes/Prune", "AdminOnly");
    options.Conventions.AuthorizePage("/Networks/Prune", "AdminOnly");
    options.Conventions.AuthorizePage("/Networks/Create", "AdminOnly");
    options.Conventions.AuthorizePage("/Networks/Connect", "AdminOnly");
    // A one-off container can mount host paths (/:/host) → admins only.
    options.Conventions.AuthorizePage("/Containers/Create", "AdminOnly");
    // Name and limits of a container, and how many of them a service has: the actions behind them were always for admins.
    options.Conventions.AuthorizePage("/Containers/Edit", "AdminOnly");
    options.Conventions.AuthorizePage("/Containers/Scale", "AdminOnly");
    // Managed stacks deploy arbitrary compose (= arbitrary containers/binds) → admins only.
    options.Conventions.AuthorizeFolder("/Stacks", "AdminOnly");
    // App templates feed the stack editor (same power) → admins only.
    options.Conventions.AuthorizeFolder("/Apps", "AdminOnly");
    // Git credentials hold secrets and drive stack clones → admins only.
    options.Conventions.AuthorizeFolder("/GitCredentials", "AdminOnly");
    options.Conventions.AuthorizeFolder("/GitRepos", "AdminOnly");
    // Reverse-proxy route management + connection config → admins only.
    options.Conventions.AuthorizeFolder("/Proxy", "AdminOnly");
    // Registry browser (credentials + private image catalog) → admins only.
    options.Conventions.AuthorizeFolder("/Registry", "AdminOnly");
    // Scheduled tasks run prune/notification actions → admins only.
    options.Conventions.AuthorizeFolder("/Schedules", "AdminOnly");
    // The web terminal is an interactive shell to the host/containers → admins only.
    options.Conventions.AuthorizeFolder("/Terminal", "AdminOnly");
})
    // Every action of a user on a page goes into the activity log (Administration → Activity).
    .AddMvcOptions(o =>
    {
        // A viewer looks and changes nothing (every POST of a page is refused, the own account aside).
        o.Filters.Add<ViewerReadOnlyFilter>();
        o.Filters.Add<ActivityPageFilter>();
        // A list shown for one environment (?EnvId=) stays with it after an action.
        o.Filters.Add<MatDock.Web.Controls.EnvViewFilter>();
        o.Filters.Add<MatDock.Web.Controls.ListReturnFilter>();
    });

var app = builder.Build();
// The toolkit is read once at start: AppView needs the icon names before the first layout asks for the sprite.
app.Services.GetRequiredService<MatDock.Web.Support.Toolkit>();
if (restored is not null)
{
    app.Logger.LogWarning("{Message}", restored);
}

// ---------------------------------------------------------------------------
// HTTP pipeline
// ---------------------------------------------------------------------------
app.UseForwardedHeaders();
// No framing, no sniffing, only MatDock's own scripts and connections (static files too, so it comes first).
app.UseMiddleware<SecurityHeadersMiddleware>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // Only on answers over HTTPS (behind a TLS proxy through the forwarded headers): a plain HTTP installation in a LAN is not affected.
    app.UseHsts();
}

// Ensure the web-app manifest is served with the correct MIME type (some hosts omit it).
var staticContentTypes = new FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticContentTypes,
    OnPrepareResponse = ctx =>
    {
        // The service worker and manifest must always be revalidated so the browser
        // detects a new version and updates the installed app on its own — never let a
        // proxy or the HTTP cache pin an old copy.
        var name = ctx.File.Name;
        if (name.Equals("sw.js", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
    },
});
app.UseWebSockets(new WebSocketOptions
{
    // Detect dead/half-open terminal clients: ping periodically and abort the socket if no pong
    // arrives within the timeout, so the pump loops end and the SSH session is released.
    KeepAliveInterval = TimeSpan.FromSeconds(30),
    KeepAliveTimeout = TimeSpan.FromSeconds(30),
});
// An address without a page shows a page of the app, with the status it has. Only what a person opened in the browser: the APIs, sockets, webhooks,
// files and the requests of the scripts keep their bare answers.
app.UseWhen(MatDock.Web.Infrastructure.PageRequests.IsPage, pages =>
{
    pages.UseStatusCodePagesWithReExecute("/StatusCode/{0}");
    pages.Use((context, next) =>
    {
        if (context.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodeReExecuteFeature>() is not null)
        {
            // A refused form was dealt with already: only the page is to be shown, not posted to.
            context.Request.Method = HttpMethods.Get;
        }

        return next(context);
    });
});
app.UseRouting();
// Whatever is not a read may have changed a host: the lists that are kept for a moment are read anew afterwards (HostChanges). The sign-in of an app
// changes no host (and polls every five seconds); its Docker tunnel notes the change itself when it ends.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    finally
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsOptions(context.Request.Method)
            && !MatDock.Web.Api.DeviceApi.Covers(context.Request.Path.Value ?? string.Empty))
        {
            MatDock.Core.Execution.HostChanges.Note();
        }
    }
});
// The times on a page are those of the user's clock: the browser names its time zone in a cookie (matdock.js, UserClock).
app.Use((context, next) =>
{
    MatDock.Web.Support.UserClock.Use(context.Request.Cookies[MatDock.Web.Support.UserClock.CookieName]);
    return next(context);
});
// The rate limit of the anonymous platform endpoints /api and /api/health.
app.UseRateLimiter();
app.UseAuthentication();
// First-run: redirect everything to the setup wizard until an administrator exists.
app.UseMiddleware<SetupGuardMiddleware>();
app.UseMiddleware<PasswordChangeGuardMiddleware>();
app.UseAuthorization();
// The changing calls of /api/v1, /api/configure and /api/actions go into the activity log too.
app.UseApiActivity();
app.MapRazorPages();

// Interactive terminal (WebSocket ⇄ SSH PTY). Admin-only; the handler validates env + container id.
app.MapGet("/terminal/ws", MatDock.Web.Terminal.TerminalEndpoint.HandleAsync).RequireAuthorization("AdminOnly");

// Prometheus: the last readings of the hosts and containers, with an API key (X-Api-Key or bearer); anonymous at the cookie level.
app.MapGet("/metrics", MatDock.Web.Api.MetricsEndpoint.HandleAsync).AllowAnonymous();

// The suggestions of the search in the header bar (MatUi search field). Any signed-in user; each sees the environments it may see.
app.MapGet("/api/search", MatDock.Web.Search.SearchEndpoint.HandleAsync).RequireAuthorization();

// The output of a running operation for the console of a page (a deploy). Any signed-in user; the id is known only to the page that started it.
app.MapGet(MatDock.Web.Support.OperationConsoleEndpoint.Path + "/{id}", MatDock.Web.Support.OperationConsoleEndpoint.Handle).RequireAuthorization();
app.MapGet(MatDock.Web.Support.CronPreviewEndpoint.Path, MatDock.Web.Support.CronPreviewEndpoint.Handle).RequireAuthorization();
MatDock.Web.Support.PushEndpoints.MapPushEndpoints(app);

// Live container logs (one-directional WebSocket, docker logs -f). Any authenticated user, like the Logs page.
app.MapGet("/logs/ws", MatDock.Web.Logs.LogsEndpoint.HandleAsync).RequireAuthorization();

// Incoming Git webhook that triggers a sync job. Anonymous by design — the per-job URL token is the
// secret (AllowAnonymous is required to escape the fallback "authenticated user" policy).
app.MapPost("/webhooks/sync/{token}", MatDock.Web.Sync.WebhookSyncEndpoint.HandleAsync).AllowAnonymous();

// The redeploy webhook of a stack (a CI after a push): anonymous, the token in the path is the secret; rate limited like the other anonymous endpoints.
app.MapPost("/webhooks/stacks/{token}", MatDock.Web.Sync.WebhookStackEndpoint.HandleAsync).AllowAnonymous().RequireRateLimiting(MatPlatform.MatPlatformEndpoints.AnonymousRateLimit);

// Machine-to-machine REST API (/api/v1, used by Mattiverse). Anonymous at the cookie level — the X-Api-Key header
// (MatDock__Api__Key) is the guard; without a configured key every call answers 503.
app.MapMatDockApi();
app.MapBridgeApi();
// The API of an app a person signs in from in the browser (ThixDock): /api/v1/device, only with the key of a device (and the sign-in without one).
app.MapDeviceApi();
// The MCP server: every request needs a key (Authorization: Bearer or X-Api-Key), checked before the endpoint.
app.MapMatDockMcp();
// What /api/v1 offers, for a client generator or a person: open, it holds no data.
app.MapOpenApi("/api/v1/openapi.json").AllowAnonymous();

// The platform contract next to it: /api (definition) and /api/health anonymous and rate limited, /api/state, /api/configure and
// /api/actions with X-Api-Key (MAT_API_KEY, else MatDock__Api__Key) or a bearer token of MatIdentity. Never under /api/v1.
app.MapMatPlatform();

// ---------------------------------------------------------------------------
// Database migration + first-run seed
// ---------------------------------------------------------------------------
await DbBootstrapper.InitializeAsync(app.Services, app.Logger);

// A backup that a stopped MatDock left behind does not run any more; what it left open is settled by BackupRecoveryService.
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<MatDock.Core.Backups.BackupRecovery>().CloseInterruptedAsync();
}

// One-time (idempotent) unification: mirror existing backup schedules and sync-job cron into the
// generic Schedules so a single runner drives their timing. Originals are kept (reversible).
using (var scope = app.Services.CreateScope())
{
    try
    {
        await scope.ServiceProvider.GetRequiredService<MatDock.Core.Schedules.ScheduleUnificationMigrator>().MigrateAsync();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Schedule unification migration failed.");
    }
}

// Headless installs (Mattiverse): make sure the host's Docker socket is available as the "local" environment.
if (app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MatDockOptions>>().Value.Environments.EnsureLocal)
{
    using var scope = app.Services.CreateScope();
    try
    {
        var (ok, message, env, created) = await scope.ServiceProvider
            .GetRequiredService<MatDock.Core.Environments.EnvironmentService>().EnsureLocalAsync();
        if (ok)
        {
            app.Logger.LogInformation("EnsureLocal: {Message} ({Name}, id {Id}, created {Created}).", message, env?.Name, env?.Id, created);
        }
        else
        {
            app.Logger.LogWarning("EnsureLocal: {Message}", message);
        }
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "EnsureLocal failed.");
    }
}

app.Run();
