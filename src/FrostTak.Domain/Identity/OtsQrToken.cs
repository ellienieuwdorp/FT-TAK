namespace FrostTak.Domain.Identity;

/// <summary>
/// An OTS QR-enrollment token (the ATAK/iTAK onboarding JWT claims). One row
/// per user: <see cref="Id"/> equals <see cref="Username"/>. Epoch-second
/// claims mirror the OTS tokens table (iat/exp/nbf/max).
/// </summary>
public sealed class OtsQrToken
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public long Iat { get; set; }
    public long? Exp { get; set; }
    public long? Nbf { get; set; }
    public int? MaxUses { get; set; }
    public bool Disabled { get; set; }
    public int TotalUses { get; set; }
}
