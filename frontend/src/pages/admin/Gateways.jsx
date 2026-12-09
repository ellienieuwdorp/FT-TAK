// CoT Gateways: remotely-managed edge daemons that bridge an external source
// (first type: Meshtastic radio) into FT-TAK as CoT. Create one here → it mints
// a dedicated API key and a one-shot `curl … | sudo sh` install command; the
// daemon then registers, heartbeats, and polls its config (connection mode,
// device path, channel, …) which you edit below. See docs/cot-gateway.md.
//   GET    /api/gateways
//   POST   /api/gateways   { name, type }  → { gateway, apiKey (once), installCommand }
//   PUT    /api/gateways/{id}  { name?, enabled?, config? }
//   DELETE /api/gateways/{id}

import { memo, useCallback, useEffect, useMemo, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getGateways, createGateway, updateGateway, deleteGateway,
  getGatewayReleases, scanGatewayReleases, setGatewaySettings, upgradeGateways, reinstallGateway, refreshGateway,
  restartGatewayService, restartGatewayHost, getGatewayLog, getGatewayChatQueue,
  killGatewayChatQueueItem, clearGatewayChatQueueBacklog, getAllChannels, getGatewayMessages,
  getGatewayFleetHealth,
} from '../../api.js';
import { relativeTime } from '../../format.js';
import { GatewayAllLogsModal, GatewayAllQueuesModal } from '../../components/GatewayFleetViews.jsx';

const TYPES = [{ value: 'meshtastic', label: 'Meshtastic' }];

// Standard ATAK team colors + roles for the gateway's CoT __group.
const TEAM_OPTIONS = ['Cyan', 'Green', 'Red', 'Blue', 'Dark Blue', 'Magenta', 'White', 'Maroon',
  'Purple', 'Dark Green', 'Orange', 'Brown', 'Yellow', 'Teal'].map((t) => ({ value: t, label: t }));
const ROLE_OPTIONS = ['Team Member', 'Team Lead', 'HQ', 'Sniper', 'Medic', 'Forward Observer', 'RTO', 'K9']
  .map((r) => ({ value: r, label: r }));
// Deployment role in the mesh-extension topology (informational — relay
// policy always comes from channel bindings, a role never opens/closes one).
// Distinct from ROLE_OPTIONS above, which is the ATAK __group role.
const GATEWAY_ROLE_OPTIONS = [
  { value: 'node', label: 'Node (generic leaf bridge)' },
  { value: 'tower', label: 'Tower (fixed high-site relay)' },
  { value: 'relay', label: 'Relay (fixed, not primary)' },
  { value: 'mobile', label: 'Mobile (vehicle/portable)' },
];

// A color swatch per FrostTak channel name — most of this app's channels are
// literally named after team colors (Cyan, Red, …), so those get their real
// color; anything else (a system channel like "_ADS-B_", a custom name) gets
// a stable hash-derived hue so it's at least visually distinguishable and
// consistent across reloads.
const KNOWN_CHANNEL_COLORS = {
  cyan: '#22d3ee', green: '#22c55e', red: '#ef4444', blue: '#3b82f6', darkblue: '#1e3a8a',
  magenta: '#d946ef', white: '#e5e7eb', maroon: '#7f1d1d', purple: '#a855f7', darkgreen: '#166534',
  orange: '#f97316', brown: '#92400e', yellow: '#eab308', teal: '#14b8a6',
};
function channelColor(name) {
  const key = String(name || '').trim().toLowerCase().replace(/[\s_-]+/g, '');
  if (!key) return 'var(--text-dim, #6b7280)';
  if (KNOWN_CHANNEL_COLORS[key]) return KNOWN_CHANNEL_COLORS[key];
  let hash = 0;
  for (let i = 0; i < key.length; i++) hash = (hash * 31 + key.charCodeAt(i)) >>> 0;
  return `hsl(${hash % 360} 65% 55%)`;
}
function ChannelSwatch({ name }) {
  return (
    <span style={{
      display: 'inline-block', width: 10, height: 10, borderRadius: '50%',
      background: channelColor(name), marginRight: 6, flexShrink: 0,
    }} />
  );
}

// Message-outcome / queue-status → chip style + label. Delivery proof reads as a
// progression: pending (grey) → delivered (daemon put it on the radio, warning)
// → acked (mesh confirmed, ok). bridged = inbound crossed to CoT; dropped:* /
// failed = didn't make it (fault). Keeps "did it make it?" legible at a glance.
const OUTCOME_STYLE = {
  acked: { cls: 'chip--ok', label: 'acked (mesh)' },
  bridged: { cls: 'chip--ok', label: 'bridged' },
  delivered: { cls: 'chip--warn', label: 'on radio' },
  pending: { cls: 'chip--off', label: 'pending' },
  failed: { cls: 'chip--fault', label: 'failed' },
  echo: { cls: 'chip--off', label: 'echo (not re-bridged)' },
};
function outcomeChip(outcome) {
  if (!outcome) return { cls: 'chip--off', label: '—' };
  if (outcome.startsWith('dropped:')) return { cls: 'chip--fault', label: outcome.replace('dropped:', 'dropped · ') };
  if (outcome.startsWith('nak')) return { cls: 'chip--fault', label: outcome };
  return OUTCOME_STYLE[outcome] || { cls: 'chip--off', label: outcome };
}

// Maps the daemon's generic field-number radio config (see
// meshtastic.DecodeUnknown in ft-cot-gateway) to readable names, against the
// real Meshtastic Config/ModuleConfig schema (meshtastic/protobufs). Only the
// top-level oneof + each sub-message's direct fields are named — anything
// nested deeper (e.g. mqtt's map_report_settings) stays as "field_N".
const REGION_CODE = {
  0: 'UNSET', 1: 'US', 2: 'EU_433', 3: 'EU_868', 4: 'CN', 5: 'JP', 6: 'ANZ', 7: 'KR', 8: 'TW', 9: 'RU',
  10: 'IN', 11: 'NZ_865', 12: 'TH', 13: 'LORA_24', 14: 'UA_433', 15: 'UA_868', 16: 'MY_433', 17: 'MY_919',
  18: 'SG_923', 19: 'PH_433', 20: 'PH_868', 21: 'PH_915', 22: 'ANZ_433', 23: 'KZ_433', 24: 'KZ_863',
  25: 'NP_865', 26: 'BR_902', 27: 'ITU1_2M', 28: 'ITU2_2M', 29: 'EU_866', 30: 'EU_874', 31: 'EU_917',
  32: 'EU_N_868', 33: 'ITU3_2M', 34: 'ITU1_70CM', 35: 'ITU2_70CM', 36: 'ITU3_70CM', 37: 'ITU2_125CM',
};
const MODEM_PRESET = {
  0: 'LONG_FAST', 1: 'LONG_SLOW', 2: 'VERY_LONG_SLOW', 3: 'MEDIUM_SLOW', 4: 'MEDIUM_FAST', 5: 'SHORT_SLOW',
  6: 'SHORT_FAST', 7: 'LONG_MODERATE', 8: 'SHORT_TURBO', 9: 'LONG_TURBO', 10: 'LITE_FAST', 11: 'LITE_SLOW',
  12: 'NARROW_FAST', 13: 'NARROW_SLOW', 14: 'TINY_FAST', 15: 'TINY_SLOW', 16: 'MEDIUM_TURBO',
};
const CONFIG_SCHEMA = {
  1: { name: 'device', fields: { 1: 'role', 2: 'serialEnabled', 4: 'buttonGpio', 5: 'buzzerGpio', 6: 'rebroadcastMode', 7: 'nodeInfoBroadcastSecs', 8: 'doubleTapAsButtonPress', 9: 'isManaged', 10: 'disableTripleClick', 11: 'tzdef', 12: 'ledHeartbeatDisabled', 13: 'buzzerMode' } },
  2: { name: 'position', fields: { 1: 'positionBroadcastSecs', 2: 'positionBroadcastSmartEnabled', 3: 'fixedPosition', 4: 'gpsEnabled', 5: 'gpsUpdateInterval', 6: 'gpsAttemptTime', 7: 'positionFlags', 8: 'rxGpio', 9: 'txGpio', 10: 'broadcastSmartMinimumDistance', 11: 'broadcastSmartMinimumIntervalSecs', 12: 'gpsEnGpio', 13: 'gpsMode' } },
  3: { name: 'power', fields: { 1: 'isPowerSaving', 2: 'onBatteryShutdownAfterSecs', 3: 'adcMultiplierOverride', 4: 'waitBluetoothSecs', 6: 'sdsSecs', 7: 'lsSecs', 8: 'minWakeSecs', 9: 'deviceBatteryInaAddress', 32: 'powermonEnables' } },
  4: { name: 'network', fields: { 1: 'wifiEnabled', 3: 'wifiSsid', 4: 'wifiPsk', 5: 'ntpServer', 6: 'ethEnabled', 7: 'addressMode', 8: 'ipv4Config', 9: 'rsyslogServer', 10: 'enabledProtocols', 11: 'ipv6Enabled' } },
  5: { name: 'display', fields: { 1: 'screenOnSecs', 2: 'gpsFormat', 3: 'autoScreenCarouselSecs', 4: 'compassNorthTop', 5: 'flipScreen', 6: 'units', 7: 'oled', 8: 'displaymode', 9: 'headingBold', 10: 'wakeOnTapOrMotion', 11: 'compassOrientation', 12: 'use12hClock', 13: 'useLongNodeName', 14: 'enableMessageBubbles', 15: 'bearingsViewRadar', 16: 'radarFavoritesOnly' } },
  6: {
    name: 'lora',
    fields: { 1: 'usePreset', 2: 'modemPreset', 3: 'bandwidth', 4: 'spreadFactor', 5: 'codingRate', 6: 'frequencyOffset', 7: 'region', 8: 'hopLimit', 9: 'txEnabled', 10: 'txPower', 11: 'channelNum', 12: 'overrideDutyCycle', 13: 'sx126xRxBoostedGain', 14: 'overrideFrequency', 15: 'paFanDisabled', 103: 'ignoreIncoming', 104: 'ignoreMqtt', 105: 'configOkToMqtt', 106: 'femLnaMode', 107: 'serialHalOnly', 108: 'transparentMode' },
    enums: { 2: MODEM_PRESET, 7: REGION_CODE },
  },
  7: { name: 'bluetooth', fields: { 1: 'enabled', 2: 'mode', 3: 'fixedPin' } },
  8: { name: 'security', fields: { 1: 'publicKey', 2: 'privateKey', 3: 'adminKey', 4: 'isManaged', 5: 'serialEnabled', 6: 'debugLogApiEnabled', 8: 'adminChannelEnabled', 9: 'packetSignaturePolicy' } },
  9: { name: 'sessionkey', fields: {} },
  10: { name: 'deviceUi', fields: {} },
};
const MODULE_CONFIG_SCHEMA = {
  1: { name: 'mqtt', fields: { 1: 'enabled', 2: 'address', 3: 'username', 4: 'password', 5: 'encryptionEnabled', 6: 'jsonEnabled', 7: 'tlsEnabled', 8: 'root', 9: 'proxyToClientEnabled', 10: 'mapReportingEnabled', 11: 'mapReportSettings' } },
  2: { name: 'serial', fields: {} },
  3: { name: 'externalNotification', fields: { 1: 'enabled', 2: 'outputMs', 3: 'output', 4: 'active', 5: 'alertMessage', 6: 'alertBell', 7: 'usePwm', 8: 'outputVibra', 9: 'outputBuzzer', 10: 'alertMessageVibra', 11: 'alertMessageBuzzer', 12: 'alertBellVibra', 13: 'alertBellBuzzer', 14: 'nagTimeout', 15: 'useI2sAsBuzzer' } },
  4: { name: 'storeForward', fields: {} },
  5: { name: 'rangeTest', fields: {} },
  6: { name: 'telemetry', fields: { 1: 'deviceUpdateInterval', 2: 'environmentUpdateInterval', 3: 'environmentMeasurementEnabled', 4: 'environmentScreenEnabled', 5: 'environmentDisplayFahrenheit', 6: 'airQualityEnabled', 7: 'airQualityInterval', 8: 'powerMeasurementEnabled', 9: 'powerUpdateInterval', 10: 'powerScreenEnabled', 11: 'healthMeasurementEnabled', 12: 'healthUpdateInterval', 13: 'healthScreenEnabled', 14: 'deviceTelemetryEnabled', 15: 'airQualityScreenEnabled' } },
  7: { name: 'cannedMessage', fields: {} },
  8: { name: 'audio', fields: {} },
  9: { name: 'remoteHardware', fields: {} },
  10: { name: 'neighborInfo', fields: {} },
  11: { name: 'ambientLighting', fields: { 1: 'ledState', 2: 'current', 3: 'red', 4: 'green', 5: 'blue' } },
  12: { name: 'detectionSensor', fields: { 1: 'enabled', 2: 'minimumBroadcastSecs', 3: 'stateBroadcastSecs', 4: 'sendBell', 5: 'name', 6: 'monitorPin', 7: 'detectionTriggerType', 8: 'usePullup' } },
  13: { name: 'paxcounter', fields: {} },
  14: { name: 'statusmessage', fields: {} },
  15: { name: 'trafficManagement', fields: {} },
  16: { name: 'tak', fields: {} },
  17: { name: 'meshBeacon', fields: {} },
};

function describeSection(schemaEntry, section) {
  if (typeof section !== 'object' || section === null || Array.isArray(section)) return section;
  const out = {};
  for (const [k, v] of Object.entries(section)) {
    const name = schemaEntry?.fields?.[k] || `field_${k}`;
    const enumMap = schemaEntry?.enums?.[k];
    out[name] = enumMap && typeof v === 'number' ? `${enumMap[v] ?? '?'} (${v})` : v;
  }
  return out;
}

function describeRadioConfig(raw) {
  if (!raw || typeof raw !== 'object') return raw;
  const describeTop = (schemaMap, topObj) => {
    if (typeof topObj !== 'object' || topObj === null) return topObj;
    const out = {};
    for (const [k, v] of Object.entries(topObj)) {
      const entry = schemaMap[k];
      out[entry?.name || `field_${k}`] = describeSection(entry, v);
    }
    return out;
  };
  return { config: describeTop(CONFIG_SCHEMA, raw.config), moduleConfig: describeTop(MODULE_CONFIG_SCHEMA, raw.moduleConfig) };
}

const HEALTH_COLOR = {
  online: 'var(--status-ok, #35c3b0)',
  degraded: 'var(--status-warning, #e0a030)',
  offline: 'var(--status-fault, #ef4444)',
};

// Default remotely-managed config for a Meshtastic gateway (mirrors the daemon's
// own defaults and docs/cot-gateway.md). Edited per-gateway below. Connection
// details + lat/lon are always concrete; everything else is blank ('' = no
// override, inherit the fleet default, which itself falls back to a hardcoded
// literal server-side — see GatewayEndpoints.ResolveMeshConfig).
const MESH_DEFAULT = {
  connection: 'usb',
  devicePath: '',
  tcpHost: '',
  tcpPort: 4403,
  channel: '',
  chatEnabled: '',
  debug: '',
  // Per-channel-index <-> FrostTak-channel bindings: [{ index, channel, relayIn, relayOut }].
  // Empty = inherit (fleet defaults inherit the daemon's own hardcoded single-channel default).
  meshChannels: [],
  callsignPrefix: '',
  groupName: '',
  groupRole: '',
  staleSeconds: '',
  heartbeatSeconds: '',
  configPollSeconds: '',
  lat: '',
  lon: '',
};

// '' is the inherit sentinel for every nullable field below; boolean fields
// (chatEnabled) are additionally encoded as 'on'/'off' since <select> needs a
// string value.
const toFormBool = (v) => (v === true ? 'on' : v === false ? 'off' : '');
const fromFormBool = (v) => (v === 'on' ? true : v === 'off' ? false : null);
const toFormVal = (v) => (v === null || v === undefined ? '' : String(v));
const fromFormStr = (v) => (v === '' || v == null ? null : v);
const fromFormNum = (v) => (v === '' || v == null ? null : Number(v));

// Converts the server's {chatEnabled, meshChannels, ...} JSON (real types,
// null = unset) into the form's blank-string-sentinel encoding. Only covers
// the inheritable fields — callers merge this over connection/devicePath/etc.
const defaultsToForm = (d) => ({
  chatEnabled: toFormBool(d?.chatEnabled),
  debug: toFormBool(d?.debug),
  meshChannels: d?.meshChannels || [],
  callsignPrefix: toFormVal(d?.callsignPrefix),
  groupName: toFormVal(d?.groupName),
  groupRole: toFormVal(d?.groupRole),
  staleSeconds: toFormVal(d?.staleSeconds),
  heartbeatSeconds: toFormVal(d?.heartbeatSeconds),
  configPollSeconds: toFormVal(d?.configPollSeconds),
});

function copy(text) {
  try { navigator.clipboard?.writeText(text); } catch { /* insecure context */ }
}

// A single "helicopter view" stat tile: big number + label, optionally tinted
// (fault/warn) when the value itself signals something needs attention.
function FleetStat({ label, value, tone, title }) {
  const color = tone === 'fault' ? 'var(--status-fault, #ef4444)'
    : tone === 'warn' ? 'var(--status-warning, #e0a030)'
    : tone === 'ok' ? 'var(--status-ok, #35c3b0)'
    : undefined;
  return (
    <div title={title} style={{ minWidth: 92 }}>
      <div style={{ fontSize: 22, fontWeight: 600, color, lineHeight: 1.1 }}>{value}</div>
      <div className="panel__note" style={{ margin: '2px 0 0' }}>{label}</div>
    </div>
  );
}

function HealthDot({ health }) {
  return (
    <span style={{ display: 'inline-flex', alignItems: 'center', gap: 7 }}>
      <span style={{
        width: 9, height: 9, borderRadius: '50%',
        background: HEALTH_COLOR[health] || 'var(--status-fault, #ef4444)',
        boxShadow: health === 'online' ? `0 0 6px ${HEALTH_COLOR.online}` : 'none',
      }} />
      {health || 'unknown'}
    </span>
  );
}

// Shared field block for the fields a gateway may leave blank ('') to inherit
// a value from somewhere else — the fleet defaults (per-gateway Configure
// panel) or the hardcoded fallback (the Fleet defaults panel itself).
function InheritableMeshFields({ values, onChange, placeholders, inheritLabel }) {
  const set = (k) => (v) => onChange(k, v);
  const inheritOpt = { value: '', label: inheritLabel(placeholders.chatEnabled) };
  return (
    <>
      <SelectField label="Chat relay (mesh text <-> FrostTak GeoChat)" value={values.chatEnabled} onChange={set('chatEnabled')}
        options={[inheritOpt, { value: 'on', label: 'On' }, { value: 'off', label: 'Off' }]} />
      <SelectField label="Debug-log every decoded mesh frame" value={values.debug} onChange={set('debug')}
        options={[{ value: '', label: inheritLabel(placeholders.debug) }, { value: 'on', label: 'On' }, { value: 'off', label: 'Off' }]} />
      <Field label="Callsign prefix" value={values.callsignPrefix} onChange={set('callsignPrefix')}
        placeholder={inheritLabel(placeholders.callsignPrefix)} />
      <SelectField label="Team / group name" value={values.groupName} onChange={set('groupName')}
        options={[{ value: '', label: inheritLabel(placeholders.groupName) }, ...TEAM_OPTIONS]} />
      <SelectField label="Group role" value={values.groupRole} onChange={set('groupRole')}
        options={[{ value: '', label: inheritLabel(placeholders.groupRole) }, ...ROLE_OPTIONS]} />
      <Field label="CoT stale (seconds)" value={values.staleSeconds} onChange={set('staleSeconds')}
        placeholder={inheritLabel(placeholders.staleSeconds)} />
      <Field label="Heartbeat (seconds)" value={values.heartbeatSeconds} onChange={set('heartbeatSeconds')}
        placeholder={inheritLabel(placeholders.heartbeatSeconds)} />
      <Field label="Config poll (seconds)" value={values.configPollSeconds} onChange={set('configPollSeconds')}
        placeholder={inheritLabel(placeholders.configPollSeconds)} />
    </>
  );
}

const EMPTY_BINDING = { index: 0, channel: '', relayIn: true, relayOut: true };

// Per-channel-index <-> FrostTak-channel bindings: replaces the old single
// fleet-wide TX index / RX room pair. Each row says "mesh channel index N
// carries FrostTak channel X" and independently controls each direction —
// so an admin can bind index 1 to "Cyan" both ways, bind index 2 to "Red"
// IN-only, and leave index 3 unbound (never relayed) at a single gateway.
// indexOptions, when given (the gateway's own pulled Meshtastic channels),
// turns the index field into a picker instead of a raw number.
function MeshChannelsEditor({ value, onChange, indexOptions, channelNames, emptyHint }) {
  const rows = value || [];
  const setRow = (i, patch) => onChange(rows.map((r, idx) => (idx === i ? { ...r, ...patch } : r)));
  const removeRow = (i) => onChange(rows.filter((_, idx) => idx !== i));
  const addRow = () => {
    const usedIndexes = new Set(rows.map((r) => r.index));
    let next = 0;
    while (usedIndexes.has(next)) next += 1;
    onChange([...rows, { ...EMPTY_BINDING, index: next }]);
  };

  return (
    <div className="field field--wide">
      <span className="field__label">Mesh channel bindings (index ↔ FrostTak channel)</span>
      {rows.length === 0 && <p className="panel__note" style={{ margin: '4px 0' }}>{emptyHint}</p>}
      {rows.map((row, i) => (
        <div key={i} style={{ display: 'flex', gap: 8, alignItems: 'center', margin: '4px 0', flexWrap: 'wrap' }}>
          {indexOptions?.length ? (
            <select className="field__select" style={{ width: 170 }} value={String(row.index)}
              onChange={(e) => setRow(i, { index: Number(e.target.value) })}>
              {indexOptions.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
            </select>
          ) : (
            <input className="field__input" style={{ width: 70 }} type="number" min="0" max="7" value={row.index}
              onChange={(e) => setRow(i, { index: Number(e.target.value) })} />
          )}
          <span style={{ display: 'inline-flex', alignItems: 'center' }}>
            <ChannelSwatch name={row.channel} />
            <select className="field__select" style={{ width: 160 }} value={row.channel}
              onChange={(e) => setRow(i, { channel: e.target.value })}>
              <option value="">— choose channel —</option>
              {channelNames?.map((n) => <option key={n} value={n}>{n}</option>)}
              {row.channel && !channelNames?.includes(row.channel) && <option value={row.channel}>{row.channel}</option>}
            </select>
          </span>
          <CheckField label="relay in" checked={!!row.relayIn} onChange={(v) => setRow(i, { relayIn: v })} />
          <CheckField label="relay out" checked={!!row.relayOut} onChange={(v) => setRow(i, { relayOut: v })} />
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeRow(i)}>Remove</button>
        </div>
      ))}
      <button type="button" className="btn btn--ghost btn--sm" onClick={addRow} style={{ marginTop: 4 }}>+ Add binding</button>
    </div>
  );
}

// The four Detail-panel tabs below are memoized and take only the minimal
// props each needs — NOT the whole `gateways`/`fleetHealth` state. Gateways()
// re-renders on every heartbeat push/poll (up to ~2/sec on a busy fleet,
// debounced but still frequent); without this boundary, whichever tab was
// open (e.g. "Chat queue") re-executed its full DataTable render on every one
// of those unrelated ticks, visible as flicker while the dialog was open.
const LogsTab = memo(function LogsTab({ gwLogText, gwLogMeta }) {
  return (
    <>
      <span className="panel__note" style={{ margin: 0 }}>Live daemon log the gateway streams up (newest first).</span>
      <pre style={{
        maxHeight: 340, overflow: 'auto', margin: 0, padding: 10, borderRadius: 6,
        background: 'rgba(0,0,0,0.35)', fontSize: 12, lineHeight: 1.45,
        whiteSpace: 'pre-wrap', wordBreak: 'break-word',
      }}>
        {gwLogText
          ? gwLogText.split('\n').reverse().join('\n')
          : (gwLogMeta && !gwLogMeta.exists
            ? 'No logs yet — this gateway hasn’t pushed any. It needs a log-streaming daemon (v0.3.0+); hit Upgrade and wait for its next push.'
            : 'Loading…')}
        {gwLogText && gwLogMeta?.truncated ? '\n— older output truncated (last 256 KB) —' : ''}
      </pre>
    </>
  );
});

const RadioConfigTab = memo(function RadioConfigTab({ radioConfig }) {
  // describeRadioConfig walks + relabels the whole structure — only worth
  // redoing when the underlying radio config itself actually changes.
  const described = useMemo(() => (radioConfig ? describeRadioConfig(radioConfig) : null), [radioConfig]);
  return (
    <>
      <span className="panel__note" style={{ margin: 0 }}>
        Raw Meshtastic node config, decoded generically by protobuf field number (not name) — for
        debugging. Hit Refresh to re-capture it.
      </span>
      <pre style={{
        maxHeight: 340, overflow: 'auto', margin: 0, padding: 10, borderRadius: 6,
        background: 'rgba(0,0,0,0.35)', fontSize: 12, lineHeight: 1.45,
        whiteSpace: 'pre-wrap', wordBreak: 'break-word',
      }}>
        {described ? JSON.stringify(described, null, 2) : 'No radio config captured yet — hit Refresh and wait for the next heartbeat.'}
      </pre>
    </>
  );
});

const ChatQueueTab = memo(function ChatQueueTab({ chatQueue, onKill, onClearBacklog }) {
  return (
    <>
      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
        <span className="panel__note" style={{ margin: 0 }}>
          FrostTak GeoChat queued for relay onto this gateway's mesh — durable server-side, so a message
          stays "pending" (and is redelivered) until the daemon confirms it actually reached the radio.
        </span>
        <span style={{ flex: 1 }} />
        <button type="button" className="btn btn--ghost btn--sm" onClick={onClearBacklog}>Clear pending</button>
      </div>
      <DataTable
        columns={[
          { key: 'status', header: 'Delivery', render: (m) => {
            const s = outcomeChip(m.status);
            return (
              <span className={`chip ${s.cls}`} title={m.failureReason || ''}>{s.label}</span>
            );
          } },
          { key: 'sender', header: 'From', render: (m) => m.senderCallsign },
          { key: 'text', header: 'Text', render: (m) => m.text },
          { key: 'channel', header: 'Channel', render: (m) => (
            <span style={{ display: 'inline-flex', alignItems: 'center' }}>
              <ChannelSwatch name={m.channel} />{m.channel || '—'}
            </span>
          ) },
          { key: 'index', header: 'Idx', render: (m) => m.index },
          { key: 'attempts', header: 'Tries', render: (m) => m.attempts },
          { key: 'enqueuedAt', header: 'Queued', render: (m) => relativeTime(m.enqueuedAt) },
          { key: 'ackedAt', header: 'Proof', render: (m) => (
            m.ackedAt ? `acked ${relativeTime(m.ackedAt)}`
              : m.deliveredAt ? `sent ${relativeTime(m.deliveredAt)}`
              : m.failureReason || '—'
          ) },
          { key: 'actions', header: '', render: (m) => (
            m.status === 'pending'
              ? <button type="button" className="btn btn--ghost btn--sm" onClick={() => onKill(m.id)}>Kill</button>
              : null
          ) },
        ]}
        rows={chatQueue}
        rowKey={(m) => m.id}
        empty="No chat queued for this gateway yet."
      />
    </>
  );
});

const MessagesTab = memo(function MessagesTab({ messages, msgDir, onMsgDirChange }) {
  return (
    <>
      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
        <span className="panel__note" style={{ margin: 0 }}>
          Every mesh chat this gateway saw — inbound and outbound, bridged or dropped — with the outcome and
          delivery proof. A dropped row shows WHY (no binding, relay off, chat disabled); an outbound row
          advances pending → on&nbsp;radio → acked as the mesh confirms it. An inbound row's "Relayed to"
          shows whether it actually reached each other gateway's mesh, not just that FrostTak accepted it.
        </span>
        <span style={{ flex: 1 }} />
        <SelectField label="Filter" value={msgDir} onChange={onMsgDirChange}
          options={[{ value: '', label: 'Both directions' }, { value: 'inbound', label: 'Inbound (mesh → TAK)' }, { value: 'outbound', label: 'Outbound (TAK → mesh)' }]} />
      </div>
      <DataTable
        columns={[
          { key: 'direction', header: 'Dir', render: (m) => (
            <span className={`chip ${m.direction === 'inbound' ? 'chip--blue' : 'chip--brand'}`}
              title={m.direction === 'inbound' ? 'mesh → FrostTak' : 'FrostTak → mesh'}>
              {m.direction === 'inbound' ? 'in' : 'out'}
            </span>
          ) },
          { key: 'outcome', header: 'Outcome', render: (m) => {
            const s = outcomeChip(m.outcome);
            return <span className={`chip ${s.cls}`} title={m.detail || ''}>{s.label}</span>;
          } },
          { key: 'sender', header: 'From', render: (m) => m.sender },
          { key: 'text', header: 'Text', render: (m) => m.text },
          { key: 'channel', header: 'Channel', render: (m) => (
            <span style={{ display: 'inline-flex', alignItems: 'center' }}>
              <ChannelSwatch name={m.channel} />{m.channel || '—'}
            </span>
          ) },
          { key: 'index', header: 'Idx', render: (m) => m.index },
          { key: 'relayedTo', header: 'Relayed to', render: (m) => {
            if (!m.relayedTo?.length) return m.direction === 'inbound' ? '—' : '';
            return (
              <span style={{ display: 'flex', gap: 4, flexWrap: 'wrap' }}>
                {m.relayedTo.map((r) => {
                  const s = outcomeChip(r.outcome);
                  return <span key={r.gatewayId} className={`chip ${s.cls}`} title={s.label}>{r.gatewayName}</span>;
                })}
              </span>
            );
          } },
          { key: 'createdAt', header: 'When', render: (m) => relativeTime(m.createdAt) },
        ]}
        rows={messages}
        rowKey={(m) => m.id}
        empty="No messages logged for this gateway yet."
      />
    </>
  );
});

export default function Gateways() {
  const [gateways, setGateways] = useState(null);
  const [name, setName] = useState('');
  const [type, setType] = useState('meshtastic');
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [created, setCreated] = useState(null); // { apiKey, installCommand } shown once
  const [editingId, setEditingId] = useState(null);
  const [cfg, setCfg] = useState(MESH_DEFAULT);
  const [editName, setEditName] = useState('');
  const [copied, setCopied] = useState(false);
  const [meta, setMeta] = useState(null); // { latest, autoUpdate, defaults, releases }
  const [editTarget, setEditTarget] = useState(''); // per-gateway version pin (Configure panel)
  const [editRole, setEditRole] = useState('node'); // deployment role (tower/relay/mobile/node)
  const [fleetHealth, setFleetHealth] = useState(null); // GET /gateways/fleet-health
  const [editChannels, setEditChannels] = useState([]); // the edited gateway's own pulled Meshtastic channels
  const [fleetDefaults, setFleetDefaults] = useState({ ...MESH_DEFAULT });
  const [savingDefaults, setSavingDefaults] = useState(false);
  // Unified "dig in" per-gateway detail view: one gateway, one of four tabs,
  // instead of four independent dialogs each with their own open/closed state.
  const [detailFor, setDetailFor] = useState(null); // { id, name, tab: 'logs'|'radio'|'queue'|'messages' }
  const openDetail = (g, tab) => setDetailFor({ id: g.id, name: g.name, tab });
  const [gwLogText, setGwLogText] = useState('');
  const [gwLogMeta, setGwLogMeta] = useState(null); // { exists, bytes, truncated }
  const [chatQueue, setChatQueue] = useState(null); // [{ id, senderCallsign, text, channel, index, status, deliveredAt, ackedAt, failureReason, attempts }]
  const [messages, setMessages] = useState(null); // [{ direction, index, channel, sender, text, bridged, outcome, detail, createdAt }]
  const [msgDir, setMsgDir] = useState(''); // '' | 'inbound' | 'outbound'
  const [scanning, setScanning] = useState(false);
  const [allChannels, setAllChannels] = useState([]); // FrostTak channel names, for the mesh-channel-binding picker
  const [allLogsOpen, setAllLogsOpen] = useState(false); // fleet-wide "view all logs" modal
  const [allQueuesOpen, setAllQueuesOpen] = useState(false); // fleet-wide "view all queues" modal
  const confirm = useConfirm();

  // Fetch both in parallel and commit both setStates in the same tick: two
  // sequential awaited fetches (fetch g, setState, THEN fetch h, setState)
  // land in separate microtask continuations, so React can't batch them —
  // every poll/push was committing (and re-rendering the whole page,
  // including whatever detail tab is open) TWICE instead of once.
  const load = useCallback(async () => {
    const [g, h] = await Promise.all([getGateways(), getGatewayFleetHealth()]);
    if (Array.isArray(g)) setGateways(g);
    if (h) setFleetHealth(h);
  }, []);

  useEffect(() => {
    load();
    getGatewayReleases().then((m) => { if (m) { setMeta(m); seedFleetDefaults(m.defaults); } });
    getAllChannels().then((c) => { if (Array.isArray(c)) setAllChannels(c.map((ch) => ch.name)); });
    // Live refresh on heartbeat (App re-announces hub 'gateway' on this event)
    // plus a slow poll so health flips to offline without a push.
    const onChange = () => load();
    window.addEventListener('fttak:gateways-changed', onChange);
    const t = setInterval(load, 10000);
    return () => { window.removeEventListener('fttak:gateways-changed', onChange); clearInterval(t); };
  }, []);

  // Live-tail the open gateway's pushed daemon log (polls while this tab is active).
  useEffect(() => {
    if (detailFor?.tab !== 'logs') { setGwLogText(''); setGwLogMeta(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getGatewayLog(detailFor.id);
      if (cancelled || !r) return;
      setGwLogText(r.log || '');
      setGwLogMeta({ exists: r.exists, bytes: r.bytes, truncated: r.truncated });
    };
    pull();
    const timer = setInterval(pull, 3000);
    return () => { cancelled = true; clearInterval(timer); };
  }, [detailFor?.id, detailFor?.tab]);

  // Live-poll the open gateway's chat queue (pending + recently delivered) while this tab is active.
  useEffect(() => {
    if (detailFor?.tab !== 'queue') { setChatQueue(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getGatewayChatQueue(detailFor.id);
      if (!cancelled && Array.isArray(r)) setChatQueue(r);
    };
    pull();
    const timer = setInterval(pull, 3000);
    return () => { cancelled = true; clearInterval(timer); };
  }, [detailFor?.id, detailFor?.tab]);

  // Live-poll the open gateway's universal message log (both directions).
  useEffect(() => {
    if (detailFor?.tab !== 'messages') { setMessages(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getGatewayMessages(detailFor.id, { direction: msgDir || undefined });
      if (!cancelled && Array.isArray(r)) setMessages(r);
    };
    pull();
    const timer = setInterval(pull, 3000);
    return () => { cancelled = true; clearInterval(timer); };
  }, [detailFor?.id, detailFor?.tab, msgDir]);

  // useCallback: passed as a prop into the memoized ChatQueueTab — a fresh
  // closure every render would defeat that memoization just as surely as a
  // fresh array would.
  const killItem = useCallback(async (itemId) => {
    if (detailFor?.tab !== 'queue') return;
    await killGatewayChatQueueItem(detailFor.id, itemId);
    setChatQueue((q) => (q ? q.filter((m) => m.id !== itemId) : q));
  }, [detailFor]);

  const killBacklog = useCallback(async () => {
    if (detailFor?.tab !== 'queue') return;
    if (!(await confirm('Clear this gateway\'s entire pending chat backlog? Delivered history is kept.'))) return;
    await clearGatewayChatQueueBacklog(detailFor.id);
    setChatQueue((q) => (q ? q.filter((m) => m.status !== 'pending') : q));
    load();
  }, [detailFor, confirm, load]);

  const seedFleetDefaults = (d) => { if (d) setFleetDefaults({ ...MESH_DEFAULT, ...defaultsToForm(d) }); };

  // Bypasses the server's 10-minute GitHub release cache — e.g. right after
  // publishing a new ft-cot-gateway tag, so it's selectable without waiting.
  const scanReleases = async () => {
    setScanning(true);
    const res = await scanGatewayReleases();
    setScanning(false);
    if (res.ok) { setMeta(res.body); seedFleetDefaults(res.body?.defaults); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Scan failed.' });
  };

  const saveFleetDefaults = async (e) => {
    e.preventDefault();
    setSavingDefaults(true);
    const res = await setGatewaySettings({
      autoUpdate: !!meta?.autoUpdate,
      defaults: {
        chatEnabled: fromFormBool(fleetDefaults.chatEnabled),
        debug: fromFormBool(fleetDefaults.debug),
        meshChannels: fleetDefaults.meshChannels?.length ? fleetDefaults.meshChannels : null,
        callsignPrefix: fromFormStr(fleetDefaults.callsignPrefix),
        groupName: fromFormStr(fleetDefaults.groupName),
        groupRole: fromFormStr(fleetDefaults.groupRole),
        staleSeconds: fromFormNum(fleetDefaults.staleSeconds),
        heartbeatSeconds: fromFormNum(fleetDefaults.heartbeatSeconds),
        configPollSeconds: fromFormNum(fleetDefaults.configPollSeconds),
      },
    });
    setSavingDefaults(false);
    if (res.ok) { setFeedback({ ok: true, msg: 'Fleet defaults saved.' }); setMeta((m) => ({ ...(m || {}), defaults: res.body?.defaults })); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not save fleet defaults.' });
  };

  const toggleAutoUpdate = async (next) => {
    const res = await setGatewaySettings({ autoUpdate: next });
    if (res.ok) setMeta((m) => ({ ...(m || {}), autoUpdate: next }));
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not change auto-update.' });
  };

  const upgradeAll = async () => {
    if (!(await confirm('Upgrade ALL gateways to the latest release? Each self-updates on its next poll.'))) return;
    const res = await upgradeGateways({ version: 'latest' });
    if (res.ok) { setFeedback({ ok: true, msg: `Upgrading ${res.body?.updated ?? 'all'} gateway(s) to latest.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Upgrade failed.' });
  };

  const upgradeOne = async (g) => {
    const res = await upgradeGateways({ ids: [g.id], version: 'latest' });
    if (res.ok) { setFeedback({ ok: true, msg: `${g.name}: upgrading to latest on next poll.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Upgrade failed.' });
  };

  // Pin to ANY specific release — including an OLDER one than currently
  // running. The backend has no version-ordering check (any valid,
  // checksummed tag is accepted), so this is a real downgrade path, just one
  // that previously required opening Configure and finding the right field.
  const setVersion = async (g, tag) => {
    if (!tag) return;
    const res = await updateGateway(g.id, { targetVersion: tag });
    if (res.ok) { setFeedback({ ok: true, msg: `${g.name}: pinned to ${tag} — applies on its next poll.` }); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Set version failed.' });
  };

  // Re-reveal the install command + key for an existing gateway, so a host can
  // be re-provisioned without creating a new gateway (shown in the same panel).
  const reinstall = async (g) => {
    const res = await reinstallGateway(g.id);
    if (res.ok) setCreated({ apiKey: res.body?.apiKey, installCommand: res.body?.installCommand, name: g.name });
    else setFeedback({ ok: false, msg: res.body?.error || 'Could not generate a reinstall command.' });
  };

  // Asks the gateway to reconnect and re-dump its channels/PSKs/radio config
  // on its next config poll (applies within configPollSeconds, not instantly).
  const refresh = async (g) => {
    const res = await refreshGateway(g.id);
    if (res.ok) setFeedback({ ok: true, msg: `${g.name}: refresh requested — applies on its next config poll.` });
    else setFeedback({ ok: false, msg: res.body?.error || 'Refresh request failed.' });
  };

  const restartService = async (g) => {
    if (!(await confirm(`Restart the ${g.name} daemon? It drops its mesh connection and reconnects within seconds.`))) return;
    const res = await restartGatewayService(g.id);
    if (res.ok) setFeedback({ ok: true, msg: `${g.name}: daemon restart requested — applies on its next config poll.` });
    else setFeedback({ ok: false, msg: res.body?.error || 'Restart request failed.' });
  };

  const restartHost = async (g) => {
    if (!(await confirm(
      `Reboot the whole host running ${g.name}? It will be offline until the machine comes back up. `
      + 'Only takes effect if it was (re)installed with the host-reboot watcher (recent installer) — older installs ignore this.'
    ))) return;
    const res = await restartGatewayHost(g.id);
    if (res.ok) setFeedback({ ok: true, msg: `${g.name}: host reboot requested — applies on its next config poll.` });
    else setFeedback({ ok: false, msg: res.body?.error || 'Reboot request failed.' });
  };

  const create = async (e) => {
    e.preventDefault();
    if (!name.trim() || busy) return;
    setBusy(true);
    setFeedback(null);
    const res = await createGateway({ name: name.trim(), type });
    setBusy(false);
    if (res.ok) {
      setCreated({ apiKey: res.body?.apiKey, installCommand: res.body?.installCommand, name: name.trim() });
      setName('');
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const startConfig = (g) => {
    setEditingId(g.id);
    setEditName(g.name || '');
    const c = g.config || {};
    // Edit the EFFECTIVE binding list (this gateway's own override if it has
    // one, else the current fleet default) — editing from the real starting
    // point, not a blank list, since saving always writes a full override
    // (see saveConfig: a non-empty list replaces the fleet default wholesale,
    // it doesn't merge with it).
    const meshChannels = c.meshChannels?.length ? c.meshChannels : (meta?.defaults?.meshChannels || []);
    setCfg({ ...MESH_DEFAULT, ...c, ...defaultsToForm(c), meshChannels });
    setEditChannels(g.status?.channels || []);
    setEditTarget(g.targetVersion || '');
    setEditRole(g.role || 'node');
    setFeedback(null);
  };

  const cancelConfig = () => { setEditingId(null); setCfg(MESH_DEFAULT); };

  const setC = (k) => (v) => setCfg((c) => ({ ...c, [k]: v }));

  const saveConfig = async (e) => {
    e.preventDefault();
    setBusy(true);
    const body = {
      name: editName.trim() || undefined,
      role: editRole,
      // Self-update pin: '' clears it, 'latest' tracks newest, else a tag.
      targetVersion: editTarget,
      config: {
        ...cfg,
        tcpPort: Number(cfg.tcpPort) || 4403,
        channel: cfg.channel?.trim() || null,
        // Location = where this gateway sits; the server publishes it as a map
        // marker on the _gateways_ channel (green online / grey offline). Blank
        // = not on the map.
        lat: cfg.lat === '' || cfg.lat == null ? null : Number(cfg.lat),
        lon: cfg.lon === '' || cfg.lon == null ? null : Number(cfg.lon),
        // Blank ('') on any of these = inherit the fleet default. An empty
        // meshChannels list also means inherit; a non-empty one fully
        // replaces the fleet default's bindings for this gateway.
        chatEnabled: fromFormBool(cfg.chatEnabled),
        debug: fromFormBool(cfg.debug),
        meshChannels: cfg.meshChannels?.length ? cfg.meshChannels : null,
        callsignPrefix: fromFormStr(cfg.callsignPrefix),
        groupName: fromFormStr(cfg.groupName),
        groupRole: fromFormStr(cfg.groupRole),
        staleSeconds: fromFormNum(cfg.staleSeconds),
        heartbeatSeconds: fromFormNum(cfg.heartbeatSeconds),
        configPollSeconds: fromFormNum(cfg.configPollSeconds),
      },
    };
    const res = await updateGateway(editingId, body);
    setBusy(false);
    if (res.ok) { setFeedback({ ok: true, msg: 'Config saved — the gateway applies it on its next poll.' }); setEditingId(null); load(); }
    else setFeedback({ ok: false, msg: res.body?.error || 'Save failed.' });
  };

  const toggleEnabled = async (g) => { await updateGateway(g.id, { enabled: !g.enabled }); load(); };

  const remove = async (g) => {
    if (!(await confirm(`Delete gateway ${g.name}? This revokes its API key.`))) return;
    if (editingId === g.id) cancelConfig();
    await deleteGateway(g.id);
    load();
  };

  const columns = [
    { key: 'name', header: 'Name', render: (g) => <span className="data-table__mono">{g.name}</span> },
    { key: 'type', header: 'Type', render: (g) => <span className="chip chip--brand">{(g.type || '—').toUpperCase()}</span> },
    { key: 'health', header: 'Health', render: (g) => <HealthDot health={g.health} /> },
    {
      key: 'role', header: 'Role',
      render: (g) => (g.role && g.role !== 'node' ? <span className="chip chip--brand">{g.role}</span> : <span style={{ opacity: 0.5 }}>node</span>),
    },
    {
      key: 'nodes', header: 'Nodes',
      render: (g) => (g.status?.nodes != null ? g.status.nodes : '—'),
    },
    {
      key: 'channels', header: 'Channels',
      render: (g) => {
        const channels = g.status?.channels;
        if (!channels?.length) return '—';
        return (
          <span title={channels.map((c) => `${c.index}: ${c.name || '(unnamed)'} [${c.role}]`).join('\n')}>
            {channels.map((c) => c.name || `ch${c.index}`).join(', ')}
          </span>
        );
      },
    },
    {
      key: 'chatBacklog', header: 'Backlog',
      render: (g) => (
        <button type="button" className={`chip ${g.chatBacklog > 0 ? 'chip--off' : 'chip--ok'}`}
          style={{ cursor: 'pointer', border: 'none' }}
          title="Pending chat messages waiting to reach this gateway's radio"
          onClick={() => openDetail(g, 'queue')}>
          {g.chatBacklog > 0 ? `${g.chatBacklog} pending` : '0'}
        </button>
      ),
    },
    {
      key: 'lastHeartbeat', header: 'Last beat',
      render: (g) => (
        <div>
          <span>{g.lastHeartbeat ? relativeTime(g.lastHeartbeat) : 'never'}</span>
          <span className="data-table__mono" style={{ marginLeft: 6, opacity: 0.7 }}>{g.version || '—'}</span>
          {g.targetVersion === 'hold' ? (
            <span className="chip" style={{ marginLeft: 6 }}>frozen</span>
          ) : g.targetVersion && g.targetVersion !== g.version ? (
            <span className="chip" style={{ marginLeft: 6 }}>→ {g.targetVersion}</span>
          ) : null}
          {g.status?.update && (
            <div className="panel__note" style={{ margin: '2px 0 0' }}>{g.status.update}</div>
          )}
        </div>
      ),
    },
    {
      key: 'enabled', header: 'Enabled',
      render: (g) => (
        <button type="button" className={`chip ${g.enabled ? 'chip--ok' : 'chip--off'}`}
          style={{ cursor: 'pointer', border: 'none' }} onClick={() => toggleEnabled(g)}>
          {g.enabled ? 'on' : 'paused'}
        </button>
      ),
    },
    {
      key: 'actions', header: '',
      render: (g) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => openDetail(g, 'logs')}>Logs</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => openDetail(g, 'radio')}>Radio config</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => openDetail(g, 'queue')}>Chat queue</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => openDetail(g, 'messages')}>Messages</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => refresh(g)}>Refresh</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => upgradeOne(g)}>Upgrade</button>
          <select className="field__select" style={{ width: 130 }} value=""
            title="Pin to a specific release (including an older one — a downgrade)"
            onChange={(e) => setVersion(g, e.target.value)}>
            <option value="">Set version…</option>
            {(meta?.releases || []).map((r) => (
              <option key={r.tag} value={r.tag}>{r.tag}{r.tag === g.version ? ' (current)' : ''}{r.prerelease ? ' (pre)' : ''}</option>
            ))}
          </select>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => restartService(g)}>Restart service</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => restartHost(g)}>Restart host</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => reinstall(g)}>Reinstall</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => startConfig(g)}>Configure</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(g)}>Delete</button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">CoT Gateways</h1>
        <div className="page-head__sub">Remotely-managed edge daemons bridging mesh/radio nets into TAK as CoT</div>
        <div className="page-head__actions" style={{ display: 'flex', gap: 8, marginTop: 8 }}>
          <button type="button" className="btn btn--sm" onClick={() => setAllLogsOpen(true)}>📜 View all logs (every gateway)</button>
          <button type="button" className="btn btn--sm" onClick={() => setAllQueuesOpen(true)}>📨 View all queues (every node)</button>
        </div>
      </div>
      {allLogsOpen && <GatewayAllLogsModal onClose={() => setAllLogsOpen(false)} />}
      {allQueuesOpen && <GatewayAllQueuesModal onClose={() => setAllQueuesOpen(false)} />}

      {fleetHealth?.totals && (
        <Panel title="Fleet overview">
          <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
            <FleetStat label="gateways" value={fleetHealth.totals.gateways} />
            <FleetStat label="online" value={fleetHealth.totals.online} tone={fleetHealth.totals.online > 0 ? 'ok' : undefined} />
            <FleetStat label="degraded" value={fleetHealth.totals.degraded} tone={fleetHealth.totals.degraded > 0 ? 'warn' : undefined} />
            <FleetStat label="offline" value={fleetHealth.totals.offline} tone={fleetHealth.totals.offline > 0 ? 'fault' : undefined} />
            <FleetStat label="towers online" value={`${fleetHealth.totals.towersOnline}/${fleetHealth.totals.towers}`}
              title="Gateways with deployment role = tower that are currently online" />
            <FleetStat label="nodes heard (24h)" value={fleetHealth.totals.nodesHeard} />
            <FleetStat label="pending chat" value={fleetHealth.totals.pending} tone={fleetHealth.totals.pending > 0 ? 'warn' : undefined}
              title="Queued FrostTak chat not yet confirmed on any gateway's radio" />
            <FleetStat label="delivery success" value={fleetHealth.totals.deliverySuccessPct != null ? `${fleetHealth.totals.deliverySuccessPct}%` : '—'}
              tone={fleetHealth.totals.deliverySuccessPct != null && fleetHealth.totals.deliverySuccessPct < 90 ? 'warn' : undefined}
              title="acked / (acked + failed) across the fleet" />
            <FleetStat label="in / out (24h)" value={`${fleetHealth.totals.inbound24h} / ${fleetHealth.totals.outbound24h}`} />
            <FleetStat label="echoes (24h)" value={fleetHealth.totals.echoes24h}
              title="Mesh traffic recognized as an echo of our own relay and correctly NOT re-bridged" />
          </div>
        </Panel>
      )}

      <Panel title="Create Gateway">
        <p className="panel__note">
          Creating a gateway mints a dedicated API key and a one-shot install command. Run it on the
          gateway host (e.g. a Raspberry Pi with a Meshtastic radio) — the daemon registers, heartbeats,
          and pulls its settings from here. See <code>docs/cot-gateway.md</code>.
        </p>
        <form className="form" onSubmit={create}>
          <Field label="Name" value={name} onChange={setName} placeholder="Field mesh gateway" required />
          <SelectField label="Type" value={type} onChange={setType} options={TYPES} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !name.trim()}>
              {busy ? 'Creating…' : 'Create Gateway'}
            </button>
            {feedback && !editingId && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
            )}
          </div>
        </form>
      </Panel>

      {created && (
        <Panel title={`Install · ${created.name}`}>
          <p className="panel__note">
            Run this once on the gateway host. It downloads and installs the daemon with this gateway&apos;s
            key baked in. The API key is shown here <strong>once</strong> — it is not recoverable later.
          </p>
          <div className="form" style={{ gap: 10 }}>
            <div>
              <div className="field__label">One-shot install</div>
              <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap' }}>
                <code className="data-table__mono" style={{ wordBreak: 'break-all', userSelect: 'all', flex: 1 }}>{created.installCommand}</code>
                <button type="button" className="btn btn--ghost btn--sm"
                  onClick={() => { copy(created.installCommand); setCopied(true); setTimeout(() => setCopied(false), 1500); }}>
                  {copied ? 'Copied ✓' : 'Copy'}
                </button>
              </div>
            </div>
            {created.apiKey && (
              <div>
                <div className="field__label">API key (store it now)</div>
                <code className="data-table__mono" style={{ wordBreak: 'break-all', userSelect: 'all' }}>{created.apiKey}</code>
              </div>
            )}
            <div className="form-actions">
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setCreated(null)}>Dismiss</button>
            </div>
          </div>
        </Panel>
      )}

      {editingId && (
        <Panel title={`Configure · ${(gateways ?? []).find((g) => g.id === editingId)?.name || editingId}`}>
          <p className="panel__note">These settings are pushed to the daemon — it reconnects on its next config poll.</p>
          <form className="form" onSubmit={saveConfig}>
            <Field label="Name" value={editName} onChange={setEditName} placeholder="Field mesh gateway" />
            <SelectField label="Deployment role" value={editRole} onChange={setEditRole} options={GATEWAY_ROLE_OPTIONS} />
            <SelectField label="Connection" value={cfg.connection} onChange={setC('connection')}
              options={[{ value: 'usb', label: 'USB / serial' }, { value: 'tcp', label: 'TCP / network' }]} />
            {cfg.connection === 'usb' ? (
              <Field label="Device path (blank = auto-detect)" value={cfg.devicePath} onChange={setC('devicePath')} placeholder="/dev/ttyUSB0" />
            ) : (
              <>
                <Field label="TCP host" value={cfg.tcpHost} onChange={setC('tcpHost')} placeholder="192.168.1.50" />
                <Field label="TCP port" value={cfg.tcpPort} onChange={setC('tcpPort')} placeholder="4403" />
              </>
            )}
            <Field label="Channel (blank = broadcast)" value={cfg.channel} onChange={setC('channel')} placeholder="_MESH_" />
            <Field label="Location latitude (blank = off the map)" value={cfg.lat} onChange={setC('lat')} placeholder="52.37" />
            <Field label="Location longitude" value={cfg.lon} onChange={setC('lon')} placeholder="4.89" />
            <MeshChannelsEditor
              value={cfg.meshChannels} onChange={setC('meshChannels')}
              indexOptions={editChannels.map((c) => ({ value: String(c.index), label: `${c.index}: ${c.name || '(unnamed)'} [${c.role}]` }))}
              channelNames={allChannels}
              emptyHint="No bindings — inheriting the fleet default below. Add one to override just this gateway." />
            <InheritableMeshFields
              values={cfg} onChange={(k, v) => setC(k)(v)}
              placeholders={defaultsToForm(meta?.defaults)}
              inheritLabel={(v) => `Inherit fleet default${v !== '' ? ` (currently ${v})` : ''}`} />
            <SelectField
              label="Target version (self-update)" value={editTarget} onChange={setEditTarget}
              options={[
                { value: '', label: 'Follow fleet auto-update setting' },
                { value: 'hold', label: 'Freeze — never auto-update' },
                { value: 'latest', label: `Always latest${meta?.latest ? ` (now ${meta.latest})` : ''}` },
                ...((meta?.releases) || []).map((r) => ({ value: r.tag, label: r.tag + (r.prerelease ? ' (pre-release)' : '') })),
              ]} />
            <div className="form-actions">
              <button className="btn" type="submit" disabled={busy}>{busy ? 'Saving…' : 'Save Config'}</button>
              <button className="btn btn--ghost" type="button" onClick={cancelConfig}>Cancel</button>
              {feedback && editingId && (
                <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
              )}
            </div>
          </form>
        </Panel>
      )}

      {detailFor && (() => {
        const TABS = [
          { key: 'logs', label: 'Logs' },
          { key: 'radio', label: 'Radio config' },
          { key: 'queue', label: 'Chat queue' },
          { key: 'messages', label: 'Messages' },
        ];
        // Only the currently-visible tab's data is computed/passed down, and
        // each tab is its own memoized component (see above) — so an
        // unrelated gateways/fleetHealth poll re-rendering THIS wrapper does
        // not force the (potentially large) active tab's table to re-render.
        const live = detailFor.tab === 'radio' ? (gateways ?? []).find((g) => g.id === detailFor.id) : null;
        const radioConfig = live?.status?.radioConfig;
        return (
          <Panel title={`Detail · ${detailFor.name}`}>
            <div className="form" style={{ gap: 10 }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap', borderBottom: '1px solid var(--border)', paddingBottom: 8 }}>
                {TABS.map((t) => (
                  <button key={t.key} type="button"
                    className={detailFor.tab === t.key ? 'btn btn--sm' : 'btn btn--ghost btn--sm'}
                    onClick={() => setDetailFor((d) => ({ ...d, tab: t.key }))}>
                    {t.label}
                  </button>
                ))}
                <span style={{ flex: 1 }} />
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => setDetailFor(null)}>Close</button>
              </div>

              {detailFor.tab === 'logs' && <LogsTab gwLogText={gwLogText} gwLogMeta={gwLogMeta} />}
              {detailFor.tab === 'radio' && <RadioConfigTab radioConfig={radioConfig} />}
              {detailFor.tab === 'queue' && <ChatQueueTab chatQueue={chatQueue} onKill={killItem} onClearBacklog={killBacklog} />}
              {detailFor.tab === 'messages' && <MessagesTab messages={messages} msgDir={msgDir} onMsgDirChange={setMsgDir} />}
            </div>
          </Panel>
        );
      })()}

      <Panel title="Software updates">
        <p className="panel__note">
          Gateways self-update to a target release — the daemon downloads the matching binary, verifies its
          SHA256, and restarts — on their next config poll. Pin a version per-gateway under Configure, or track
          the latest across the whole fleet here.
        </p>
        <div className="form" style={{ gap: 10 }}>
          <CheckField
            label={`Auto-update: gateways without a pin track the latest release${meta?.latest ? ` (currently ${meta.latest})` : ''}`}
            checked={!!meta?.autoUpdate} onChange={toggleAutoUpdate} />
          <div className="form-actions">
            <button type="button" className="btn btn--ghost btn--sm" onClick={upgradeAll} disabled={!gateways?.length}>
              Upgrade all to latest
            </button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={scanReleases} disabled={scanning}>
              {scanning ? 'Scanning…' : 'Scan for updates'}
            </button>
            {meta?.latest
              ? <span className="panel__note" style={{ margin: 0 }}>Latest release: <code>{meta.latest}</code></span>
              : <span className="panel__note" style={{ margin: 0 }}>Release list unavailable (GitHub unreachable).</span>}
          </div>
        </div>
      </Panel>

      <Panel title="Fleet defaults">
        <p className="panel__note">
          Fleet-wide defaults for chat relay, mesh channel, and identity fields. Any gateway that leaves a field
          blank under Configure inherits these; a blank field here falls back to a hardcoded default.
        </p>
        <form className="form" onSubmit={saveFleetDefaults}>
          <MeshChannelsEditor
            value={fleetDefaults.meshChannels} onChange={(v) => setFleetDefaults((d) => ({ ...d, meshChannels: v }))}
            indexOptions={null} channelNames={allChannels}
            emptyHint="No fleet-wide bindings — a gateway with none of its own falls back to the daemon's hardcoded single-channel default (index 0)." />
          <InheritableMeshFields
            values={fleetDefaults} onChange={(k, v) => setFleetDefaults((d) => ({ ...d, [k]: v }))}
            placeholders={{
              chatEnabled: 'on', debug: 'off', callsignPrefix: 'MESH-',
              groupName: 'Cyan', groupRole: 'Team Member', staleSeconds: '300', heartbeatSeconds: '30', configPollSeconds: '60',
            }}
            inheritLabel={(v) => `No override (hardcoded default: ${v})`} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={savingDefaults}>{savingDefaults ? 'Saving…' : 'Save Fleet Defaults'}</button>
          </div>
        </form>
      </Panel>

      <Panel title={`Gateways · ${gateways?.length ?? 0}`}>
        <DataTable columns={columns} rows={gateways} rowKey={(g) => g.id} empty="No gateways yet. Create one above." />
      </Panel>
    </>
  );
}
