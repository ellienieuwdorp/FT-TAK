namespace FrostTak.Domain.Cot;

/// <summary>
/// The <c>&lt;point&gt;</c> of a Cursor-on-Target event: a WGS84 position with
/// circular (<paramref name="Ce"/>) and linear (<paramref name="Le"/>) error.
/// The sentinel <c>9999999.0</c> is CoT's "no value" for hae/ce/le.
/// </summary>
public readonly record struct CotPoint(double Lat, double Lon, double Hae, double Ce, double Le)
{
    public const double NoValue = 9999999.0;

    public static CotPoint Unknown { get; } = new(0, 0, NoValue, NoValue, NoValue);

    public bool HasAltitude => Math.Abs(Hae - NoValue) > 0.5;

    /// <summary>Latitude/longitude are within valid WGS84 bounds.</summary>
    public bool IsValid => Lat is >= -90 and <= 90 && Lon is >= -180 and <= 180;
}
