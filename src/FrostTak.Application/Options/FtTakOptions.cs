namespace FrostTak.Application.Options;

/// <summary>
/// Root configuration, bound from the <c>FrostTak</c> section of
/// appsettings and overlaid by a writable <c>settings.json</c> in the data dir
/// (UI-saved settings win) — the same layering FT-ESS uses.
/// </summary>
public sealed class FtTakOptions
{
    public const string SectionName = "FtTak";

    public string DataDir { get; set; } = "data";

    /// <summary>
    /// The public hostname/IP clients should use to reach this server, baked
    /// into anything generated server-side (TAK data packages' connectString,
    /// enrollment profiles, links). When empty, generators fall back to the
    /// host the request arrived on. No scheme or port — just the host, e.g.
    /// <c>tak.example.com</c> or <c>192.168.50.29</c>.
    /// </summary>
    public string BaseHostname { get; set; } = "";

    /// <summary>Plain HTTP port for the web/API (behind nginx in the compose stack).</summary>
    public int HttpPort { get; set; } = 8080;

    public DatabaseOptions Database { get; set; } = new();

    public TcpListenerOptions Tcp { get; set; } = new();

    public TlsListenerOptions Tls { get; set; } = new();

    public EnrollmentOptions Enrollment { get; set; } = new();

    public PublicCertOptions PublicCert { get; set; } = new();

    /// <summary>Certificate subject fields advertised at enrollment (O/OU).</summary>
    public string CaOrganization { get; set; } = "Frost Technologies";

    public string CaOrganizationalUnit { get; set; } = "FT-TAK";

    /// <summary>How long after its last report an EUD still counts as online.</summary>
    public int PresenceWindowSeconds { get; set; } = 300;

    /// <summary>
    /// Default validity, in days, of client certificates issued by the CA
    /// (enrollment packages, CSR signing, manual issue). 730 = two years.
    /// </summary>
    public int CertValidityDays { get; set; } = 730;

    /// <summary>
    /// Experimental: when true, the ATAK update server (<c>/api/packages/*</c>)
    /// and the Map Studio tile/descriptor routes require the caller's existing
    /// mTLS client certificate to be valid (issued by the FT-TAK CA) and not
    /// revoked, instead of being fully public. No new secret — reuses the
    /// per-device certificate already issued at enrollment.
    /// </summary>
    public bool RequireDeviceCert { get; set; } = false;

    public RetentionOptions Retention { get; set; } = new();

    public NetworkOptions Network { get; set; } = new();

    public TileCacheOptions TileCache { get; set; } = new();

    /// <summary>
    /// Role reported by <c>/api/me</c> until real auth lands (Phase 2): <c>admin</c>
    /// unlocks the admin console, <c>user</c> gets only the operator map.
    /// </summary>
    public string DevRole { get; set; } = "admin";
}

/// <summary>
/// Automatic cleanup of the CoT journal. The journal is the server's history
/// (positions, tracks, chat, markers all live there), so retention is the one
/// knob that keeps the database bounded on a busy net.
/// </summary>
public sealed class RetentionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Journal rows older than this are swept. Chat history and track trails share this window.</summary>
    public int CotMaxAgeDays { get; set; } = 7;

    /// <summary>
    /// Keep each uid's most recent event even when it is older than the window,
    /// so long-lived map objects (static markers) survive the sweep.
    /// </summary>
    public bool KeepLatestPerUid { get; set; } = true;

    /// <summary>
    /// Cap the number of stored events per uid to the newest N (a track-trail
    /// limit). 0 = unlimited. Tames dense feeds that DO persist (keeps, e.g.,
    /// the last 3 points of each ship/aircraft rather than its whole trail).
    /// </summary>
    public int MaxPointsPerUid { get; set; }

    public int SweepMinutes { get; set; } = 60;
}

/// <summary>
/// Server-side cache for proxied basemap/overlay tiles (<c>/api/tiles/…</c>).
/// One upstream fetch serves every web client, which is both faster for users
/// and what free tile providers' usage policies ask of us (OSM requires
/// caching and an identifying User-Agent).
/// </summary>
public sealed class TileCacheOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>How long a cached tile is served before re-fetching upstream.</summary>
    public int TtlDays { get; set; } = 7;

    /// <summary>Disk cap for the tile cache; oldest tiles are pruned past it.</summary>
    public int MaxCacheMb { get; set; } = 2048;

    /// <summary>
    /// Identifying User-Agent sent upstream — OSM's tile policy rejects
    /// generic/missing agents. Keep it descriptive of this deployment.
    /// </summary>
    public string UserAgent { get; set; } = "FT-TAK/1.0 (+https://github.com/frost-technologies/ft-tak)";
}

public sealed class DatabaseOptions
{
    /// <summary><c>sqlite</c> (zero-dependency default) or <c>postgres</c>.</summary>
    public string Provider { get; set; } = "sqlite";

    public string ConnectionString { get; set; } = "";
}

public sealed class TcpListenerOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Plaintext CoT streaming port (TAK default is 8087).</summary>
    public int Port { get; set; } = 8087;

    /// <summary>
    /// On for plaintext too: a real iTAK streaming client connects and then
    /// WAITS for the server's <c>t-x-takp-v</c> announcement before sending
    /// anything — with no greeting it closes after 0 bytes. So the server must
    /// speak first here. We announce, then decline the protobuf upgrade
    /// (<c>t-x-takp-r status="false"</c>) to stay on the rock-solid XML stream.
    /// </summary>
    public bool EnableProtobuf { get; set; } = true;

    /// <summary>
    /// Enforce <c>&lt;auth&gt;</c> username/password on the plaintext stream:
    /// credentials are always verified when presented, but with this on a client
    /// that fails (or never authenticates) is disconnected before any CoT is
    /// accepted. Off by default so cert-based and LAN dev setups keep working.
    /// </summary>
    public bool RequireAuth { get; set; } = false;
}

public sealed class EnrollmentOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>HTTPS certificate-enrollment port (TAK default 8446).</summary>
    public int EnrollPort { get; set; } = 8446;

    /// <summary>HTTPS secure Marti API port (TAK default 8443).</summary>
    public int SecureApiPort { get; set; } = 8443;

    /// <summary>
    /// Bundle server map sources into the enrollment profile zip so a freshly
    /// enrolled ATAK imports the same imagery the web map has. On by default;
    /// turn off if you'd rather EUDs pick up basemaps some other way (e.g. a
    /// data package) and not have the enrollment bundle grow with every
    /// custom source added. Individual sources can also opt out via
    /// <c>MapSource.InstallOnEnrollment</c>.
    /// </summary>
    public bool DeployMapSources { get; set; } = true;

    /// <summary>
    /// The <c>MapSource.InstallOnEnrollment</c> value a newly created/imported
    /// source gets by default. On by default (new sources go out immediately);
    /// turn off to gate new sources until an admin explicitly opts each one in,
    /// e.g. while vetting a batch of imported custom sources. Only affects
    /// sources created from this point on — existing ones are untouched.
    /// </summary>
    public bool DeployNewMapSourcesByDefault { get; set; } = true;

    /// <summary>
    /// Certificate served on the enrollment listener: <c>public</c> (the
    /// Let's Encrypt/uploaded certificate when one is loaded, falling back to
    /// the FT-TAK CA) or <c>selfsigned</c> (always the FT-TAK CA cert).
    /// </summary>
    public string CertSource { get; set; } = "public";
}

/// <summary>
/// An optional publicly trusted server certificate (e.g. Let's Encrypt) for
/// the certificate-enrollment endpoint (:8446) ONLY — a device can then enroll
/// with no truststore import. Every other TLS surface (secure Marti API :8443,
/// CoT stream :8089) always presents the self-signed FT-TAK CA cert, which the
/// enrollment bundle installs. When unset, enrollment serves the dev CA cert
/// too. Point at certbot-style PEMs (fullchain + privkey); restart the server
/// after a renewal to pick up the new files.
/// </summary>
public sealed class PublicCertOptions
{
    /// <summary>
    /// <c>selfsigned</c> (default — the FT-TAK CA cert), <c>acme</c> (the server
    /// obtains and renews a Let's Encrypt certificate itself) or <c>custom</c>
    /// (admin-uploaded PEM pair). Empty means selfsigned unless cert files are
    /// configured (pre-mode installs), which reads as custom.
    /// </summary>
    public string Mode { get; set; } = "";

    /// <summary>PEM certificate path, leaf first then intermediates (certbot fullchain.pem).</summary>
    public string CertPemFile { get; set; } = "";

    /// <summary>PEM private key path (certbot privkey.pem).</summary>
    public string KeyPemFile { get; set; } = "";

    /// <summary>Public DNS name the ACME certificate is issued for.</summary>
    public string AcmeDomain { get; set; } = "";

    /// <summary>Account/expiry-notice email registered with the ACME CA.</summary>
    public string AcmeEmail { get; set; } = "";

    /// <summary>The admin accepted the CA's terms of service (required by ACME).</summary>
    public bool AcmeTermsAccepted { get; set; }

    /// <summary>ACME directory; default Let's Encrypt production.</summary>
    public string AcmeDirectoryUrl { get; set; } = "https://acme-v02.api.letsencrypt.org/directory";

    /// <summary>
    /// Also serve the web UI/API over HTTPS directly (standalone deployments
    /// with no fronting proxy), using the same certificate as enrollment.
    /// The port is skipped with a warning when something else already owns it.
    /// </summary>
    public bool WebAccess { get; set; } = true;

    /// <summary>Direct HTTPS web port; 443 so browsers need no port suffix.</summary>
    public int WebHttpsPort { get; set; } = 443;

    /// <summary>
    /// Certificate served on the direct HTTPS web listener: <c>public</c>
    /// (default — the LE/uploaded cert when loaded, CA fallback) or
    /// <c>selfsigned</c> (always the FT-TAK CA cert).
    /// </summary>
    public string WebCertSource { get; set; } = "public";

    /// <summary>The effective mode with the legacy fallback applied.</summary>
    public string EffectiveMode =>
        !string.IsNullOrWhiteSpace(Mode) ? Mode.ToLowerInvariant()
        : !string.IsNullOrWhiteSpace(CertPemFile) ? "custom"
        : "selfsigned";
}

/// <summary>
/// App-level firewall for the TAK-facing listeners: each port can be switched
/// off (new connections refused) and restricted to an IP allowlist, on top of
/// a global allowlist that applies to all four. Entries are single IPs or
/// CIDR blocks (<c>192.168.1.0/24</c>); an empty list means no restriction.
/// Never applies to the web/API HTTP port, so the admin console cannot lock
/// itself out. Editable live from Admin → Network.
/// </summary>
public sealed class NetworkOptions
{
    /// <summary>When non-empty, every TAK port only accepts these IPs/CIDRs.</summary>
    public List<string> GlobalAllowList { get; set; } = [];

    /// <summary>Plain-TCP CoT ingest (:8087).</summary>
    public PortPolicy CotTcp { get; set; } = new();

    /// <summary>mTLS CoT stream (:8089).</summary>
    public PortPolicy CotTls { get; set; } = new();

    /// <summary>Secure Marti API (:8443).</summary>
    public PortPolicy Marti { get; set; } = new();

    /// <summary>Certificate enrollment (:8446).</summary>
    public PortPolicy Enrollment { get; set; } = new();

    /// <summary>
    /// Web console + REST API (the HTTP port, nginx-fronted). Unlike the direct
    /// TAK ports this is PROXIED, so the gate matches the X-Forwarded-For client
    /// IP (not the proxy socket) and only the console's own traffic (/api, /hub)
    /// — proxied TAK enrollment (/Marti) shares the port and is never blocked.
    /// Cannot be disabled (only IP-restricted): the console must never be able to
    /// switch itself off. An empty list means no restriction.
    /// </summary>
    public PortPolicy WebHttp { get; set; } = new();

    /// <summary>
    /// Direct HTTPS web listener (:443) — bound/enforced only when FT-TAK serves
    /// HTTPS itself (no fronting proxy). On a proxied deploy nginx owns :443, so
    /// this policy is inert there (shown for standalone deployments).
    /// </summary>
    public PortPolicy WebHttps { get; set; } = new();

    /// <summary>
    /// CLI/env escape hatch: when true (set e.g. FtTak__Network__WebFirewallBypass=true
    /// and restart) the web-console IP allowlist is NOT enforced — recover from a
    /// lock-out without editing the stored allowlist. The direct TAK ports stay gated.
    /// [JsonIgnore] keeps it ENV-ONLY: the config binder still reads it from the
    /// environment, but PUT /api/network's SerializeToNode must never bake it into
    /// settings.json (settings.json outranks env, which would defeat the recovery).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WebFirewallBypass { get; set; }
}

public sealed class PortPolicy
{
    public bool Enabled { get; set; } = true;

    /// <summary>Per-port allowlist, intersected with the global one when both are set.</summary>
    public List<string> AllowList { get; set; } = [];
}

public sealed class TlsListenerOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>mTLS CoT streaming port (TAK default is 8089).</summary>
    public int Port { get; set; } = 8089;

    /// <summary>Require a client certificate (mutual TLS). Dev leaves it optional.</summary>
    public bool RequireClientCertificate { get; set; } = true;

    public bool EnableProtobuf { get; set; } = true;
}
