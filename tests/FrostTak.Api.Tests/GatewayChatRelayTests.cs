using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FrostTak.Api.Security;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;
using FrostTak.Domain.Gateways;
using FrostTak.Domain.Meshtastic;
using FrostTak.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// End-to-end mesh chat relay: a gateway's local channel index is translated
/// by shared FrostTak channel identity, duplicate mesh packets bridge once,
/// and radio delivery evidence advances monotonically. These exercise the
/// real HTTP endpoints + hosted GatewayChatRelayService, not just helpers.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class GatewayChatRelayTests(OtsParityFixture fx)
{
    private sealed record GatewayRef(string Id, string ApiKey);

    [Fact]
    public async Task Mesh_chat_relays_by_channel_identity_across_different_indices()
    {
        var a = await CreateGatewayAsync("RelayA", 0, "Cyan");
        var b = await CreateGatewayAsync("RelayB", 2, "Cyan");
        try
        {
            var first = await SendInboundAsync(a, 0, "hello across meshes", "relay-packet-1", "!a4c138b4");
            Assert.True(first.GetProperty("bridged").GetBoolean(), first.ToString());

            var item = await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == "hello across meshes");
            Assert.Equal(2, item.GetProperty("index").GetInt32());
            Assert.Equal("Cyan", item.GetProperty("channel").GetString());
            Assert.Equal("MESH-AL1", item.GetProperty("senderCallsign").GetString());
            Assert.DoesNotContain(await PollChatAsync(a), m => m.GetProperty("text").GetString() == "hello across meshes");

            // A retransmitted mesh packet must return the original result and
            // must not produce a second CoT / second outbound queue row.
            var duplicate = await SendInboundAsync(a, 0, "hello across meshes", "relay-packet-1", "!a4c138b4");
            Assert.Equal(first.GetProperty("cotUid").GetString(), duplicate.GetProperty("cotUid").GetString());
            await Task.Delay(250);
            Assert.Single(await PollChatAsync(b), m => m.GetProperty("text").GetString() == "hello across meshes");
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Different_channel_does_not_relay_but_shared_channel_does()
    {
        var a = await CreateGatewayAsync("RelayScopeA", 0, "Cyan");
        var other = await CreateGatewayAsync("RelayScopeOther", 2, "Green");
        var shared = await CreateGatewayAsync("RelayScopeShared", 5, "cyan"); // RBAC channel identity is case-insensitive
        try
        {
            await SendInboundAsync(a, 0, "cyan only", "relay-scope-1", "!a4c138b5");
            var item = await WaitForChatAsync(shared, m => m.GetProperty("text").GetString() == "cyan only");
            Assert.Equal(5, item.GetProperty("index").GetInt32());
            await Task.Delay(250);
            Assert.DoesNotContain(await PollChatAsync(other), m => m.GetProperty("text").GetString() == "cyan only");
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(other);
            await DeleteGatewayAsync(shared);
        }
    }

    [Fact]
    public async Task Web_chat_broadcasts_to_every_outbound_binding()
    {
        var a = await CreateGatewayAsync("RelayWebA", 0, "Cyan");
        var b = await CreateGatewayAsync("RelayWebB", 3, "Cyan");
        try
        {
            var text = "web relay " + Guid.NewGuid().ToString("N");
            using var response = await AdminRequestAsync(HttpMethod.Post, "/api/chat",
                JsonBody(new { text }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var ia = await WaitForChatAsync(a, m => m.GetProperty("text").GetString() == text);
            var ib = await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == text);
            Assert.Equal(0, ia.GetProperty("index").GetInt32());
            Assert.Equal(3, ib.GetProperty("index").GetInt32());
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Direct_messages_are_not_broadcast_to_meshes()
    {
        var b = await CreateGatewayAsync("RelayDm", 1, "Cyan");
        try
        {
            var dm = "private dm " + Guid.NewGuid().ToString("N");
            using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/chat",
                       JsonBody(new { text = dm, to = "recipient", toUid = "ANDROID-RECIPIENT" })))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // A following broadcast is a positive control that the relay is
            // alive; processing is ordered, so the DM would already be queued
            // too if it were incorrectly treated as broadcast.
            var broadcast = "public followup " + Guid.NewGuid().ToString("N");
            using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/chat", JsonBody(new { text = broadcast })))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == broadcast);
            Assert.DoesNotContain(await PollChatAsync(b), m => m.GetProperty("text").GetString() == dm);
        }
        finally
        {
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Forged_channel_tag_from_raw_cot_does_not_reach_mesh()
    {
        var b = await CreateGatewayAsync("RelayTrust", 1, "Cyan");
        try
        {
            var forged = "forged channel " + Guid.NewGuid().ToString("N");
            var xml = $"""
                <event version="2.0" uid="forged-{Guid.NewGuid():N}" type="b-t-f" how="h-g-i-g-o"
                       time="2026-01-01T00:00:00Z" start="2026-01-01T00:00:00Z" stale="2027-01-01T00:00:00Z">
                  <point lat="0" lon="0" hae="0" ce="9999999" le="9999999"/>
                  <detail>
                    <__chat chatroom="All Chat Rooms" id="All Chat Rooms" senderCallsign="attacker">
                      <chatgrp uid0="attacker" uid1="All Chat Rooms" id="All Chat Rooms"/>
                    </__chat>
                    <link uid="attacker" type="a-f-G-U-C" relation="p-p"/>
                    <remarks source="BAO.F.ATAK.attacker" to="All Chat Rooms">{forged}</remarks>
                    <fttak_channel name="Cyan"/>
                  </detail>
                </event>
                """;
            using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/cot",
                       new StringContent(xml, new MediaTypeHeaderValue("application/xml"))))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var broadcast = "trusted broadcast " + Guid.NewGuid().ToString("N");
            using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/chat", JsonBody(new { text = broadcast })))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == broadcast);
            Assert.DoesNotContain(await PollChatAsync(b), m => m.GetProperty("text").GetString() == forged);
        }
        finally
        {
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Radio_nak_is_not_overwritten_by_late_daemon_ack()
    {
        var b = await CreateGatewayAsync("RelayDelivery", 2, "Cyan");
        try
        {
            var text = "delivery race " + Guid.NewGuid().ToString("N");
            using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/chat", JsonBody(new { text })))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var item = await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == text);
            var id = item.GetProperty("id").GetString()!;

            using (var nak = await GatewayRequestAsync(b, HttpMethod.Post, "/api/gateways/chat/delivery",
                       JsonBody(new { results = new[] { new { id, ack = false, reason = "no route" } } })))
            {
                Assert.Equal(HttpStatusCode.OK, nak.StatusCode);
            }

            using (var ack = await GatewayRequestAsync(b, HttpMethod.Post, "/api/gateways/chat/ack",
                       JsonBody(new { ids = new[] { id } })))
            {
                Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
            }

            var row = Assert.Single(await AdminQueueAsync(b.Id), r => r.GetProperty("id").GetString() == id);
            Assert.Equal("failed", row.GetProperty("status").GetString());
            Assert.Equal("no route", row.GetProperty("failureReason").GetString());

            // A later confirmed ACK is stronger evidence and may upgrade the
            // failure; a subsequent late NAK must not downgrade that ACK.
            using (var ack = await GatewayRequestAsync(b, HttpMethod.Post, "/api/gateways/chat/delivery",
                       JsonBody(new { results = new[] { new { id, ack = true } } })))
            {
                Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
            }

            using (var lateNak = await GatewayRequestAsync(b, HttpMethod.Post, "/api/gateways/chat/delivery",
                       JsonBody(new { results = new[] { new { id, ack = false, reason = "late nak" } } })))
            {
                Assert.Equal(HttpStatusCode.OK, lateNak.StatusCode);
            }

            row = Assert.Single(await AdminQueueAsync(b.Id), r => r.GetProperty("id").GetString() == id);
            Assert.Equal("acked", row.GetProperty("status").GetString());
            Assert.Null(row.GetProperty("failureReason").GetString());
        }
        finally
        {
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Gateway_role_round_trips_and_normalizes()
    {
        using (var response = await AdminRequestAsync(HttpMethod.Post, "/api/gateways", JsonBody(new
        {
            name = "RoleTower",
            type = "meshtastic",
            role = "tower",
            config = new
            {
                connection = "tcp", tcpHost = "127.0.0.1", tcpPort = 4403,
                chatEnabled = true, meshChannels = Array.Empty<object>(),
            },
        })))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var created = doc.RootElement.GetProperty("gateway");
            Assert.Equal("tower", created.GetProperty("role").GetString());
            var id = created.GetProperty("id").GetString()!;

            using (var update = await AdminRequestAsync(HttpMethod.Put, $"/api/gateways/{id}",
                       JsonBody(new { role = "mobile" })))
            {
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
                using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync());
                Assert.Equal("mobile", updated.RootElement.GetProperty("role").GetString());
            }

            using (var invalid = await AdminRequestAsync(HttpMethod.Put, $"/api/gateways/{id}",
                       JsonBody(new { role = "not-a-role" })))
            {
                Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
                using var normalized = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
                Assert.Equal("node", normalized.RootElement.GetProperty("role").GetString());
            }

            using var deleted = await AdminRequestAsync(HttpMethod.Delete, $"/api/gateways/{id}", null);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
    }

    [Fact]
    public async Task Fleet_health_reports_tower_relay_and_echo_counters()
    {
        var tower = await CreateGatewayAsync("HealthTower", 0, "Cyan", role: "tower");
        var leaf = await CreateGatewayAsync("HealthLeaf", 2, "Cyan");
        try
        {
            var text = "health " + Guid.NewGuid().ToString("N");
            await SendInboundAsync(tower, 0, text, "health-packet-1", "!a4c138b8");
            await WaitForChatAsync(leaf, m => m.GetProperty("text").GetString() == text);

            var echo = await SendInboundAsync(tower, 0, "MESH-AL1: " + text, "health-packet-2", "!b4c138b9");
            Assert.Equal("echo", echo.GetProperty("outcome").GetString());

            using var response = await AdminRequestAsync(HttpMethod.Get, "/api/gateways/fleet-health", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            var totals = doc.RootElement.GetProperty("totals");
            Assert.True(totals.GetProperty("towers").GetInt32() >= 1);
            Assert.True(totals.GetProperty("echoes24h").GetInt32() >= 1);
            Assert.True(totals.GetProperty("pending").GetInt32() >= 1);
            Assert.True(totals.GetProperty("nodesHeard").GetInt32() >= 1);

            var rows = doc.RootElement.GetProperty("gateways").EnumerateArray().ToList();
            var towerRow = rows.Single(r => r.GetProperty("id").GetString() == tower.Id);
            Assert.Equal("tower", towerRow.GetProperty("role").GetString());
            Assert.True(towerRow.GetProperty("inbound24h").GetInt32() >= 2);
            Assert.True(towerRow.GetProperty("echoes24h").GetInt32() >= 1);

            var leafRow = rows.Single(r => r.GetProperty("id").GetString() == leaf.Id);
            Assert.True(leafRow.GetProperty("pending").GetInt32() >= 1);
        }
        finally
        {
            await DeleteGatewayAsync(tower);
            await DeleteGatewayAsync(leaf);
        }
    }

    [Fact]
    public async Task Radio_echo_of_a_relay_is_not_bridged_or_queued_again()
    {
        var a = await CreateGatewayAsync("RelayEchoA", 0, "Cyan");
        var b = await CreateGatewayAsync("RelayEchoB", 2, "Cyan");
        try
        {
            var text = "echo " + Guid.NewGuid().ToString("N");
            var first = await SendInboundAsync(a, 0, text, "echo-packet-1", "!a4c138b6");
            Assert.True(first.GetProperty("bridged").GetBoolean(), first.ToString());
            await WaitForChatAsync(b, m => m.GetProperty("text").GetString() == text);

            // B's daemon transmits relayed chat as "<callsign>: <text>". A's
            // radio hears it (overlapping coverage) and reports it inbound.
            var echo = await SendInboundAsync(a, 0, "MESH-AL1: " + text, "echo-packet-2", "!b4c138b7");
            Assert.False(echo.GetProperty("bridged").GetBoolean(), echo.ToString());
            Assert.Equal("echo", echo.GetProperty("outcome").GetString());

            await Task.Delay(250);
            Assert.Single(await PollChatAsync(b), m => m.GetProperty("text").GetString() == text);
            Assert.DoesNotContain(await ChatAsync(), m => m.GetProperty("text").GetString() == "MESH-AL1: " + text);

            // Negative control: an UNPREFIXED repeat is a real message and must
            // still bridge (the guard only matches the relay's callsign prefix).
            var repeat = await SendInboundAsync(a, 0, text, "echo-packet-3", "!a4c138b6");
            Assert.True(repeat.GetProperty("bridged").GetBoolean(), repeat.ToString());
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Explicit_empty_channel_list_is_not_backfilled_from_fleet_defaults()
    {
        // Give the fleet a working default so a backfill would be observable.
        using (var defaults = await AdminRequestAsync(HttpMethod.Put, "/api/gateways/settings", JsonBody(new
        {
            autoUpdate = false,
            defaults = new
            {
                chatEnabled = true,
                meshChannels = new[] { new { index = 0, channel = "Cyan", relayIn = true, relayOut = true } },
            },
        })))
        {
            Assert.Equal(HttpStatusCode.OK, defaults.StatusCode);
        }

        var g = await CreateGatewayAsync("RelayNoChannels", 0, "Cyan", meshChannels: []);
        try
        {
            using var response = await GatewayRequestAsync(g, HttpMethod.Get, "/api/gateways/config", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            // Explicit [] means "relay nothing"; it must not inherit the fleet
            // default that the settings above just installed.
            Assert.Equal(0, doc.RootElement.GetProperty("config").GetProperty("meshChannels").GetArrayLength());
        }
        finally
        {
            await DeleteGatewayAsync(g);
            using var restore = await AdminRequestAsync(HttpMethod.Put, "/api/gateways/settings", JsonBody(new
            {
                autoUpdate = false,
                defaults = new { meshChannels = (object?)null },
            }));
        }
    }

    [Fact]
    public async Task Concurrent_reports_about_the_same_new_node_all_succeed()
    {
        var a = await CreateGatewayAsync("RaceNodeA", 0, "Cyan");
        var b = await CreateGatewayAsync("RaceNodeB", 2, "Cyan");
        try
        {
            // Both gateways (and several retransmits) can hear a brand-new node
            // at once. Node learning is a check-then-insert; without an atomic
            // claim every loser used to throw a duplicate-key 500 and the mesh
            // chat was lost even though the radio path was fine.
            var nodeId = "!c0ffee" + Guid.NewGuid().ToString("N")[..2];
            var sends = Enumerable.Range(0, 12).Select(i =>
                SendInboundRawAsync(i % 2 == 0 ? a : b, 0,
                    $"race {Guid.NewGuid():N}", $"race-{Guid.NewGuid():N}", nodeId)).ToList();

            var responses = await Task.WhenAll(sends);
            var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()));
            for (var i = 0; i < responses.Length; i++)
            {
                Assert.True(responses[i].StatusCode == HttpStatusCode.OK,
                    $"report {i} returned {(int)responses[i].StatusCode}: {bodies[i]}");
            }

            foreach (var response in responses)
            {
                response.Dispose();
            }

            using var nodes = await AdminRequestAsync(HttpMethod.Get, "/api/gateways/nodes", null);
            Assert.Equal(HttpStatusCode.OK, nodes.StatusCode);
            using var doc = JsonDocument.Parse(await nodes.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.EnumerateArray(),
                n => n.GetProperty("id").GetString() == nodeId);
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Malformed_mesh_channel_config_drops_instead_of_failing_inbound()
    {
        var g = await CreateGatewayAsync("RelayBadConfig", 0, "Cyan");
        try
        {
            // A hand-edited/legacy config can carry the binding list as an
            // object instead of an array. That must not 500 every report.
            using (var update = await AdminRequestAsync(HttpMethod.Put, $"/api/gateways/{g.Id}", JsonBody(new
            {
                config = new
                {
                    connection = "tcp", tcpHost = "127.0.0.1", tcpPort = 4403,
                    chatEnabled = true,
                    meshChannels = new { index = 0, channel = "Cyan", relayIn = true, relayOut = true },
                },
            })))
            {
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            }

            using var response = await SendInboundRawAsync(
                g, 0, "bad config", $"badcfg-{Guid.NewGuid():N}", "!a4c138c0");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("dropped:no-binding", doc.RootElement.GetProperty("outcome").GetString());
        }
        finally
        {
            await DeleteGatewayAsync(g);
        }
    }

    [Fact]
    public async Task Missing_channel_list_mirrors_the_daemon_index_zero_default()
    {
        // Neither the gateway nor the fleet has configured bindings. The
        // daemon decodes index 0 with its own hardcoded default, so the server
        // must resolve the same binding — otherwise every message it hears is
        // recorded as dropped:no-binding.
        using (var restore = await AdminRequestAsync(HttpMethod.Put, "/api/gateways/settings", JsonBody(new
        {
            autoUpdate = false,
            defaults = new { meshChannels = (object?)null },
        })))
        {
            Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        }

        using var created = await AdminRequestAsync(HttpMethod.Post, "/api/gateways", JsonBody(new
        {
            name = "RelayImplicitDefault",
            type = "meshtastic",
            config = new
            {
                connection = "tcp", tcpHost = "127.0.0.1", tcpPort = 4403,
                chatEnabled = true, meshChannels = (object?)null,
            },
        }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = createdDoc.RootElement.GetProperty("gateway").GetProperty("id").GetString()!;
        var apiKey = createdDoc.RootElement.GetProperty("apiKey").GetString()!;

        try
        {
            using (var response = await GatewayRequestAsync(new GatewayRef(id, apiKey), HttpMethod.Get,
                       "/api/gateways/config", null))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var bindings = doc.RootElement.GetProperty("config").GetProperty("meshChannels");
                Assert.Equal(1, bindings.GetArrayLength());
                Assert.Equal(0, bindings[0].GetProperty("index").GetInt32());
                Assert.Equal("Cyan", bindings[0].GetProperty("channel").GetString());
            }

            var report = await SendInboundAsync(new GatewayRef(id, apiKey), 0,
                "implicit default binding", $"implicit-{Guid.NewGuid():N}", "!a4c138d0");
            Assert.True(report.GetProperty("bridged").GetBoolean(), report.ToString());
        }
        finally
        {
            await DeleteGatewayAsync(new GatewayRef(id, apiKey));
        }
    }

    [Fact]
    public async Task Mesh_keys_endpoint_returns_every_server_held_psk()
    {
        var store = fx.Factory.Services.GetRequiredService<IAdminStore<MeshtasticChannel>>();
        var row = new MeshtasticChannel
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "RelayKeyChannel",
            Url = $"gateway-learned://test/{Guid.NewGuid():N}",
            Psk = "To7wq8Clo3mLL8iLSam9JagAoc0iihk4-pYSvvs5ffI=",
        };
        await store.AddAsync(row, CancellationToken.None);
        var g = await CreateGatewayAsync("RelayKeys", 0, "Cyan");
        try
        {
            using var response = await GatewayRequestAsync(g, HttpMethod.Get, "/api/gateways/mesh-keys", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.GetProperty("channels").EnumerateArray(), c =>
                c.GetProperty("name").GetString() == "RelayKeyChannel"
                && c.GetProperty("psk").GetString() == row.Psk);
        }
        finally
        {
            await DeleteGatewayAsync(g);
            await store.DeleteAsync(row.Id, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Inbound_message_audit_shows_cross_gateway_relay_outcome()
    {
        var a = await CreateGatewayAsync("ProofA", 0, "Cyan");
        var b = await CreateGatewayAsync("ProofB", 2, "Cyan");
        try
        {
            var sent = await SendInboundAsync(a, 0, "did this reach gateway B", "proof-packet-1", "!a4c138b4");
            Assert.True(sent.GetProperty("bridged").GetBoolean(), sent.ToString());

            // Wait for the relay fan-out to queue (and log) B's outbound copy —
            // asynchronous, same as the rest of the relay pipeline.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            JsonElement inboundRow = default;
            while (DateTime.UtcNow < deadline)
            {
                using var r = await AdminRequestAsync(HttpMethod.Get, $"/api/gateways/{a.Id}/messages?direction=inbound", null);
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                var row = doc.RootElement.EnumerateArray()
                    .FirstOrDefault(m => m.GetProperty("text").GetString() == "did this reach gateway B");
                if (row.ValueKind != JsonValueKind.Undefined
                    && row.TryGetProperty("relayedTo", out var relayed)
                    && relayed.ValueKind == JsonValueKind.Array
                    && relayed.EnumerateArray().Any(x => x.GetProperty("gatewayId").GetString() == b.Id))
                {
                    inboundRow = row.Clone();
                    break;
                }

                await Task.Delay(50);
            }

            Assert.True(inboundRow.ValueKind != JsonValueKind.Undefined,
                $"relayedTo for gateway {b.Id} did not appear within 5s");
            var relayedTo = inboundRow.GetProperty("relayedTo").EnumerateArray().ToList();
            Assert.Single(relayedTo);
            Assert.Equal(b.Id, relayedTo[0].GetProperty("gatewayId").GetString());
            Assert.Equal("ProofB", relayedTo[0].GetProperty("gatewayName").GetString());
            // Not yet delivered/acked in this test (the daemon side isn't
            // simulated) — proves the correlation exists, not the full chain.
            Assert.Equal(GatewayChatQueueStatus.Pending, relayedTo[0].GetProperty("outcome").GetString());

            // The outbound row itself carries no relayedTo (it IS one).
            using var outboundResponse = await AdminRequestAsync(
                HttpMethod.Get, $"/api/gateways/{b.Id}/messages?direction=outbound", null);
            using var outboundDoc = JsonDocument.Parse(await outboundResponse.Content.ReadAsStringAsync());
            var outboundRow = outboundDoc.RootElement.EnumerateArray()
                .First(m => m.GetProperty("text").GetString() == "did this reach gateway B");
            Assert.Equal(JsonValueKind.Null, outboundRow.GetProperty("relayedTo").ValueKind);
        }
        finally
        {
            await DeleteGatewayAsync(a);
            await DeleteGatewayAsync(b);
        }
    }

    [Fact]
    public async Task Mesh_keys_scoped_to_channels_the_gateway_is_granted()
    {
        var channelStore = fx.Factory.Services.GetRequiredService<IAdminStore<MeshtasticChannel>>();
        var granted = new MeshtasticChannel
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "GrantedChannel",
            Url = $"gateway-learned://test/{Guid.NewGuid():N}",
            Psk = "To7wq8Clo3mLL8iLSam9JagAoc0iihk4-pYSvvs5ffI=",
        };
        var ungranted = new MeshtasticChannel
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "UngrantedChannel",
            Url = $"gateway-learned://test/{Guid.NewGuid():N}",
            Psk = "zdomLL8iLSam9JagAoc0iihk4-pYSvvs5ffITo7wq8C=",
        };
        await channelStore.AddAsync(granted, CancellationToken.None);
        await channelStore.AddAsync(ungranted, CancellationToken.None);

        var g = await CreateGatewayAsync("ScopedMeshKeys", 0, "GrantedChannel");

        // An explicit grant drops this gateway's __ANON__ default-all fallback
        // (see GatewayAccess) — without it every unconfigured gateway already
        // reaches every channel, which would pass this test for the wrong reason.
        var userChannels = fx.Factory.Services.GetRequiredService<IAdminStore<UserChannel>>();
        var grant = new UserChannel
        {
            Id = Guid.NewGuid().ToString("N"),
            Username = $"gateway:{g.Id}",
            Channel = "GrantedChannel",
            CanIn = true,
            CanOut = true,
        };
        await userChannels.AddAsync(grant, CancellationToken.None);
        // ChannelRoutingService caches resolved sets; a direct store write
        // (bypassing the real admin grant endpoint) needs an explicit refresh.
        await fx.Factory.Services.GetRequiredService<IChannelRouting>().RefreshAsync();

        try
        {
            using var response = await GatewayRequestAsync(g, HttpMethod.Get, "/api/gateways/mesh-keys", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var names = doc.RootElement.GetProperty("channels").EnumerateArray()
                .Select(c => c.GetProperty("name").GetString())
                .ToList();
            Assert.Contains("GrantedChannel", names);
            Assert.DoesNotContain("UngrantedChannel", names);
        }
        finally
        {
            await DeleteGatewayAsync(g);
            await userChannels.DeleteAsync(grant.Id, CancellationToken.None);
            await channelStore.DeleteAsync(granted.Id, CancellationToken.None);
            await channelStore.DeleteAsync(ungranted.Id, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Legacy_zero_packet_id_does_not_discard_later_messages()
    {
        // Daemons before the MeshPacket.id parser fix reported "0" for every
        // frame. Idempotency on that value made all but the first message from
        // a node look like retransmissions; each must still bridge.
        var g = await CreateGatewayAsync("RelayZeroId", 0, "Cyan");
        try
        {
            var node = "!a4c138e0";
            var first = await SendInboundAsync(g, 0, "zero id message one", "0", node);
            var second = await SendInboundAsync(g, 0, "zero id message two", "0", node);
            Assert.True(first.GetProperty("bridged").GetBoolean(), first.ToString());
            Assert.True(second.GetProperty("bridged").GetBoolean(), second.ToString());
        }
        finally
        {
            await DeleteGatewayAsync(g);
        }
    }

    [Fact]
    public async Task Inbound_frame_resolves_binding_via_radio_channel_name_when_index_is_unknown()
    {
        // A frame the gateway decrypted with a server-held key has no local
        // radio index (-1); only the Meshtastic channel NAME is known. The
        // server must map that name to the local index via the gateway's
        // reported radio channel list, then bind that index (case-insensitively).
        var g = await CreateGatewayAsync("RelayByName", 2, "Cyan");
        try
        {
            // Pretend the gateway's radio has index 2 bound to "KGGALPHA".
            var store = fx.Factory.Services.GetRequiredService<IAdminStore<Gateway>>();
            var gw = await store.GetAsync(g.Id, CancellationToken.None);
            Assert.NotNull(gw);
            gw!.StatusJson = "{\"channels\":[{\"index\":2,\"name\":\"KGGALPHA\"}]}";
            await store.UpdateAsync(gw, CancellationToken.None);

            using var response = await GatewayRequestAsync(g, HttpMethod.Post, "/api/gateways/inbound",
                JsonBody(new
                {
                    index = -1, text = "decrypted foreign frame", channel = "kggalpha",
                    nodeId = "!a4c138e1", shortName = "AL1", hasPos = false,
                    snr = 1.0, rssi = -90, hops = 1, messageType = "chat",
                    packetId = $"name-{Guid.NewGuid():N}",
                }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("bridged").GetBoolean(), doc.RootElement.ToString());
        }
        finally
        {
            await DeleteGatewayAsync(g);
        }
    }

    [Fact]
    public async Task Schema_audit_finds_nothing_missing_on_a_fresh_database()
    {
        var factory = fx.Factory.Services.GetRequiredService<IDbContextFactory<TakDbContext>>();
        var missing = await TakDbContext.FindMissingSchemaAsync(factory);
        Assert.Empty(missing);
    }

    private async Task<GatewayRef> CreateGatewayAsync(
        string name, int index, string channel, object[]? meshChannels = null, string? role = null)
    {
        using var response = await AdminRequestAsync(HttpMethod.Post, "/api/gateways", JsonBody(new
        {
            name,
            type = "meshtastic",
            role,
            config = new
            {
                connection = "tcp",
                tcpHost = "127.0.0.1",
                tcpPort = 4403,
                chatEnabled = true,
                meshChannels = meshChannels
                    ?? [new { index, channel, relayIn = true, relayOut = true }],
            },
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return new GatewayRef(
            doc.RootElement.GetProperty("gateway").GetProperty("id").GetString()!,
            doc.RootElement.GetProperty("apiKey").GetString()!);
    }

    private async Task DeleteGatewayAsync(GatewayRef gateway)
    {
        using var response = await AdminRequestAsync(HttpMethod.Delete, $"/api/gateways/{gateway.Id}", null);
        Assert.True(response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound,
            $"delete gateway returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement> SendInboundAsync(GatewayRef gateway, int index, string text, string packetId, string nodeId)
    {
        using var response = await SendInboundRawAsync(gateway, index, text, packetId, nodeId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private Task<HttpResponseMessage> SendInboundRawAsync(
        GatewayRef gateway, int index, string text, string packetId, string nodeId) =>
        GatewayRequestAsync(gateway, HttpMethod.Post, "/api/gateways/inbound", JsonBody(new
        {
            index,
            text,
            nodeId,
            shortName = "AL1",
            lat = 51.1,
            lon = 4.1,
            hasPos = true,
            snr = 5.5,
            rssi = -80,
            hops = 0,
            messageType = "chat",
            packetId,
        }));

    private async Task<List<JsonElement>> PollChatAsync(GatewayRef gateway)
    {
        using var response = await GatewayRequestAsync(gateway, HttpMethod.Get, "/api/gateways/chat", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<JsonElement> WaitForChatAsync(GatewayRef gateway, Func<JsonElement, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var match = (await PollChatAsync(gateway)).FirstOrDefault(predicate);
            if (match.ValueKind != JsonValueKind.Undefined)
            {
                return match;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException($"chat message did not arrive at gateway {gateway.Id} within 5s");
    }

    private async Task<List<JsonElement>> ChatAsync()
    {
        using var response = await AdminRequestAsync(HttpMethod.Get, "/api/chat?limit=1000", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<List<JsonElement>> AdminQueueAsync(string gatewayId)
    {
        using var response = await AdminRequestAsync(HttpMethod.Get, $"/api/gateways/{gatewayId}/chat-queue", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private Task<HttpResponseMessage> AdminRequestAsync(HttpMethod method, string path, StringContent? body)
    {
        var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fx.AdminToken);
        return fx.Client.SendAsync(request);
    }

    private Task<HttpResponseMessage> GatewayRequestAsync(GatewayRef gateway, HttpMethod method, string path, StringContent? body)
    {
        var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Add("X-API-Key", gateway.ApiKey);
        return fx.Client.SendAsync(request);
    }

    private static StringContent JsonBody(object value) =>
        new(JsonSerializer.Serialize(value), new MediaTypeHeaderValue("application/json"));
}
