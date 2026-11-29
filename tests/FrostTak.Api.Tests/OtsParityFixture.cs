using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FrostTak.Api.Tests;

/// <summary>
/// Boots the API on an isolated temp data dir (fresh SQLite db + CA) with the
/// TCP/TLS CoT listeners and the enrollment Kestrel ports disabled, so the
/// test host binds nothing beyond the in-memory TestServer.
/// </summary>
public sealed class OtsParityFactory : WebApplicationFactory<Program>
{
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "fttak-api-tests-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("FtTak:DataDir", _dataDir);
        builder.UseSetting("FtTak:BaseHostname", "localhost");
        builder.UseSetting("FtTak:Enrollment:Enabled", "false");
        builder.UseSetting("FtTak:Tcp:Enabled", "false");
        builder.UseSetting("FtTak:Tls:Enabled", "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup only.
        }
    }
}

/// <summary>
/// One server + seeded admin + OTS auth token for the whole parity collection.
/// The admin is created through the first-run wizard and then logged in via
/// the OTS-compat <c>POST /api/login?include_auth_token</c> flow, exactly as
/// the onboarding portal does.
/// </summary>
public sealed class OtsParityFixture : IAsyncLifetime
{
    public OtsParityFactory Factory { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    public string AdminUsername { get; } = "parity_admin";

    public string AdminPassword { get; } = "ParityAdminPass1";

    public string AdminToken { get; private set; } = "";

    public async Task InitializeAsync()
    {
        // No cookies: a Flask-compatible session cookie would flip later logins
        // into the "already authenticated" 400 path; the portal flow under test
        // is pure token transport. No auto-redirect: contract failures should
        // surface as 302s, not be silently followed.
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        Client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var setup = await Client.PostAsync("/api/setup/admin",
            OtsHttp.JsonBody(new { username = AdminUsername, password = AdminPassword }));
        if (setup.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
        {
            throw new InvalidOperationException(
                $"admin setup failed: {(int)setup.StatusCode} {await setup.Content.ReadAsStringAsync()}");
        }

        AdminToken = await LoginAsync(AdminUsername, AdminPassword);
    }

    /// <summary>OTS login; returns response.user.authentication_token.</summary>
    public async Task<string> LoginAsync(string username, string password)
    {
        // The login brute-force limiter keys on the client address (leftmost
        // X-Forwarded-For). Every TestServer request shares one "unknown"
        // client, so a grown suite's combined logins can trip the 15/min
        // window on whichever class logs in last. Partition per user — the
        // limiter's own behaviour stays covered by its direct tests.
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/login?include_auth_token")
        {
            Content = OtsHttp.JsonBody(new { username, password }),
        };
        req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"10.99.0.{Math.Abs(username.GetHashCode()) % 250 + 1}");
        var resp = await Client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"login as {username} failed: {(int)resp.StatusCode} {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("response").GetProperty("user")
                   .GetProperty("authentication_token").GetString()
               ?? throw new InvalidOperationException("login response had no authentication_token");
    }

    public Task DisposeAsync()
    {
        Client.Dispose();
        Factory.Dispose();
        return Task.CompletedTask;
    }
}

[CollectionDefinition(OtsParityCollection.Name)]
public sealed class OtsParityCollection : ICollectionFixture<OtsParityFixture>
{
    public const string Name = "ots-parity";
}
