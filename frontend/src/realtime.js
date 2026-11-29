// SignalR realtime layer for the /hub/cot hub.
//
// Server -> client messages:
//   'cot'  on every ingested Cursor-on-Target event: a CotFrame payload
//          { uid, type, affiliation, callsign, teamName, teamRole,
//            lat, lon, hae, time, stale }
//
// Mirrors the FT-ESS realtime layer: withAutomaticReconnect for an established
// link, plus a manual initial-connect retry (automatic reconnect only arms
// after the first successful start), and an onState callback for the UI dot.

import {
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
} from '@microsoft/signalr';
import { getToken } from './api.js';

/**
 * Start the hub connection and wire handlers.
 *
 * @param handlers {{
 *   onCot?: (frame: object) => void,
 *   onEvent?: (event: object) => void,   // COT EVENTS feed (geofence/delete/mission/alert)
 *   onAudit?: (audit: object) => void,   // AUDIT feed (admin actions)
 *   onState?: (state: 'connecting'|'connected'|'reconnecting'|'disconnected') => void,
 * }}
 * @returns {{ stop: () => void }}
 */
export function startRealtime(handlers = {}) {
  const connection = new HubConnectionBuilder()
    // The bearer rides as access_token (websocket) / Authorization (negotiate):
    // the hub resolves it to the user's RBAC channel visibility — without it
    // the session is anonymous and only receives the __ANON__ lane.
    .withUrl('/hub/cot', { accessTokenFactory: () => getToken() || '' })
    .withAutomaticReconnect()
    .configureLogging(LogLevel.Warning)
    .build();

  const setState = (s) => handlers.onState && handlers.onState(s);

  if (handlers.onCot) connection.on('cot', handlers.onCot);
  if (handlers.onEvent) connection.on('event', handlers.onEvent);
  if (handlers.onAudit) connection.on('audit', handlers.onAudit);
  if (handlers.onGateway) connection.on('gateway', handlers.onGateway);

  connection.onreconnecting(() => setState('reconnecting'));
  connection.onreconnected(() => setState('connected'));
  connection.onclose(() => setState('disconnected'));

  let stopped = false;
  let retryTimer = null;

  async function start() {
    if (stopped) return;
    setState('connecting');
    try {
      await connection.start();
      if (stopped) {
        connection.stop();
        return;
      }
      setState('connected');
    } catch {
      setState('disconnected');
      // withAutomaticReconnect only kicks in after a successful start, so
      // keep retrying the initial connect ourselves.
      retryTimer = setTimeout(start, 5000);
    }
  }

  start();

  return {
    stop() {
      stopped = true;
      if (retryTimer) clearTimeout(retryTimer);
      if (connection.state !== HubConnectionState.Disconnected) {
        connection.stop();
      }
    },
  };
}
