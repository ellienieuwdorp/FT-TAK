using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace FrostTak.Api.Tests;

/// <summary>
/// The OTS-parity feature: a data package flagged install-on-connection is
/// bundled into the device profile ATAK fetches from
/// <c>/Marti/api/device/profile/connection</c> (and refused on the generated
/// <c>_CONFIG.zip</c> connection package to avoid an enrollment loop).
/// </summary>
[Collection(OtsParityCollection.Name)]
public sealed class DataPackageProfileTests
{
    private readonly OtsParityFixture _fx;

    public DataPackageProfileTests(OtsParityFixture fx) => _fx = fx;

    private HttpRequestMessage Admin(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fx.AdminToken);
        return req;
    }

    [Fact]
    public async Task Connection_profile_bundles_a_flagged_data_package()
    {
        // Upload a small public (no-group) data package so its blob exists on disk.
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([0x50, 0x4b, 0x03, 0x04, 1, 2, 3, 4]); // PK… zip-ish header
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", "TestAO.zip");
        var upload = Admin(HttpMethod.Post, "/api/datapackages/upload");
        upload.Content = form;
        var uploaded = await _fx.Client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        using var doc = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetString()!;

        // Not flagged yet → absent from the connection profile.
        Assert.False(await ConnectionProfileBundlesAsync("TestAO.zip"));

        // Flag install-on-connection.
        var put = Admin(HttpMethod.Put, $"/api/datapackages/{id}");
        put.Content = OtsHttp.JsonBody(new { installOnConnection = true });
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.SendAsync(put)).StatusCode);

        // Now it rides along in the profile zip AND is listed in the manifest.
        Assert.True(await ConnectionProfileBundlesAsync("TestAO.zip"));
    }

    [Fact]
    public async Task Config_package_cannot_be_flagged_for_auto_install()
    {
        var create = Admin(HttpMethod.Post, "/api/datapackages");
        create.Content = OtsHttp.JsonBody(new { name = "Server_CONFIG.zip", installOnConnection = true });
        var resp = await _fx.Client.SendAsync(create);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    /// <summary>True iff the connection profile zip carries a content entry for
    /// <paramref name="fileName"/> and the manifest references it.</summary>
    private async Task<bool> ConnectionProfileBundlesAsync(string fileName)
    {
        var resp = await _fx.Client.GetAsync("/Marti/api/device/profile/connection");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var zip = new ZipArchive(new MemoryStream(await resp.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        var hasBlob = zip.Entries.Any(e => e.FullName.EndsWith("/" + fileName, StringComparison.Ordinal));

        var manifest = zip.GetEntry("MANIFEST/manifest.xml");
        if (manifest is null)
        {
            return false;
        }

        using var reader = new StreamReader(manifest.Open());
        var manifestXml = await reader.ReadToEndAsync();
        return hasBlob && manifestXml.Contains(fileName, StringComparison.Ordinal);
    }
}
