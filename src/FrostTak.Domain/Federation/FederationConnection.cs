namespace FrostTak.Domain.Federation;

/// <summary>
/// A server-to-server federation link. Create/list seed of the Federation
/// context; the actual gRPC/TLS connection, group mapping and CoT routing
/// attach to this record in a later phase.
/// </summary>
public sealed class FederationConnection
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }

    /// <summary>TAK federation protocol: <c>v1</c> or <c>v2</c>.</summary>
    public string Protocol { get; set; } = "v1";

    public bool Enabled { get; set; }

    /// <summary><c>disconnected</c> | <c>connecting</c> | <c>connected</c> | <c>error</c>.</summary>
    public string Status { get; set; } = "disconnected";

    public DateTimeOffset CreatedAt { get; set; }
}
