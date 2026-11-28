using FrostTak.Domain.Cot;

namespace FrostTak.Application.Messaging;

/// <summary>
/// Converts between a domain <see cref="CotEvent"/> and the TAK Protocol v1
/// <c>TakMessage</c> protobuf payload (unframed — framing is
/// <see cref="TakFraming"/>'s job). Implemented in Infrastructure over the
/// generated protobuf types.
/// </summary>
public interface ITakProtocolCodec
{
    /// <summary>Domain event → <c>TakMessage</c> protobuf bytes (no 0xbf frame).</summary>
    byte[] EncodeTakMessage(CotEvent evt);

    /// <summary>
    /// <c>TakMessage</c> protobuf bytes → domain event, reconstructing a valid
    /// <c>&lt;event&gt;</c> <see cref="CotEvent.RawXml"/> so the event can still
    /// be fanned out to XML-only clients. Returns null if the message carries no
    /// CoT event (e.g. a control-only frame).
    /// </summary>
    CotEvent? DecodeTakMessage(byte[] payload);
}
