using Microsoft.AspNetCore.SignalR;

namespace FrostTak.Api.Hubs;

/// <summary>
/// Realtime channel to the web TAK client. The server pushes <c>cot</c> frames
/// (new events) and <c>presence</c> updates; the map subscribes on load. Mirrors
/// the FT-ESS <c>EnergyHub</c> at <c>/hub/energy</c>.
/// </summary>
public sealed class CotHub : Hub;
