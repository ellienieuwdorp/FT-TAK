namespace FrostTak.Application.Ports;

/// <summary>
/// Verifies TAK client <c>&lt;auth&gt;</c> credentials against the Identity
/// context. The streaming transports call this when a client presents
/// username/password on the CoT socket.
/// </summary>
public interface IAuthVerifier
{
    Task<bool> VerifyAsync(string username, string password, CancellationToken ct);
}
