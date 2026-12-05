using FrostTak.Api.Security;
using FrostTak.Domain.Gateways;

namespace FrostTak.Api.Tests;

public class GatewayAccessTests
{
    private sealed class FakeRouting : IChannelRouting
    {
        public Dictionary<string, ChannelSet> ByUser = new(StringComparer.OrdinalIgnoreCase);
        public event Action? Changed;

        public ChannelSet Resolve(string? username) =>
            username is not null && ByUser.TryGetValue(username, out var s) ? s : AnonSet();

        public ChannelSet Resolve(string? username, string? deviceUid) => Resolve(username);
        public bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername) => true;
        public bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername, string? receiverDeviceUid) => true;
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;

        private static ChannelSet AnonSet() =>
            new(new HashSet<string> { ChannelRoutingService.Anon }, new HashSet<string> { ChannelRoutingService.Anon });
    }

    private static Gateway Gw(string id) => new() { Id = id, Type = "meshtastic" };

    private static MeshChannelBinding B(int index, string channel, bool relayIn, bool relayOut) =>
        new() { Index = index, Channel = channel, RelayIn = relayIn, RelayOut = relayOut };

    [Fact]
    public void Shared_in_out_channel_relays_between_gateways()
    {
        var access = new GatewayAccess(new FakeRouting());
        var source = Gw("gw1");
        var target = Gw("gw2");
        var sourceBindings = new List<MeshChannelBinding> { B(1, "Alpha", relayIn: true, relayOut: false) };
        var targetBindings = new List<MeshChannelBinding> { B(2, "Alpha", relayIn: false, relayOut: true) };

        // source OUT ∩ target IN on the shared channel
        Assert.True(access.CanPublish(source, sourceBindings, "Alpha"));
        Assert.True(access.CanReceive(target, targetBindings, "Alpha"));
        Assert.True(access.Reaches(["Alpha"], target, targetBindings));

        // cross-index mapping: gw1 idx1 -> "Alpha", gw2 idx2 -> "Alpha"
        Assert.Equal(1, sourceBindings[0].Index);
        Assert.Equal(2, targetBindings[0].Index);
    }

    [Fact]
    public void No_shared_channel_means_no_relay()
    {
        var access = new GatewayAccess(new FakeRouting());
        var source = Gw("gw1");
        var target = Gw("gw2");
        var sourceBindings = new List<MeshChannelBinding> { B(0, "Alpha", true, true) };
        var targetBindings = new List<MeshChannelBinding> { B(0, "Bravo", true, true) };

        Assert.False(access.Reaches(["Alpha"], target, targetBindings));
    }

    [Fact]
    public void Unconfigured_gateway_defaults_to_anon_all()
    {
        var access = new GatewayAccess(new FakeRouting());
        var target = Gw("gw2");
        // no bindings, no explicit grants -> __ANON__ default all
        Assert.True(access.CanReceive(target, [], "Anything"));
        Assert.True(access.CanPublish(target, [], "Anything"));
    }

    [Fact]
    public void Explicit_restriction_removes_anon_fallback()
    {
        var routing = new FakeRouting();
        routing.ByUser["gateway:gw2"] = new ChannelSet(
            new HashSet<string> { "OnlyThis" }, new HashSet<string> { "OnlyThis" });
        var access = new GatewayAccess(routing);
        var target = Gw("gw2");

        Assert.True(access.CanReceive(target, [], "OnlyThis"));
        // not explicitly granted + no __ANON__ + no binding -> can't receive
        Assert.False(access.CanReceive(target, [], "Other"));
    }

    [Fact]
    public void Shared_group_grants_are_honoured_for_gateway_principal()
    {
        var routing = new FakeRouting();
        // ChannelRoutingService would materialize group inheritance; here we
        // assert GatewayAccess reads whatever the routing resolves for gateway:<id>.
        routing.ByUser["gateway:gw1"] = new ChannelSet(
            new HashSet<string> { "TeamA" }, new HashSet<string> { "TeamA" });
        var access = new GatewayAccess(routing);
        var source = Gw("gw1");

        Assert.True(access.CanPublish(source, [], "TeamA"));
        Assert.Equal("gateway:gw1", GatewayAccess.Principal("gw1"));
    }
}
