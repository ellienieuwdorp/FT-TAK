using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Diagnostics;
using FrostTak.Api;
using FrostTak.Api.Import;
using FrostTak.Api.Ots;
using FrostTak.Api.Plugins;
using FrostTak.Api.TypedCot;
using FrostTak.Api.HostedServices;
using FrostTak.Api.Hubs;
using FrostTak.Api.Realtime;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Application.Presence;
using FrostTak.Domain.Cot;
using FrostTak.Domain.Presence;
using FrostTak.Infrastructure;
using FrostTak.Infrastructure.Messaging;
using FrostTak.Infrastructure.Persistence;
using FrostTak.Infrastructure.Pki;
using FrostTak.Infrastructure.TakProto;

var builder = WebApplication.CreateBuilder(args);

// Capture every log event into a bounded in-memory ring buffer for the admin
// Logs page (live tail via GET /api/logs). Registered first so startup logging
// is captured too.
var logSink = new InMemoryLogSink();
builder.Logging.AddProvider(new InMemoryLogSinkProvider(logSink));
builder.Services.AddSingleton(logSink);

// Config layering: appsettings < environment < {DataDir}/settings.json, so
// UI-saved settings win over compose defaults (same pattern as FT-ESS).
var dataDir = builder.Configuration["FtTak:DataDir"] ?? "data";
Directory.CreateDirectory(dataDir);
var settingsPath = Path.GetFullPath(Path.Combine(dataDir, "settings.json"));
builder.Configuration.AddJsonFile(settingsPath, optional: true, reloadOnChange: false);

var options = builder.Configuration.GetSection(FtTakOptions.SectionName).Get<FtTakOptions>()
              ?? new FtTakOptions();
options.DataDir = dataDir;
builder.Services.AddSingleton(options);

// Certificate authority (created up front so Kestrel can serve the enrollment
// endpoints over HTTPS with the server cert). TAK clients enroll on :8446.
var certAuthority = new DevCertificateAuthority(dataDir);
certAuthority.EnsureCreated();
// iTAK (unlike ATAK) rejects the TLS handshake unless the address it dialed is
// present in the server cert's SAN. Make sure the configured public hostname/IP
// is covered, re-minting the server cert from the existing CA when it isn't —
// the CA, and every already-enrolled device, is left intact.
certAuthority.EnsureServerCertCovers(CaSettings.Default, [options.BaseHostname]);
builder.Services.AddSingleton(certAuthority);

// Video stream registry: ONE repository instance shared by the endpoints and
// the CoT projection — JsonFileRepository's write lock is per-instance, so two
// instances over the same file would race whole-file rewrites and lose updates.
builder.Services.AddSingleton(new FrostTak.Infrastructure.Persistence.JsonFileRepository<FrostTak.Domain.Video.VideoStream>(
    Path.Combine(dataDir, "videos", "streams.json")));

// CoT gateway fleet: global settings (auto-update toggle) persisted as one JSON
// row, plus the GitHub release resolver that drives the daemon self-update flow.
builder.Services.AddSingleton(new FrostTak.Infrastructure.Persistence.JsonFileRepository<FrostTak.Domain.Gateways.GatewaySettings>(
    Path.Combine(dataDir, "gateways", "settings.json")));
builder.Services.AddSingleton<FrostTak.Api.GatewayReleaseService>();

// Optional publicly trusted HTTPS cert (e.g. Let's Encrypt): when configured,
// ONLY the certificate-enrollment endpoint (:8446) presents it, so a device
// can enroll without importing a truststore first. Every other TLS surface
// (secure Marti API :8443, CoT stream :8089) keeps the self-signed FT-TAK CA
// cert that the enrollment bundle installs. Client certs are always minted
// and verified by the dev CA.
var publicCert = FrostTak.Api.Security.PublicServerCertificate.Load(options.PublicCert, Console.Error.WriteLine);
builder.Services.AddSingleton(publicCert);

// App-level port firewall (per-port enable + IP allowlists), edited live from
// Admin → Network. Raw listeners consult it at accept; Kestrel's TAK ports are
// gated by middleware below. The web/API HTTP port is never gated.
var networkPolicy = new FrostTak.Api.Security.NetworkPolicy(options);
builder.Services.AddSingleton(networkPolicy);

// Built-in ACME (Let's Encrypt) issuance + renewal for the public cert.
builder.Services.AddSingleton<FrostTak.Api.Security.AcmeService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FrostTak.Api.Security.AcmeService>());

// Direct HTTPS web access binds only when its port is actually free — a
// fronting proxy (nginx on 443) or a bare-metal privilege limit must degrade
// to a logged warning, never a crash loop.
static bool CanBind(int port)
{
    try
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
        probe.Start();
        probe.Stop();
        return true;
    }
    catch (System.Net.Sockets.SocketException)
    {
        return false;
    }
}

var webHttps = options.PublicCert.WebAccess && CanBind(options.PublicCert.WebHttpsPort);
if (options.PublicCert.WebAccess && !webHttps)
{
    Console.Error.WriteLine(
        $"Direct HTTPS web access skipped: port {options.PublicCert.WebHttpsPort} is unavailable (a proxy may already own it).");
}

if (options.Enrollment.Enabled || webHttps)
{
    // Configuring Kestrel endpoints in code overrides ASPNETCORE_URLS, so the
    // plain-HTTP port must be re-added explicitly alongside the HTTPS ports.
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.ListenAnyIP(options.HttpPort);

        // Advertise the FT-TAK CA as an acceptable client-cert issuer in the
        // TLS CertificateRequest. Android only offers a client certificate
        // whose issuer matches the server's advertised CA list — with the
        // default EMPTY list, ATAK's HTTP client aborted the :8443 handshake
        // without ever sending a request (channel-selector toggles silently
        // vanished), while the raw CoT socket (ATAK's own key manager, always
        // offers the cert) kept working. sendTrustInHandshake is unsupported
        // on macOS; dev runs there keep the empty list (prod container=Linux).
        System.Net.Security.SslCertificateTrust? clientCaTrust = null;
        if (!OperatingSystem.IsMacOS())
        {
            clientCaTrust = System.Net.Security.SslCertificateTrust.CreateForX509Collection(
                new System.Security.Cryptography.X509Certificates.X509Certificate2Collection(certAuthority.CaCertificate),
                sendTrustInHandshake: true);
        }

        // Serve the full chain (leaf + CA): strict TAK clients report a bare
        // leaf as a trust-store validation failure. Each HTTPS listener picks
        // its own cert source: "public" (the LE/uploaded cert when loaded,
        // falling back to the CA) or "selfsigned" (always the FT-TAK CA).
        void Https(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions lo, bool usePublic, bool allowClientCert = false) => lo.UseHttps(h =>
        {
            var leaf = (usePublic ? publicCert.Certificate : null) ?? certAuthority.ServerCertificate;
            var chain = (usePublic ? publicCert.Chain : null) ?? certAuthority.ServerChain;
            h.ServerCertificate = leaf;
            h.ServerCertificateChain = chain;
            if (allowClientCert)
            {
                // REQUEST (never require) a client certificate: enrolling
                // clients have none yet and still connect, but an enrolled TAK
                // client that calls API routes (e.g. the channel selector) on
                // this port presents its cert, so identity-scoped Marti
                // endpoints can resolve the caller instead of no-op'ing.
                h.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.AllowCertificate;
                h.ClientCertificateValidation = (_, _, _) => true; // our CA's certs; revocation enforced in middleware
                if (clientCaTrust is not null)
                {
                    h.OnAuthenticate = (_, ssl) => ssl.ServerCertificateContext =
                        System.Net.Security.SslStreamCertificateContext.Create(leaf, chain, offline: true, trust: clientCaTrust);
                }
            }
        });

        var enrollPublic = !string.Equals(options.Enrollment.CertSource, "selfsigned", StringComparison.OrdinalIgnoreCase);
        var webPublic = !string.Equals(options.PublicCert.WebCertSource, "selfsigned", StringComparison.OrdinalIgnoreCase);

        // The secure Marti API (:8443) is mTLS — an enrolled TAK client presents
        // its certificate as identity. Enrollment (:8446) stays cert-less: the
        // client has no certificate yet, it authenticates with Basic to obtain
        // one. A revoked client cert is rejected downstream (middleware below).
        void HttpsMtls(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions lo) => lo.UseHttps(h =>
        {
            // Always the dev CA cert — enrolled devices validate against the
            // truststore from their enrollment bundle, never the public cert.
            h.ServerCertificate = certAuthority.ServerCertificate;
            h.ServerCertificateChain = certAuthority.ServerChain;
            h.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.AllowCertificate;
            h.ClientCertificateValidation = (_, _, _) => true; // accept our CA's certs; revocation enforced in middleware
            if (clientCaTrust is not null)
            {
                h.OnAuthenticate = (_, ssl) => ssl.ServerCertificateContext =
                    System.Net.Security.SslStreamCertificateContext.Create(
                        certAuthority.ServerCertificate, certAuthority.ServerChain, offline: true, trust: clientCaTrust);
            }
        });

        if (options.Enrollment.Enabled)
        {
            kestrel.ListenAnyIP(options.Enrollment.EnrollPort, lo => Https(lo, enrollPublic, allowClientCert: true));
            kestrel.ListenAnyIP(options.Enrollment.SecureApiPort, HttpsMtls);
        }

        // Direct HTTPS web access (:443 by default) with the same cert as
        // enrollment — a standalone server needs no fronting proxy for a
        // clean https://host/ URL once ACME or a custom cert is in place.
        if (webHttps)
        {
            kestrel.ListenAnyIP(options.PublicCert.WebHttpsPort, lo => Https(lo, webPublic));
        }
    });
}

// Database: sqlite for zero-dependency runs, postgres in the compose stack.
if (string.Equals(options.Database.Provider, "postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDbContextFactory<TakDbContext>(o => o.UseNpgsql(options.Database.ConnectionString));
}
else
{
    var dbPath = Path.Combine(dataDir, "fttak.db");
    builder.Services.AddDbContextFactory<TakDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));
}

// --- infrastructure ports ---
builder.Services.AddSingleton<ISystemClock, SystemClock>();
builder.Services.AddSingleton<ICotStore, EfCotStore>();
builder.Services.AddSingleton<IPresenceStore, EfPresenceStore>();
builder.Services.AddSingleton<IEudBindingRecorder, EfEudBindingRecorder>();
builder.Services.AddSingleton<ICotBroker, InProcessCotBroker>();
builder.Services.AddSingleton<ITakProtocolCodec, TakProtocolCodec>();
builder.Services.AddSingleton<IAuthVerifier, FrostTak.Infrastructure.Identity.UserPasswordVerifier>();

// --- CQRS handlers (read/write sides wired explicitly, no mediator) ---
builder.Services.AddSingleton<FrostTak.Application.Cot.CotIngestFilters>();
// Focus-area egress state: written by the focus-area plugin, read by the TAK
// fan-out (CotStreamConnection) to keep out-of-area events off ATAK clients.
builder.Services.AddSingleton<FrostTak.Application.Cot.FocusAreaState>();
builder.Services.AddSingleton<ICommandHandler<IngestCotCommand, IngestResult>, IngestCotCommandHandler>();
builder.Services.AddSingleton<IQueryHandler<GetRecentCotQuery, IReadOnlyList<CotEvent>>, GetRecentCotQueryHandler>();
builder.Services.AddSingleton<IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Eud>>, GetOnlineEudsQueryHandler>();

// --- admin contexts (missions, federations, data packages, groups/roles, plugins) ---
builder.Services.AddSingleton(typeof(IAdminStore<>), typeof(EfAdminStore<>));
builder.Services.AddSingleton<FrostTak.Api.Transports.IConnectionRegistry, FrostTak.Api.Transports.ConnectionRegistry>();
builder.Services.AddSingleton<MissionDataService>();
builder.Services.AddSingleton<MissionFeedService>();
builder.Services.AddSingleton<FrostTak.Api.Security.IMissionRouting, FrostTak.Api.Security.MissionRoutingService>();
builder.Services.AddSingleton<FrostTak.Api.Security.IChannelRouting, FrostTak.Api.Security.ChannelRoutingService>();
builder.Services.AddSingleton<FrostTak.Api.Security.GatewayAccess>();
builder.Services.AddSingleton<FrostTak.Api.Security.MeshtasticNodeLearner>();
builder.Services.AddSingleton<FrostTak.Api.GatewayRelayEchoCache>();
builder.Services.AddSingleton<FrostTak.Api.Security.ICertificateRevocationService, FrostTak.Api.Security.CertificateRevocationService>();
builder.Services.AddSingleton<FrostTak.Api.Security.IEudOwnership, FrostTak.Api.Security.EudOwnershipService>();

// --- plugins: built-in defaults (removable) + uploaded .zip bundles ---
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.AisPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.AdsbPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.ClaudeAssistantPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.WatchlistPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.NotificationBridgePlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.ChatBridgePlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.SitrepPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.FocusAreaPlugin>();
builder.Services.AddSingleton<FrostTak.Plugins.Sdk.IFtPlugin, FrostTak.Plugins.BuiltIn.ExamplePlugin>();
builder.Services.AddSingleton<FrostTak.Api.Plugins.PluginEndpointRegistry>();
builder.Services.AddSingleton<FrostTak.Api.Plugins.PluginHost>();
builder.Services.AddHostedService<FrostTak.Api.Plugins.PluginHostService>();

// --- realtime + ingestion transports ---
builder.Services.AddSignalR();
// Web-session channel scoping: hub connections register their RBAC-visible
// channel set here; the broadcaster targets frames at matching sessions only.
builder.Services.AddSingleton<FrostTak.Api.Realtime.WebCotSubscribers>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeCotJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeExpiredTokensJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeStaleEudsJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.AcmeRenewalJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeAuditLogJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeServerLogsJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.IScheduledJobRunner, FrostTak.Api.HostedServices.PurgeTempFilesJobRunner>();
builder.Services.AddSingleton<FrostTak.Api.HostedServices.JobRegistry>();
builder.Services.AddHostedService<FrostTak.Api.HostedServices.JobSchedulerService>();
builder.Services.AddHostedService<TakTcpListenerService>();
builder.Services.AddHostedService<TakTlsListenerService>();
builder.Services.AddHostedService<CotSignalRBroadcaster>();
builder.Services.AddHostedService<MissionTrackerService>();
builder.Services.AddHostedService<FrostTak.Api.HostedServices.GatewayPresenceService>();
builder.Services.AddHostedService<FrostTak.Api.HostedServices.GatewayChatRelayService>();
builder.Services.AddSingleton<FrostTak.Api.MediaMtxClient>();
builder.Services.AddHostedService<FrostTak.Api.MediaMtxSyncService>();
builder.Services.AddSingleton<FrostTak.Api.TypedCot.TypedCotProjectionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FrostTak.Api.TypedCot.TypedCotProjectionService>());
builder.Services.AddSingleton<RetentionService>();
builder.Services.AddSingleton<OfflineMapService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OfflineMapService>());
builder.Services.AddSingleton<ElevationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ElevationService>());
builder.Services.AddSingleton<FrostTak.Api.Security.TileTokenService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetentionService>());

// --- events + audit + geofencing ---
builder.Services.AddSingleton<FrostTak.Api.Events.EventLog>();
builder.Services.AddSingleton<FrostTak.Api.Events.AuditLog>();
builder.Services.AddSingleton<FrostTak.Api.Geofencing.GeofenceEvaluatorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FrostTak.Api.Geofencing.GeofenceEvaluatorService>());
builder.Services.AddSingleton<FrostTak.Api.Events.ServerEventProjector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FrostTak.Api.Events.ServerEventProjector>());

builder.Services.AddCors(o => o.AddPolicy("dev", p =>
    p.WithOrigins("http://localhost:5173").AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

// Credential-stuffing / brute-force throttle on the auth surfaces: a per-client
// fixed window over the password-verifying endpoints. PBKDF2 (100k) already
// makes each guess costly; this caps the rate regardless. Keyed on the real
// client IP (X-Forwarded-For leftmost when present, since nginx fronts us),
// falling back to the socket address. Non-auth paths get no limiter.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var path = ctx.Request.Path.Value ?? "";
        var isAuthPath =
            path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/login", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/oauth/token", StringComparison.OrdinalIgnoreCase);
        if (!isAuthPath)
        {
            return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("open");
        }

        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        var client = (string.IsNullOrEmpty(fwd) ? null : fwd.Split(',')[0].Trim())
            ?? ctx.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";
        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            "auth:" + client,
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 15,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
    });
});

// Multipart uploads carry real weight here (data packages, plugin bundles,
// offline-map MBTiles) — the default 128 MB form cap is far too small.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
    o.MultipartBodyLengthLimit = 4L * 1024 * 1024 * 1024);

// --- interactive API docs: Swagger UI at /api/docs, spec at /api/openapi/v1.json
// (under /api so the web container's nginx proxies both; the auth middleware
// allowlists the two prefixes) ---
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "FT-TAK API",
        Version = "v1",
        Description = "The FT-TAK REST API. Authenticate with an API key "
            + "(X-API-Key header or Authorization: Bearer ftk_…, created under "
            + "Admin → API Keys) or a session bearer token from /api/auth/login. "
            + "The OTS-compatible surface also accepts the Authentication-Token header.",
    });

    // Group operations by the first path segment after /api (oauth/Marti/etc.
    // group by their own first segment).
    c.TagActionsBy(api =>
    {
        var segments = (api.RelativePath ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        var tag = segments.Length > 1 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            ? segments[1]
            : segments.FirstOrDefault() ?? "root";
        return [tag.ToLowerInvariant()];
    });
    c.DocInclusionPredicate((_, _) => true);

    // Compat aliases can map one handler shape onto two routes; keep the first.
    c.ResolveConflictingActions(descriptions => descriptions.First());

    c.AddSecurityDefinition("ApiKey", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Name = "X-API-Key",
        Description = "An API key (ftk_…) created via POST /api/apikeys",
    });
    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        Description = "A session token from /api/auth/login, or an API key",
    });
    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Reference = new Microsoft.OpenApi.Models.OpenApiReference
            {
                Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                Id = "ApiKey",
            },
        }] = [],
        [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Reference = new Microsoft.OpenApi.Models.OpenApiReference
            {
                Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                Id = "Bearer",
            },
        }] = [],
    });
});

var app = builder.Build();

await TakDbContext.EnsureCreatedAsync(app.Services.GetRequiredService<IDbContextFactory<TakDbContext>>());

// EnsureCreatedAsync's additive replay swallows DDL errors best-effort, so a
// genuinely missing table/column would otherwise stay invisible until the first
// request touching it fails with an empty 500. Audit once at boot and log the
// exact mapped objects that are still absent.
try
{
    var missing = await TakDbContext.FindMissingSchemaAsync(
        app.Services.GetRequiredService<IDbContextFactory<TakDbContext>>());
    if (missing.Count > 0)
    {
        app.Logger.LogError(
            "Database schema is missing {Count} mapped object(s): {Objects}. Requests touching them will fail; recreate the database or repair the bootstrap.",
            missing.Count, string.Join(", ", missing));
    }
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Post-bootstrap schema audit failed");
}

// Seeding must never take the server down. EnsureCreated does not add tables to
// an already-created database, so a persisted dev volume from before a new
// context was added can be missing tables — log and continue rather than crash
// (wipe the volume / db to pick up the new schema).
try
{
    await SeedDefaultsAsync(app.Services);
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Default seeding skipped (schema may be stale — recreate the database)");
}

// Load the tile-access token into memory so the per-request tile gate never hits
// the database. Kept OUT of the seeding try above: a seeding hiccup must not skip
// this and silently leave locked tiles open (fail-open). Its own guard logs but
// still never crashes boot.
try
{
    await app.Services.GetRequiredService<FrostTak.Api.Security.TileTokenService>().InitAsync();
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not load the tile-access token at startup");
}

// Prime the revoked-certificate set so the TLS handshake rejects revoked clients
// from the first connection after a restart.
try
{
    await app.Services.GetRequiredService<FrostTak.Api.Security.ICertificateRevocationService>().RefreshAsync();
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not load revoked-certificate set at startup");
}

// Prime mission membership so <dest mission> routing works from the first event.
try
{
    await app.Services.GetRequiredService<FrostTak.Api.Security.IMissionRouting>().RefreshAsync();
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not load mission subscriptions at startup");
}

// Prime channel subscriptions so TAK channel routing is enforced from boot.
try
{
    await app.Services.GetRequiredService<FrostTak.Api.Security.IChannelRouting>().RefreshAsync();
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not load channel subscriptions at startup");
}

// Never answer with an empty 500: machine clients (the gateway daemon,
// integrations) need a body, and the server log needs the stack. Development
// still shows the detailed developer exception page WebApplication installs
// automatically ahead of this boundary.
app.UseExceptionHandler(error => error.Run(async ctx =>
{
    var feature = ctx.Features.Get<IExceptionHandlerFeature>();
    var traceId = System.Diagnostics.Activity.Current?.Id ?? ctx.TraceIdentifier;
    app.Logger.LogError(feature?.Error,
        "Unhandled {Method} {Path} failed (trace {TraceId})",
        ctx.Request.Method, ctx.Request.Path, traceId);
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsJsonAsync(new { error = "internal server error", traceId });
}));

app.UseCors("dev");
app.UseRateLimiter();

// Request logging for the TAK (Marti/device-profile/enrollment) surfaces. The
// mTLS Kestrel ports (:8443, :8089) sit in front of no proxy, so without this
// their traffic is invisible — which is exactly what stalled the device-profile
// diagnosis. Logs method, the LOCAL port (so :8443 vs :8080-behind-nginx is
// clear), the client-cert CN when present, and the status, into the admin Logs.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    var isTak = path.StartsWith("/Marti", StringComparison.OrdinalIgnoreCase)
        || path.Contains("profile", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/oauth", StringComparison.OrdinalIgnoreCase);
    if (!isTak)
    {
        await next();
        return;
    }

    var cn = ctx.Connection.ClientCertificate?.GetNameInfo(
        System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
    await next();
    app.Logger.LogInformation("TAK {Method} :{Port}{Path}{Query} -> {Status} (cn={Cn}, ip={Ip})",
        ctx.Request.Method, ctx.Connection.LocalPort, path, ctx.Request.QueryString.Value,
        ctx.Response.StatusCode, cn ?? "-", ctx.Connection.RemoteIpAddress?.ToString() ?? "-");
});

// Port firewall for the Kestrel-bound TAK ports (:8443 Marti, :8446 enrollment):
// a disabled port or a source outside the allowlists is dropped without a
// response, like a firewall. The web/API HTTP port is deliberately not gated
// so the admin console can always reach /api/network to undo a mistake.
app.Use(async (ctx, next) =>
{
    var localPort = ctx.Connection.LocalPort;

    // Direct TAK ports (Marti :8443, enrollment :8446) — un-proxied, so the socket
    // peer IS the client; gate by the global + per-port allowlists.
    string? portKey = localPort == options.Enrollment.SecureApiPort
        ? FrostTak.Api.Security.NetworkPolicy.Marti
        : localPort == options.Enrollment.EnrollPort
            ? FrostTak.Api.Security.NetworkPolicy.Enrollment
            : null;

    if (portKey is not null && !networkPolicy.Allows(portKey, ctx.Connection.RemoteIpAddress))
    {
        ctx.Abort();
        return;
    }

    // Web console firewall — the APP-LEVEL stand-in for an OS firewall on the
    // human-facing console: the nginx-fronted HTTP port (:8080) and the optional
    // direct-HTTPS listener (:443). Gates the console's OWN traffic (/api, /hub)
    // by the REAL client IP (ClientIp resolves X-Forwarded-For when proxied, the
    // socket peer when direct). Deliberately NEVER gated, so an allowlist can't
    // break the rest of the stack:
    //   - TAK enrollment (/Marti — not under /api);
    //   - device-facing public endpoints (truststore, ATAK descriptors/tiles,
    //     basemaps, data packages, gateway installer, MediaMTX hooks);
    //   - API-key machine clients (field gateways, integrations) — they
    //     self-authenticate and connect from arbitrary/dynamic IPs; the browser
    //     console only ever uses a session bearer, never an API key.
    // Loopback always passes (AllowsWeb), and FtTak__Network__WebFirewallBypass=true
    // (env/CLI only) disables it so a bad list is recoverable from the host.
    if (!options.Network.WebFirewallBypass)
    {
        var webKey = localPort == options.HttpPort
            ? FrostTak.Api.Security.NetworkPolicy.WebHttp
            : webHttps && localPort == options.PublicCert.WebHttpsPort
                ? FrostTak.Api.Security.NetworkPolicy.WebHttps
                : null;

        if (webKey is not null
            && (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                || ctx.Request.Path.StartsWithSegments("/hub", StringComparison.OrdinalIgnoreCase))
            && !FrostTak.Api.AuthMiddleware.IsDeviceFacingPublic(ctx.Request.Path.Value ?? ""))
        {
            // Exempt VALIDATED API-key machine clients (field gateways, integrations):
            // they self-authenticate and connect from arbitrary/dynamic IPs. The key
            // must RESOLVE to a real principal — a forged ftk_-shaped header must NOT
            // skip the gate, or the allowlist is trivially nullified (send junk key +
            // a session bearer). The resolve only runs for the rare request that both
            // targets a gated console path AND carries an ftk_-shaped credential.
            var presentedKey = FrostTak.Api.ApiKeyAuth.Extract(ctx);
            var machineClient = presentedKey is not null
                && await FrostTak.Api.ApiKeyAuth.ResolveAsync(ctx.RequestServices, presentedKey, ctx.RequestAborted) is not null;

            if (!machineClient)
            {
                var client = FrostTak.Api.Security.ClientIp.ToAddress(ctx);
                if (client is not null && !networkPolicy.AllowsWeb(webKey, client))
                {
                    ctx.Abort();
                    return;
                }
            }
        }
    }

    await next();
});

// mTLS revocation gate: a request on the secure Marti API (:8443) that presents
// a revoked client certificate is refused, mirroring the :8089 handshake reject.
app.Use(async (ctx, next) =>
{
    var cert = ctx.Connection.ClientCertificate;
    if (cert is not null
        && ctx.RequestServices.GetRequiredService<FrostTak.Api.Security.ICertificateRevocationService>().IsRevoked(cert.SerialNumber))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync("certificate revoked");
        return;
    }

    await next();
});

app.UseFtTakAuth();

app.UseSwagger(o => o.RouteTemplate = "api/openapi/{documentName}.json");
app.UseSwaggerUI(o =>
{
    o.RoutePrefix = "api/docs";
    o.SwaggerEndpoint("/api/openapi/v1.json", "FT-TAK API");
    o.DocumentTitle = "FT-TAK API";
});

app.MapAuthEndpoints();
app.MapApiKeyEndpoints();
app.MapGatewayEndpoints();
app.MapCotEndpoints();
app.MapGeocodeEndpoints();
app.MapChatEndpoints();
app.MapNotesEndpoints();
app.MapJobsEndpoints();
app.MapMarkerEndpoints();
app.MapMissionWebEndpoints();
app.MapMissionFeedEndpoints();
app.MapImportEndpoints(options);
app.MapImageOverlayEndpoints(options);
app.MapSystemStatsEndpoints();
app.MapChannelEndpoints();
app.MapHistoryFilesEndpoints(options);
app.MapTypedCotEndpoints();
FrostTak.Api.Geofencing.GeofenceEndpoints.MapGeofenceEndpoints(app);
app.MapVideoEndpoints(options);
app.MapMediaMtxEndpoints(options);
app.MapMapStudioEndpoints(options);
app.MapTileSecurityEndpoints();
app.MapMapSourceEndpoints(options);
app.MapTileProxyEndpoints(options);
app.MapAdminEndpoints();
app.MapPluginsEndpoints();
app.MapPluginDispatchEndpoints();
app.MapDevEndpoints();
app.MapLogsEndpoints();
app.MapDocsEndpoints();
app.MapSystemEndpoints();
app.MapSecurityEndpoints();
app.MapSettingsEndpoints();
app.MapNetworkEndpoints();
app.MapOfflineMapEndpoints();
app.MapElevationEndpoints();
app.MapEnrollmentPackageEndpoints();
app.MapMartiEndpoints();
app.MapUpdateServerEndpoints(options);
app.MapDeviceProfileEndpoints(options);
app.MapDevicePolicyEndpoints(options);
app.MapSyncContentEndpoints(options);
app.MapOtsAuthEndpoints();
app.MapOtsUserEndpoints();
app.MapOtsEudEndpoints();
app.MapOtsCertificateEndpoints();
app.MapOtsGroupEndpoints();
app.MapOtsQrEndpoints();
app.MapOtsMeshtasticEndpoints();
app.MapHub<CotHub>("/hub/cot");

app.Run();

// First-boot seed so the admin console isn't empty: a few default channels and
// the baseline RBAC roles. Idempotent — only seeds when the tables are empty.
static async Task SeedDefaultsAsync(IServiceProvider services)
{
    var groups = services.GetRequiredService<IAdminStore<FrostTak.Domain.Access.Group>>();
    if ((await groups.ListAsync(CancellationToken.None)).Count == 0)
    {
        foreach (var (name, desc) in new[]
        {
            ("__ANON__", "Default anonymous channel"),
            ("Cyan", "Cyan team channel"),
            ("Red", "Red team channel"),
        })
        {
            await groups.AddAsync(new FrostTak.Domain.Access.Group { Id = name, Name = name, Description = desc }, CancellationToken.None);
        }
    }

    var jobs = services.GetRequiredService<IAdminStore<FrostTak.Domain.Jobs.ScheduledJob>>();
    if ((await jobs.ListAsync(CancellationToken.None)).Count == 0)
    {
        foreach (var (id, name, kind, desc, enabled, interval, days) in new[]
        {
            ("purge-expired-tokens", "Purge expired auth tokens", "purge_expired_tokens",
                "Removes web login tokens that expired more than N days ago", true, 1440, 1),
            ("purge-old-cot", "Purge old CoT events", "purge_cot",
                "Deletes CoT events older than N days, keeping the latest per uid", false, 1440, 30),
            ("purge-stale-euds", "Purge stale EUDs", "purge_stale_euds",
                "Removes roster entries for devices unseen for N days (they return on reconnect)", false, 1440, 30),
        })
        {
            await jobs.AddAsync(new FrostTak.Domain.Jobs.ScheduledJob
            {
                Id = id,
                Name = name,
                Kind = kind,
                Description = desc,
                Enabled = enabled,
                IntervalMinutes = interval,
                ParamDays = days,
                CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
        }
    }

    // ACME renewal job: ensured individually (not only on first boot) so
    // existing deployments gain it. Daily check, renews within 30d of expiry;
    // no-op unless the public-cert mode is acme.
    if (await jobs.GetAsync("acme-renew", CancellationToken.None) is null)
    {
        await jobs.AddAsync(new FrostTak.Domain.Jobs.ScheduledJob
        {
            Id = "acme-renew",
            Name = "Renew Let's Encrypt certificate",
            Kind = "acme_renew",
            Description = "Re-orders the ACME public certificate when it is within N days of expiry (no-op unless public-cert mode is acme)",
            Enabled = true,
            IntervalMinutes = 1440,
            ParamDays = 30,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
    }

    // Log-cleanup jobs: ensured individually (like acme-renew) so existing
    // deployments gain them without a DB reset.
    foreach (var (id, name, kind, desc, interval, days) in new[]
    {
        ("purge-audit-log", "Purge audit & event logs", "purge_audit_log",
            "Deletes audit-trail and server-event records older than N days", 1440, 30),
        ("purge-server-logs", "Purge buffered server logs", "purge_server_logs",
            "Drops admin-Logs ring-buffer lines older than N days (the ring also caps itself by count)", 1440, 7),
        ("purge-temp-files", "Purge orphaned temp files", "purge_temp_files",
            "Removes staging files (.tmp/.warp) left by a crashed data-package, tile or elevation write — only when old enough to be certainly orphaned (≥2h)", 360, 0),
    })
    {
        if (await jobs.GetAsync(id, CancellationToken.None) is null)
        {
            await jobs.AddAsync(new FrostTak.Domain.Jobs.ScheduledJob
            {
                Id = id,
                Name = name,
                Kind = kind,
                Description = desc,
                Enabled = true,
                IntervalMinutes = interval,
                ParamDays = days,
                CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
        }
    }

    var roles = services.GetRequiredService<IAdminStore<FrostTak.Domain.Access.Role>>();
    if ((await roles.ListAsync(CancellationToken.None)).Count == 0)
    {
        foreach (var (name, desc) in new[]
        {
            ("administrator", "Full administrative access"),
            ("operator", "Operate the map, send CoT"),
            ("viewer", "Read-only situational awareness"),
            ("user", "Default user role"),
        })
        {
            await roles.AddAsync(new FrostTak.Domain.Access.Role { Id = name, Name = name, Description = desc }, CancellationToken.None);
        }
    }
}

// Exposed so the test host (WebApplicationFactory) can reference the entry point.
public partial class Program;
