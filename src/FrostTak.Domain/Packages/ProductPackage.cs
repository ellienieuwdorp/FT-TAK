namespace FrostTak.Domain.Packages;

/// <summary>
/// An APK (ATAK plugin or app) hosted by the built-in update server. Mirrors the
/// OpenTAKServer <c>packages</c> record: the fields are exactly the columns of a
/// <c>product.inf</c> CSV row, which is what ATAK's app-management sync reads.
/// </summary>
public sealed class ProductPackage
{
    public string Id { get; set; } = "";

    /// <summary>e.g. <c>Android</c>.</summary>
    public string Platform { get; set; } = "Android";

    /// <summary>e.g. <c>plugin</c> or <c>app</c>.</summary>
    public string PluginType { get; set; } = "plugin";

    /// <summary>Android package id, e.g. <c>com.atakmap.android.foo.plugin</c>.</summary>
    public string PackageName { get; set; } = "";

    /// <summary>Human-readable app name.</summary>
    public string Name { get; set; } = "";

    /// <summary>APK file name under <c>{DataDir}/packages</c>.</summary>
    public string FileName { get; set; } = "";

    public string Version { get; set; } = "";

    public int? RevisionCode { get; set; }

    public string? Description { get; set; }

    public string? ApkHash { get; set; }

    /// <summary>Minimum Android SDK level.</summary>
    public int? OsRequirement { get; set; }

    /// <summary>Required ATAK plugin-api version string.</summary>
    public string? TakPrereq { get; set; }

    public long FileSize { get; set; }

    public string? IconFileName { get; set; }

    public bool InstallOnEnrollment { get; set; }

    public bool InstallOnConnection { get; set; }

    public DateTimeOffset PublishTime { get; set; }

    /// <summary>Optional ATAK version this package targets (per-version repos).</summary>
    public string? AtakVersion { get; set; }
}
