using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using FrostTak.Api.Events;
using FrostTak.Api.Security;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Admin REST for the app-level port firewall (Admin → Network): per-port
/// enable/disable + IP allowlists for the four TAK-facing listeners, and the
/// global allowlist. Changes mutate the live <see cref="FtTakOptions"/>, swap
/// the compiled <see cref="NetworkPolicy"/> (immediate for new connections)
/// and persist to <c>settings.json</c>. The web/API HTTP port is deliberately
/// not covered so the console cannot lock itself out.
/// </summary>
public static class NetworkEndpoints
{
    public static void MapNetworkEndpoints(this WebApplication app)
    {
        // ACME HTTP-01: the CA fetches this over plain HTTP on port 80; the
        // path is outside /api so the auth gate never touches it.
        app.MapGet("/.well-known/acme-challenge/{token}", (string token, AcmeService acme) =>
            acme.Challenges.TryGetValue(token, out var keyAuthz)
                ? Results.Text(keyAuthz)
                : Results.NotFound());

        var api = app.MapGroup("/api");

        api.MapGet("/network", (HttpContext ctx, FtTakOptions options) =>
            !IsAdmin(ctx)
                ? Results.Json(new { error = "administrator required" }, statusCode: 403)
                : Results.Ok(Snapshot(options)));

        api.MapPut("/network", (
            UpdateNetworkRequest req, HttpContext ctx, FtTakOptions options, NetworkPolicy policy, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            foreach (var list in new[]
                     {
                         req.GlobalAllowList, req.CotTcp?.AllowList, req.CotTls?.AllowList,
                         req.Marti?.AllowList, req.Enrollment?.AllowList,
                         req.WebHttp?.AllowList, req.WebHttps?.AllowList,
                     })
            {
                var error = list?.Select(NetworkPolicy.ValidateEntry).FirstOrDefault(e => e is not null);
                if (error is not null)
                {
                    return Results.BadRequest(new { error });
                }
            }

            var network = options.Network;

            // Lock-out guard: refuse a web-console allowlist that would exclude the
            // IP the admin is editing from — otherwise this very request's author
            // loses the console. The web gate matches the port's OWN list only
            // (global stays TAK-scoped), loopback is always admitted, and the env
            // bypass is the final escape hatch. Only checked when a web list is set.
            var callerIp = ClientIp.ToAddress(ctx);
            var guardLegs = new List<(string Label, List<string>? List)> { ("web console", req.WebHttp?.AllowList) };
            // Only guard the direct-HTTPS list when that listener is actually in play
            // (standalone: WebAccess on). On a proxied deploy nginx owns :443 and
            // WebHttps serves nothing, so a list there can't lock anyone out — don't
            // refuse pre-staging it.
            if (options.PublicCert.WebAccess)
            {
                guardLegs.Add(("direct-HTTPS web", req.WebHttps?.AllowList));
            }

            foreach (var (label, list) in guardLegs)
            {
                if (list is { } webList && !NetworkPolicy.AdmitsWeb(Clean(webList), callerIp))
                {
                    return Results.BadRequest(new
                    {
                        error = $"Refusing: this {label} allowlist would lock out your current IP ({ClientIp.From(ctx)}). "
                              + "Add it (or a covering CIDR) first, or recover via FtTak__Network__WebFirewallBypass=true.",
                    });
                }
            }

            if (req.GlobalAllowList is not null)
            {
                network.GlobalAllowList = Clean(req.GlobalAllowList);
            }

            Apply(network.CotTcp, req.CotTcp);
            Apply(network.CotTls, req.CotTls);
            Apply(network.Marti, req.Marti);
            Apply(network.Enrollment, req.Enrollment);
            Apply(network.WebHttp, req.WebHttp);
            Apply(network.WebHttps, req.WebHttps);
            network.WebHttp.Enabled = true; // the console can only be IP-gated, never disabled

            policy.Update(network);
            Persist(options, "Network", JsonSerializer.SerializeToNode(network));

            audit.Record(ctx.Items["username"] as string ?? "system", "network.update", "port firewall",
                $"global [{string.Join(", ", network.GlobalAllowList)}]; " +
                $"cotTcp {Describe(network.CotTcp)}; cotTls {Describe(network.CotTls)}; " +
                $"marti {Describe(network.Marti)}; enrollment {Describe(network.Enrollment)}; " +
                $"webHttp {Describe(network.WebHttp)}; webHttps {Describe(network.WebHttps)}");

            return Results.Ok(Snapshot(options));
        });

        // Service-port + per-listener cert-source configuration. Ports bind at
        // startup, so changes persist to settings.json and raise the restart
        // banner rather than rebinding live.
        api.MapPut("/network/ports", (
            UpdatePortsRequest req, HttpContext ctx, FtTakOptions options, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            foreach (var port in new[] { req.HttpPort, req.WebHttpsPort, req.EnrollPort, req.SecureApiPort, req.TlsPort, req.TcpPort })
            {
                if (port is { } p && p is not (> 0 and < 65536))
                {
                    return Results.BadRequest(new { error = $"port {p} is out of range (1-65535)" });
                }
            }

            foreach (var source in new[] { req.EnrollmentCertSource, req.WebCertSource })
            {
                if (source is not null && source is not ("selfsigned" or "public"))
                {
                    return Results.BadRequest(new { error = "certificate source must be \"selfsigned\" or \"public\"" });
                }
            }

            var changes = new List<string>();
            if (req.HttpPort is { } http && http != options.HttpPort)
            {
                options.HttpPort = http;
                Persist(options, "HttpPort", http);
                changes.Add($"web HTTP :{http}");
            }

            var enrollmentChanged = false;
            if (req.EnrollPort is { } enroll && enroll != options.Enrollment.EnrollPort)
            {
                options.Enrollment.EnrollPort = enroll;
                enrollmentChanged = true;
                changes.Add($"enrollment :{enroll}");
            }

            if (req.SecureApiPort is { } marti && marti != options.Enrollment.SecureApiPort)
            {
                options.Enrollment.SecureApiPort = marti;
                enrollmentChanged = true;
                changes.Add($"secure Marti :{marti}");
            }

            if (req.EnrollmentCertSource is { } enrollSource && enrollSource != options.Enrollment.CertSource)
            {
                options.Enrollment.CertSource = enrollSource;
                enrollmentChanged = true;
                changes.Add($"enrollment cert {enrollSource}");
            }

            if (enrollmentChanged)
            {
                Persist(options, "Enrollment", JsonSerializer.SerializeToNode(options.Enrollment));
            }

            if (req.TlsPort is { } tls && tls != options.Tls.Port)
            {
                options.Tls.Port = tls;
                Persist(options, "Tls", JsonSerializer.SerializeToNode(options.Tls));
                changes.Add($"CoT TLS :{tls}");
            }

            if (req.TcpPort is { } tcp && tcp != options.Tcp.Port)
            {
                options.Tcp.Port = tcp;
                Persist(options, "Tcp", JsonSerializer.SerializeToNode(options.Tcp));
                changes.Add($"CoT TCP :{tcp}");
            }

            var publicCertChanged = false;
            if (req.WebHttpsPort is { } webHttps && webHttps != options.PublicCert.WebHttpsPort)
            {
                options.PublicCert.WebHttpsPort = webHttps;
                publicCertChanged = true;
                changes.Add($"web HTTPS :{webHttps}");
            }

            if (req.WebCertSource is { } webSource && webSource != options.PublicCert.WebCertSource)
            {
                options.PublicCert.WebCertSource = webSource;
                publicCertChanged = true;
                changes.Add($"web HTTPS cert {webSource}");
            }

            if (publicCertChanged)
            {
                Persist(options, "PublicCert", JsonSerializer.SerializeToNode(options.PublicCert));
            }

            if (changes.Count > 0)
            {
                SystemEndpoints.RestartPending = true;
                audit.Record(ctx.Items["username"] as string ?? "system", "network.ports", "service ports",
                    string.Join("; ", changes));
            }

            return Results.Ok(Snapshot(options));
        });

        MapPublicCertEndpoints(api);
    }

    // Set when the admin changes the public-cert config; the cert is baked into
    // Kestrel's TLS options at startup, so changes need a restart to serve.
    private static volatile bool _publicCertChanged;

    private static void MapPublicCertEndpoints(RouteGroupBuilder api)
    {
        api.MapGet("/network/publiccert", (HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert, AcmeService acme) =>
            !IsAdmin(ctx)
                ? Results.Json(new { error = "administrator required" }, statusCode: 403)
                : Results.Ok(CertStatus(options, bootCert, acme)));

        // Switch to auto-managed Let's Encrypt (or update its settings).
        api.MapPost("/network/publiccert/acme", (
            AcmeConfigRequest req, HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert,
            AcmeService acme, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            if (string.IsNullOrWhiteSpace(req.Domain) || !Uri.CheckHostName(req.Domain.Trim()).Equals(UriHostNameType.Dns))
            {
                return Results.BadRequest(new { error = "a public DNS name is required" });
            }

            if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@'))
            {
                return Results.BadRequest(new { error = "a contact email is required" });
            }

            if (req.TermsAccepted != true)
            {
                return Results.BadRequest(new { error = "the Let's Encrypt terms of service must be accepted" });
            }

            var cert = options.PublicCert;
            cert.Mode = "acme";
            cert.AcmeDomain = req.Domain.Trim();
            cert.AcmeEmail = req.Email.Trim();
            cert.AcmeTermsAccepted = true;
            if (req.WebAccess is { } web)
            {
                cert.WebAccess = web;
            }

            Persist(options, "PublicCert", JsonSerializer.SerializeToNode(cert));
            _publicCertChanged = true;
            SystemEndpoints.RestartPending = true;
            acme.Kick();
            audit.Record(ctx.Items["username"] as string ?? "system", "network.publiccert", "enrollment certificate",
                $"ACME enabled for {cert.AcmeDomain}");
            return Results.Ok(CertStatus(options, bootCert, acme));
        });

        api.MapPost("/network/publiccert/acme/renew", (
            HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert, AcmeService acme) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            acme.Kick();
            return Results.Ok(CertStatus(options, bootCert, acme));
        });

        // Toggle direct HTTPS web access (:443 with the same cert).
        api.MapPut("/network/publiccert/webaccess", (
            WebAccessRequest req, HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert,
            AcmeService acme, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            options.PublicCert.WebAccess = req.Enabled;
            // Optional port choice (setup/settings "web HTTPS port"): 1-65535,
            // persisted with the toggle; takes effect on restart like the cert.
            if (req.Port is { } p && p is > 0 and < 65536)
            {
                options.PublicCert.WebHttpsPort = p;
            }

            Persist(options, "PublicCert", JsonSerializer.SerializeToNode(options.PublicCert));
            _publicCertChanged = true;
            SystemEndpoints.RestartPending = true;
            audit.Record(ctx.Items["username"] as string ?? "system", "network.publiccert", "web access",
                (req.Enabled ? "direct HTTPS web access on" : "direct HTTPS web access off") +
                (req.Port is { } pp ? $" (port {pp})" : ""));
            return Results.Ok(CertStatus(options, bootCert, acme));
        });

        api.MapPost("/network/publiccert", async (
            HttpRequest request, HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert,
            AcmeService acme, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            var form = await request.ReadFormAsync(ct);
            var certFile = form.Files.GetFile("cert");
            var keyFile = form.Files.GetFile("key");
            if (certFile is null || keyFile is null || certFile.Length == 0 || keyFile.Length == 0)
            {
                return Results.BadRequest(new { error = "attach both the certificate chain (fullchain.pem) and the private key (privkey.pem)" });
            }

            var dir = Path.Combine(options.DataDir, "public-cert");
            Directory.CreateDirectory(dir);
            var certPath = Path.Combine(dir, "fullchain.pem");
            var keyPath = Path.Combine(dir, "privkey.pem");
            var tmpCert = certPath + ".tmp";
            var tmpKey = keyPath + ".tmp";
            await using (var cs = File.Create(tmpCert))
            {
                await certFile.CopyToAsync(cs, ct);
            }

            await using (var ks = File.Create(tmpKey))
            {
                await keyFile.CopyToAsync(ks, ct);
            }

            string subject;
            try
            {
                using var parsed = X509Certificate2.CreateFromPemFile(tmpCert, tmpKey);
                subject = parsed.Subject;
            }
            catch (Exception ex)
            {
                File.Delete(tmpCert);
                File.Delete(tmpKey);
                return Results.BadRequest(new { error = $"certificate/key pair did not load — {ex.Message}" });
            }

            File.Move(tmpCert, certPath, overwrite: true);
            File.Move(tmpKey, keyPath, overwrite: true);
            options.PublicCert.Mode = "custom";
            options.PublicCert.CertPemFile = certPath;
            options.PublicCert.KeyPemFile = keyPath;
            Persist(options, "PublicCert", JsonSerializer.SerializeToNode(options.PublicCert));
            _publicCertChanged = true;
            SystemEndpoints.RestartPending = true;

            audit.Record(ctx.Items["username"] as string ?? "system", "network.publiccert", "enrollment certificate",
                $"uploaded {subject}");
            return Results.Ok(CertStatus(options, bootCert, acme));
        }).DisableAntiforgery();

        api.MapDelete("/network/publiccert", (
            HttpContext ctx, FtTakOptions options, PublicServerCertificate bootCert, AcmeService acme, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            options.PublicCert.Mode = "selfsigned";
            options.PublicCert.CertPemFile = "";
            options.PublicCert.KeyPemFile = "";
            Persist(options, "PublicCert", JsonSerializer.SerializeToNode(options.PublicCert));
            _publicCertChanged = true;
            SystemEndpoints.RestartPending = true;
            audit.Record(ctx.Items["username"] as string ?? "system", "network.publiccert", "enrollment certificate",
                "self-signed mode — enrollment returns to the FT-TAK CA cert after restart");
            return Results.Ok(CertStatus(options, bootCert, acme));
        });
    }

    private static object CertStatus(FtTakOptions options, PublicServerCertificate bootCert, AcmeService acme)
    {
        var configured = !string.IsNullOrWhiteSpace(options.PublicCert.CertPemFile)
                         && !string.IsNullOrWhiteSpace(options.PublicCert.KeyPemFile);
        string? subject = null;
        string? issuer = null;
        DateTimeOffset? notAfter = null;
        var filesValid = false;
        if (configured && File.Exists(options.PublicCert.CertPemFile) && File.Exists(options.PublicCert.KeyPemFile))
        {
            try
            {
                using var parsed = X509Certificate2.CreateFromPemFile(
                    options.PublicCert.CertPemFile, options.PublicCert.KeyPemFile);
                subject = parsed.Subject;
                issuer = parsed.Issuer;
                notAfter = parsed.NotAfter;
                filesValid = true;
            }
            catch (Exception)
            {
                // reported as filesValid = false
            }
        }

        return new
        {
            mode = options.PublicCert.EffectiveMode,
            configured,
            filesValid,
            subject,
            issuer,
            notAfter,
            // What the running process actually loaded at boot:
            activeSinceBoot = bootCert.Certificate is not null,
            activeSubject = bootCert.Certificate?.Subject,
            activeIssuer = bootCert.Certificate?.Issuer,
            activeNotAfter = bootCert.Certificate is null ? (DateTime?)null : bootCert.Certificate.NotAfter,
            pendingRestart = _publicCertChanged || acme.RestartPending,
            webAccess = options.PublicCert.WebAccess,
            webHttpsPort = options.PublicCert.WebHttpsPort,
            acme = new
            {
                domain = options.PublicCert.AcmeDomain,
                email = options.PublicCert.AcmeEmail,
                termsAccepted = options.PublicCert.AcmeTermsAccepted,
                inProgress = acme.InProgress,
                lastRunAt = acme.LastRunAt,
                lastError = acme.LastError,
                certNotAfter = acme.CertNotAfter,
            },
        };
    }

    private static bool IsAdmin(HttpContext ctx) =>
        ctx.Items["AuthToken"] is AuthToken token && token.Role == "administrator";

    private static List<string> Clean(IEnumerable<string> entries) =>
        entries.Select(e => e.Trim()).Where(e => e.Length != 0).ToList();

    private static void Apply(PortPolicy target, PortPolicyDto? dto)
    {
        if (dto is null)
        {
            return;
        }

        if (dto.Enabled is { } enabled)
        {
            target.Enabled = enabled;
        }

        if (dto.AllowList is not null)
        {
            target.AllowList = Clean(dto.AllowList);
        }
    }

    private static string Describe(PortPolicy policy) =>
        (policy.Enabled ? "on" : "OFF") +
        (policy.AllowList.Count == 0 ? "" : $" [{string.Join(", ", policy.AllowList)}]");

    private static object Snapshot(FtTakOptions options) => new
    {
        globalAllowList = options.Network.GlobalAllowList,
        ports = new object[]
        {
            Port("cotTcp", "CoT ingest (plain TCP)", options.Tcp.Port, options.Tcp.Enabled, options.Network.CotTcp),
            Port("cotTls", "CoT stream (mTLS)", options.Tls.Port, options.Tls.Enabled, options.Network.CotTls),
            Port("marti", "Secure Marti API (mTLS)", options.Enrollment.SecureApiPort, options.Enrollment.Enabled, options.Network.Marti),
            Port("enrollment", "Certificate enrollment", options.Enrollment.EnrollPort, options.Enrollment.Enabled, options.Network.Enrollment),
            // The web console (HTTP/API) is always on — only IP-restrictable.
            // canDisable=false tells the UI to hide its enable toggle; proxied=true
            // means it is matched on the FORWARDED client IP (a bad list locks the
            // console, recoverable via the env bypass).
            WebPort("webHttp", "Web console (HTTP / API)", options.HttpPort, true, options.Network.WebHttp, canDisable: false, proxied: true),
            WebPort("webHttps", "Web console (direct HTTPS)", options.PublicCert.WebHttpsPort, options.PublicCert.WebAccess, options.Network.WebHttps, canDisable: true, proxied: false),
        },
        // Configured service ports (settings.json values; bind at startup).
        servicePorts = new
        {
            httpPort = options.HttpPort,
            webHttpsPort = options.PublicCert.WebHttpsPort,
            enrollPort = options.Enrollment.EnrollPort,
            secureApiPort = options.Enrollment.SecureApiPort,
            tlsPort = options.Tls.Port,
            tcpPort = options.Tcp.Port,
        },
        // Per-listener server-cert choice ("public" | "selfsigned"); the
        // secure Marti API always keeps the FT-TAK CA for mTLS.
        certSources = new
        {
            enrollment = options.Enrollment.CertSource,
            web = options.PublicCert.WebCertSource,
        },
    };

    private static object Port(string key, string label, int port, bool boundAtBoot, PortPolicy policy) => new
    {
        key,
        label,
        port,
        boundAtBoot,
        enabled = policy.Enabled,
        allowList = policy.AllowList,
        canDisable = true,
        proxied = false,
    };

    // Web-console firewall rows carry two extra flags the UI honours: canDisable
    // (webHttp is always-on, no enable toggle) and proxied (matched on the
    // X-Forwarded-For client IP, not the socket — a bad list locks the console).
    private static object WebPort(string key, string label, int port, bool boundAtBoot, PortPolicy policy, bool canDisable, bool proxied) => new
    {
        key,
        label,
        port,
        boundAtBoot,
        enabled = canDisable ? policy.Enabled : true,
        allowList = policy.AllowList,
        canDisable,
        proxied,
    };

    // Same mechanism as SettingsEndpoints: settings.json overlays appsettings on
    // the next boot, the live options object carries the change until then.
    private static void Persist(FtTakOptions options, string key, JsonNode? value)
    {
        try
        {
            var path = Path.Combine(options.DataDir, "settings.json");
            JsonObject root = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing
                ? existing
                : [];

            if (root[FtTakOptions.SectionName] is not JsonObject section)
            {
                section = [];
                root[FtTakOptions.SectionName] = section;
            }

            section[key] = value;
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // Persistence is best-effort; the live policy is already updated.
        }
    }
}

public sealed record PortPolicyDto(bool? Enabled, List<string>? AllowList);

public sealed record AcmeConfigRequest(string? Domain, string? Email, bool? TermsAccepted, bool? WebAccess);

public sealed record WebAccessRequest(bool Enabled, int? Port = null);

public sealed record UpdatePortsRequest(
    int? HttpPort,
    int? WebHttpsPort,
    int? EnrollPort,
    int? SecureApiPort,
    int? TlsPort,
    int? TcpPort,
    string? EnrollmentCertSource = null,
    string? WebCertSource = null);

public sealed record UpdateNetworkRequest(
    List<string>? GlobalAllowList,
    PortPolicyDto? CotTcp,
    PortPolicyDto? CotTls,
    PortPolicyDto? Marti,
    PortPolicyDto? Enrollment,
    PortPolicyDto? WebHttp = null,
    PortPolicyDto? WebHttps = null);
