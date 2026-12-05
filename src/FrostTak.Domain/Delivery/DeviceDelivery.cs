namespace FrostTak.Domain.Delivery;

/// <summary>
/// A receipt: the last version of one pushed item (data package, APK, device
/// profile entry) that a specific EUD was actually sent, recorded by the
/// connection-profile handler. Lets a reconnect skip re-sending anything whose
/// version hasn't changed since the device's last receipt, instead of relying
/// solely on ATAK's own (client-reported, resettable) <c>syncSecago</c> window.
/// One row per (EudUid, ItemType, ItemKey), upserted on every connection.
/// </summary>
public sealed class DeviceDelivery
{
    public string Id { get; set; } = "";

    public string EudUid { get; set; } = "";

    /// <summary><c>"datapackage"</c>, <c>"apk"</c>, or <c>"profile"</c>.</summary>
    public string ItemType { get; set; } = "";

    /// <summary>The item's own Id (DataPackage/ProductPackage/DeviceProfile).</summary>
    public string ItemKey { get; set; } = "";

    /// <summary>Hash (packages/APKs) or PublishTime ISO string (profiles) at the time it was sent.</summary>
    public string Version { get; set; } = "";

    public DateTimeOffset DeliveredAt { get; set; }
}
