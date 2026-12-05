// The right-hand roster: a MEMBERS tab (live EUDs, grouped by TAK team), a
// MARKERS tab (recent renderable CoT objects), and a MISSIONS tab (shared
// boards: expand to see items, eye-toggle map visibility, add/delete).
// Collapsible to a thin rail.
// Mirrors the TacSync layout — avatar circles, bold monospace callsigns,
// uppercase status rows; marker rows share the member rows' visual style.
//
// Rows are memoized: App keeps frame/EUD object identity stable across poll
// ticks when nothing changed, so an unchanged list re-renders zero rows.

import { memo, useEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { GatewayAllLogsModal, GatewayAllQueuesModal } from './GatewayFleetViews.jsx';
import {
  addMissionItems,
  createMission,
  deleteMission,
  downloadContent,
  fetchContentBlob,
  removeMissionItem,
  removeMissionContent,
  sendCot,
  updateMarker,
  deleteEud,
  updateMission,
  getGeofences,
  deleteGeofence,
  updateGeofence,
  broadcastGeofence,
  getZoneNotifies,
  setZoneNotify,
  getDataPackages,
  updateDataPackage,
  deleteDataPackage,
  downloadDataPackage,
  getDataPackageMapItems,
  getImageOverlays,
  updateImageOverlay,
  deleteImageOverlay,
  restoreMissionItems,
  getVideos,
  getGateways,
  getGatewayLog,
  updateGateway,
  deleteVideo,
  sendVideo,
  addVideoToMission,
  addVideoToDataPackage,
} from '../api.js';
import { fenceBounds, CasevacEditForm } from './MapDrawTools.jsx';
import ChannelFilter from './ChannelFilter.jsx';
import RosterTools from './RosterTools.jsx';
import MapStudioContent from './MapStudioTool.jsx';
import { useConfirm } from './ConfirmDialog.jsx';
import { casevacUrgency } from '../format.js';
import { cotTypeToSidc, sidcIcon } from '../milsym.js';
import { feedGlyph } from '../feedIcons.js';
import {
  affiliationColor,
  affiliationLabel,
  alertTypeLabel,
  argbToRgba,
  baseMarkerType,
  coord,
  humanBytes,
  initial,
  isShapeFrame,
  isStale,
  relativeTime,
  teamColor,
  MARKER_TYPES,
  STANDBY_COLOR,
} from '../format.js';

function batteryPct(m) {
  const v = m.battery ?? m.batteryPercent ?? m.batteryLevel;
  if (v == null || Number.isNaN(Number(v))) return null;
  return Math.max(0, Math.min(100, Math.round(Number(v))));
}

function batteryColor(pct) {
  if (pct <= 15) return 'var(--status-fault)';
  if (pct <= 40) return 'var(--status-warning)';
  return 'var(--status-ok)';
}

/** Group members by TAK team: teams alphabetical, teamless last, members
 *  alphabetical by callsign within each team. */
function groupByTeam(list) {
  const groups = new Map();
  for (const m of list) {
    const key = String(m.teamName ?? '').trim();
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(m);
  }
  const names = [...groups.keys()].sort((a, b) => {
    if (!a) return 1;
    if (!b) return -1;
    return a.localeCompare(b, undefined, { sensitivity: 'base' });
  });
  return names.map((name) => ({
    name,
    members: groups
      .get(name)
      .slice()
      .sort((x, y) =>
        String(x.callsign || x.uid).localeCompare(String(y.callsign || y.uid), undefined, {
          sensitivity: 'base',
        })
      ),
  }));
}

/** Red "⚑ CASEVAC" chip with a click-away popover showing the 9-line summary
 *  and a Clear action. Shared by member rows and the unmatched section. */
function CasevacBadge({ casevac, onCancel }) {
  const [open, setOpen] = useState(false);
  const ref = useRef(null);
  const confirm = useConfirm();

  useEffect(() => {
    if (!open) return undefined;
    const onDown = (e) => {
      if (!ref.current?.contains(e.target)) setOpen(false);
    };
    const onKey = (e) => {
      if (e.key === 'Escape') setOpen(false);
    };
    window.addEventListener('mousedown', onDown);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('mousedown', onDown);
      window.removeEventListener('keydown', onKey);
    };
  }, [open]);

  const urg = casevacUrgency(casevac.medevac);
  const clear = async () => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Clear CasEvac ${casevac.title || casevac.uid}?`))) return;
    setOpen(false);
    onCancel(casevac.uid);
  };

  return (
    <span className="cev" ref={ref}>
      <button
        type="button"
        className="cev__chip"
        onClick={() => setOpen((v) => !v)}
        title="Active CasEvac"
      >
        ⚑ CASEVAC
      </button>
      {open && (
        <span className="cev__pop">
          <div className="cev__title">{casevac.title || casevac.callsign || 'CASEVAC'}</div>
          <div className="cev__row">
            <span className="cev__k">Urgency</span>
            <span>{urg.label}</span>
          </div>
          {casevac.medevac?.hlz_marking && (
            <div className="cev__row">
              <span className="cev__k">HLZ</span>
              <span>{casevac.medevac.hlz_marking}</span>
            </div>
          )}
          <button type="button" className="btn btn--sm cev__clear" onClick={clear}>
            Clear CasEvac
          </button>
        </span>
      )}
    </span>
  );
}

const MemberRow = memo(function MemberRow({ m, standby = false, casevac, onCancelCasevac, onMenu }) {
  // Team colour is reserved for live members — standby avatars go grey
  // (the team name stays visible in the row text).
  const color = standby ? STANDBY_COLOR : teamColor(m.teamName, m.affiliation ?? 'Friendly');
  const pct = batteryPct(m);
  return (
    <div
      className={`member ${standby ? 'member--offline member--standby' : ''}`}
      onContextMenu={(e) => {
        if (!onMenu) return;
        e.preventDefault();
        onMenu(m, e);
      }}
    >
      <span className="member__avatar" style={{ background: color }}>
        {initial(m.callsign || m.uid)}
      </span>
      <div className="member__main">
        <div className="member__name">{m.callsign || m.uid}</div>
        <div className="member__meta">
          {standby && (
            <>
              <span>{m.teamName || 'NO TEAM'}</span>
              <span className="member__sep">•</span>
            </>
          )}
          <span>GPS</span>
          <span className="member__sep">•</span>
          <span className="member__status">{standby ? 'STANDBY' : 'ONLINE'}</span>
          <span className="member__sep">•</span>
          <span>SEEN {relativeTime(m.lastSeen)}</span>
        </div>
      </div>
      {casevac && <CasevacBadge casevac={casevac} onCancel={onCancelCasevac} />}
      {pct != null && (
        <div className="member__battery">
          <span>{pct}%</span>
          <span className="member__battery-bar">
            <span
              className="member__battery-fill"
              style={{ width: `${pct}%`, background: batteryColor(pct) }}
            />
          </span>
        </div>
      )}
    </div>
  );
});

/** The same rendering the object has on the map, at chip size: milsymbol
 *  2525 icon for atoms, stroke-colour swatch for shapes, dot otherwise. */
function ObjectChip({ c }) {
  if (isShapeFrame(c)) {
    const stroke = argbToRgba(c.strokeColor) ?? affiliationColor(c.affiliation);
    return <span className="obj-chip__swatch" style={{ background: stroke }} />;
  }
  // Feed icon override (AIS/ADS-B 'Map icon') wins — same glyph the map draws.
  const color = c.iconColor || affiliationColor(c.affiliation);
  const glyph = feedGlyph(c.icon);
  if (glyph) {
    return (
      <span
        className="obj-chip__glyph"
        style={{ color, display: 'inline-flex', lineHeight: 0 }}
        // eslint-disable-next-line react/no-danger
        dangerouslySetInnerHTML={{ __html: glyph }}
      />
    );
  }
  // 'symbol' or no override → MIL-STD-2525; explicit 'dot' → plain dot.
  if (c.icon !== 'dot') {
    const icon = sidcIcon(cotTypeToSidc(c.type));
    if (icon) return <img className="obj-chip__sym" src={icon.url} alt="" draggable={false} />;
  }
  return <span className="obj-chip__dot" style={{ background: color }} />;
}

/**
 * The roster group a marker belongs to. A plugin/feed channel (e.g. _AIS_,
 * _ADS-B_) IS a type — those markers group under the feed name; everything else
 * groups by a friendly CoT-type label, shapes under "Shapes".
 */
function markerGroupKey(c, uidToMission) {
  // Origin first: a mission its uid belongs to, else the feed channel that
  // carried it (never __ANON__ — that's the default broadcast, not a feed).
  const mission = uidToMission?.get(c.uid);
  if (mission) return `Mission · ${mission}`;
  const feed = (c.channels || []).find(
    (n) => n && n !== '__ANON__' && n.length > 2 && n.startsWith('_') && n.endsWith('_'));
  if (feed) return feed.replace(/_/g, '') || 'Feed';
  if (c.icon === 'vessel') return 'Vessels';
  if (c.icon === 'aircraft') return 'Aircraft';
  if (isShapeFrame(c)) return 'Shapes';
  return markerTypeLabel(c.type);
}

/** A short, human label for a CoT atom type; non-atoms are Uncategorized. */
function markerTypeLabel(type) {
  if (!type) return 'Uncategorized';
  // Atom types are a-<affiliation>-<dimension>-… → the dimension is char 4.
  const named = type[0] === 'a'
    ? { G: 'Ground', A: 'Air', S: 'Sea', U: 'Subsurface', P: 'Space', F: 'Installation' }[type[4]]
    : null;
  if (named) return `${named} Tracks`;
  if (type.startsWith('b-m-p')) return 'Points';
  return 'Uncategorized';
}

/** Small anchored edit form (same fields as the map's placement form):
 *  name + affiliation, PUT /api/markers/{uid}. type is only sent when the
 *  select moved off the value derived from the marker's current type, so a
 *  longer atom stays unchanged unless explicitly re-affiliated. */
function MarkerEditPop({ c, onClose }) {
  const initialType = baseMarkerType(c.type);
  const [name, setName] = useState(c.callsign || '');
  const [type, setType] = useState(initialType);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(null);

  const save = async (e) => {
    e.preventDefault();
    const trimmed = name.trim();
    if (!trimmed || busy) return;
    setBusy(true);
    setError(null);
    const res = await updateMarker(c.uid, {
      name: trimmed,
      ...(type !== initialType ? { type } : {}),
    });
    setBusy(false);
    if (res.ok) onClose(); // the re-issued frame arrives via the CoT flow
    else setError(res.body?.error || 'Update failed.');
  };

  return (
    <form className="obj-edit__pop" onSubmit={save}>
      <label className="field">
        <span className="field__label">Name</span>
        <input
          className="field__input"
          value={name}
          onChange={(e) => setName(e.target.value)}
          placeholder="Callsign"
          autoFocus
          maxLength={64}
        />
      </label>
      <label className="field">
        <span className="field__label">Affiliation</span>
        <select className="field__select" value={type} onChange={(e) => setType(e.target.value)}>
          {MARKER_TYPES.map((o) => (
            <option key={o.value} value={o.value}>
              {o.label}
            </option>
          ))}
        </select>
      </label>
      {error && <div className="form-feedback form-feedback--error">{error}</div>}
      <div className="marker-form__actions">
        <button type="submit" className="btn btn--sm" disabled={busy || !name.trim()}>
          {busy ? 'Saving' : 'Save'}
        </button>
        <button type="button" className="btn btn--ghost btn--sm" onClick={onClose}>
          Cancel
        </button>
      </div>
    </form>
  );
}

/** A mission photo tile: lazily fetches the content blob to an object URL for
 *  an inline thumbnail (revoked on unmount); click downloads the full file. */
function MissionPhoto({ photo, onMenu }) {
  const [url, setUrl] = useState(null);
  useEffect(() => {
    let alive = true;
    let objUrl = null;
    fetchContentBlob(photo.hash).then((blob) => {
      if (!alive || !blob) return;
      objUrl = URL.createObjectURL(blob);
      setUrl(objUrl);
    });
    return () => {
      alive = false;
      if (objUrl) URL.revokeObjectURL(objUrl);
    };
  }, [photo.hash]);

  return (
    <button
      type="button"
      className="mission__photo"
      title={`${photo.name} · ${humanBytes(photo.size)} — click to download, right-click for options`}
      onClick={() => downloadContent(photo.hash, photo.name)}
      onContextMenu={(e) => { e.preventDefault(); onMenu?.(photo, e); }}
    >
      {url ? (
        <img className="mission__photo-img" src={url} alt={photo.name} />
      ) : (
        <span className="mission__photo-ph">▦</span>
      )}
      <span className="mission__photo-name">{photo.name}</span>
    </button>
  );
}

/** Shorten an actor: "User" and short names pass through; a long uid is
 *  truncated to its head (ATAK uids are verbose). */
function shortActor(actor) {
  const s = String(actor ?? '').trim();
  if (!s) return 'Someone';
  if (s.length <= 16) return s;
  return `${s.slice(0, 12)}…`;
}

/** One mission in the MISSIONS tab: header row (expand, name, counts,
 *  show/hide eye, delete). When expanded, an ATAK-style detail view — Map
 *  Items / Photos / Files category sections + a newest-first change Log. */
function MissionRow({ m, detail, items, expanded, hidden, onToggleExpand, onToggleHidden, onDelete, onRemoveItem, onChanged, onMenu, onItemMenu, editRequest, onEditHandled, renderItem, overlays, renderOverlay }) {
  const confirm = useConfirm();
  const [editing, setEditing] = useState(null); // { description, tool } | null
  const [busy, setBusy] = useState(false);
  const [itemQuery, setItemQuery] = useState(''); // Map Items search
  const [mapOpen, setMapOpen] = useState(false); // Map Items collapsed by default
  const [contentMenu, setContentMenu] = useState(null); // right-click on a photo/file: { x, y, content }

  // Dismiss the content right-click menu on a click outside / scroll. Same-tick
  // guard: a Mac ctrl-click / two-finger tap fires contextmenu AND click.
  useEffect(() => {
    if (!contentMenu) return undefined;
    const openedAt = Date.now();
    const close = (e) => {
      if (Date.now() - openedAt < 50) return;
      if (e.type === 'click' && e.target.closest?.('.map-menu')) return;
      setContentMenu(null);
    };
    window.addEventListener('click', close);
    window.addEventListener('scroll', close, true);
    return () => { window.removeEventListener('click', close); window.removeEventListener('scroll', close, true); };
  }, [contentMenu]);
  // The roster's right-click menu asks us to open the inline editor (the form
  // is this component's local state, so the request arrives as a prop pulse).
  useEffect(() => {
    if (!editRequest) return;
    setEditing({ description: detail?.description ?? m.description ?? '', tool: m.tool ?? 'public' });
    onEditHandled?.();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [editRequest]);
  const saveEdit = async (e) => {
    e.preventDefault();
    setBusy(true);
    const res = await updateMission(m.id, { description: editing.description, tool: editing.tool });
    setBusy(false);
    if (res.ok) {
      setEditing(null);
      onChanged?.();
    }
  };
  // mapItems come from the detail payload; fall back to the lighter item list
  // (and the overview count) while the first detail fetch is in flight.
  const mapItems = detail?.mapItems ?? items ?? null;
  const missing = detail?.missing ?? [];
  const photos = detail?.photos ?? [];
  const files = detail?.files ?? [];
  const log = detail?.log ?? [];
  const nMap = detail?.counts?.mapItems ?? mapItems?.length ?? m.itemCount ?? 0;
  const nPhotos = detail?.counts?.photos ?? photos.length;
  const nFiles = detail?.counts?.files ?? files.length;

  // Deleting a marker from the map keeps it in the mission (by design) — these
  // are the way back: re-ingest the stored/snapshotted CoT server-side.
  const [restoring, setRestoring] = useState(false);
  const restore = async (uids) => {
    setRestoring(true);
    const res = await restoreMissionItems(m.name, uids);
    setRestoring(false);
    if (res.ok) onChanged?.();
  };

  return (
    <div className="mission">
      <div
        className="mission__row"
        onContextMenu={(e) => {
          e.preventDefault();
          onMenu?.(m, e);
        }}
      >
        <button
          type="button"
          className="mission__chev"
          onClick={onToggleExpand}
          aria-label={expanded ? `Collapse ${m.name}` : `Expand ${m.name}`}
        >
          {expanded ? '▾' : '▸'}
        </button>
        <div className="member__main">
          <div className="member__name">{m.name}</div>
          <div className="member__meta">
            <span>{m.itemCount ?? 0} ITEMS</span>
            <span className="member__sep">•</span>
            <span>{m.subscribers?.length ?? 0} SUBS</span>
          </div>
        </div>
        <div className="obj-actions">
          <button
            type="button"
            className={`obj-btn ${editing ? 'obj-btn--active' : ''}`}
            title="Edit mission"
            aria-label={`Edit mission ${m.name}`}
            onClick={() =>
              setEditing(editing ? null : { description: detail?.description ?? m.description ?? '', tool: m.tool ?? 'public' })}
          >
            ✎
          </button>
          <button
            type="button"
            className={`obj-btn ${hidden ? '' : 'obj-btn--active'}`}
            title={hidden ? 'Hidden from map — click to show' : 'Shown on map — click to hide'}
            aria-label={`${hidden ? 'Show' : 'Hide'} mission ${m.name} on the map`}
            onClick={onToggleHidden}
          >
            {hidden ? '◌' : '◉'}
          </button>
          <button
            type="button"
            className="obj-btn obj-btn--danger"
            title="Delete mission"
            aria-label={`Delete mission ${m.name}`}
            onClick={onDelete}
          >
            ✕
          </button>
        </div>
      </div>

      {editing && (
        <form onSubmit={saveEdit} style={{ padding: '6px 10px 10px', display: 'grid', gap: 6 }}>
          <textarea
            className="field__input"
            rows={2}
            placeholder="Mission description"
            value={editing.description}
            onChange={(e) => setEditing({ ...editing, description: e.target.value })}
          />
          <select
            className="field__select"
            value={editing.tool}
            onChange={(e) => setEditing({ ...editing, tool: e.target.value })}
          >
            <option value="public">Public</option>
            <option value="vbm">VBM (fires / CoP)</option>
          </select>
          <div style={{ display: 'flex', gap: 6 }}>
            <button type="submit" className="btn btn--sm" disabled={busy}>{busy ? 'Saving…' : 'Save'}</button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setEditing(null)}>Cancel</button>
          </div>
        </form>
      )}

      {expanded && (
        <div className="mission__detail">
          {detail?.description && <div className="mission__desc">{detail.description}</div>}

          {/* Map Items — the same full marker rows as the MARKERS tab
              (go-to, broadcast, send, edit, delete) plus a remove action. The
              search sits ABOVE a COLLAPSIBLE header (collapsed by default) so it
              no longer reads as part of the header; typing auto-expands. */}
          {(() => {
            const list = Array.isArray(mapItems) ? mapItems : [];
            const q = itemQuery.trim().toLowerCase();
            const shown = q
              ? list.filter((f) =>
                  (f.callsign || '').toLowerCase().includes(q) ||
                  (f.uid || '').toLowerCase().includes(q) ||
                  (f.type || '').toLowerCase().includes(q))
              : list;
            const open = mapOpen || q.length > 0;
            return (
              <>
                {list.length > 5 && (
                  <input
                    className="field__input"
                    type="search"
                    placeholder={`Search ${m.name} items…`}
                    value={itemQuery}
                    onChange={(e) => setItemQuery(e.target.value)}
                    style={{ margin: '2px 0 6px' }}
                  />
                )}
                <button
                  type="button"
                  className="mission__cat-head"
                  onClick={() => setMapOpen((o) => !o)}
                  aria-expanded={open}
                  style={{ background: 'none', border: 'none', cursor: 'pointer', display: 'flex', alignItems: 'center', gap: 6, width: '100%', textAlign: 'left' }}
                >
                  <span aria-hidden="true" style={{ opacity: 0.7, fontSize: 10 }}>{open ? '▾' : '▸'}</span>
                  Map Items ({nMap})
                </button>
                {open && (
                  mapItems == null ? (
                    <div className="mission__none">Loading items…</div>
                  ) : list.length === 0 ? (
                    <div className="mission__none">No map items in this mission.</div>
                  ) : q && shown.length === 0 ? (
                    <div className="mission__none">No items match “{itemQuery}”.</div>
                  ) : (
                    shown.map((f) =>
                      renderItem ? (
                        renderItem(f, {
                          onMenu: (item, e) => onItemMenu?.(f, e),
                          extraAction: {
                            icon: '⊖',
                            title: `Remove from ${m.name} (stays on the board)`,
                            onClick: () => onRemoveItem(f),
                          },
                        })
                      ) : (
                        <div
                          key={f.uid}
                          className="mission__item"
                          onContextMenu={(e) => {
                            e.preventDefault();
                            onItemMenu?.(f, e);
                          }}
                        >
                          <span className="member__avatar obj-chip">
                            <ObjectChip c={f} />
                          </span>
                          <div className="member__main">
                            <div className="member__name">{f.callsign || f.uid}</div>
                            <div className="member__meta">
                              <span className="obj-row__type">{f.type || '—'}</span>
                            </div>
                          </div>
                          <button
                            type="button"
                            className="obj-btn obj-btn--danger"
                            title="Remove from mission"
                            aria-label={`Remove ${f.callsign || f.uid} from ${m.name}`}
                            onClick={() => onRemoveItem(f)}
                          >
                            ✕
                          </button>
                        </div>
                      )
                    )
                  )
                )}
              </>
            );
          })()}

          {/* Items the mission kept after their marker was deleted from the
              map — restorable individually or all at once. */}
          {missing.length > 0 && (
            <>
              <div className="mission__cat-head" style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                <span style={{ flex: 1 }}>Removed from map ({missing.length})</span>
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  disabled={restoring || missing.every((x) => !x.restorable)}
                  title="Re-add every removed item to the map (web + ATAK)"
                  onClick={() => restore(missing.filter((x) => x.restorable).map((x) => x.uid))}
                >
                  {restoring ? 'Restoring…' : '⊕ Restore all'}
                </button>
              </div>
              {missing.map((x) => (
                <div key={x.uid} className="mission__item">
                  <div className="member__main">
                    <div className="member__name" title={x.uid}>{x.uid}</div>
                    <div className="member__meta">
                      <span>{x.restorable ? `added ${relativeTime(x.addedAt)}` : 'no stored copy to restore'}</span>
                    </div>
                  </div>
                  <button
                    type="button"
                    className="obj-btn"
                    disabled={restoring || !x.restorable}
                    title={x.restorable ? 'Restore to map' : 'No stored copy — removed before snapshots existed'}
                    aria-label={`Restore ${x.uid} to the map`}
                    onClick={() => restore([x.uid])}
                  >
                    ⊕
                  </button>
                </div>
              ))}
            </>
          )}

          {/* Image overlays that came with this mission's package import —
              the same rows as the roster's OVERLAYS tab (eye / opacity /
              go-to / delete), so the overlay is manageable where it came from. */}
          {(overlays?.length ?? 0) > 0 && renderOverlay && (
            <>
              <div className="mission__cat-head">Overlays ({overlays.length})</div>
              {overlays.map((o) => renderOverlay(o))}
            </>
          )}

          {/* Photos */}
          <div className="mission__cat-head">Photos ({nPhotos})</div>
          {photos.length === 0 ? (
            <div className="mission__none">No photos.</div>
          ) : (
            <div className="mission__photos">
              {photos.map((p) => (
                <MissionPhoto
                  key={p.hash}
                  photo={p}
                  onMenu={(c, e) => setContentMenu({ x: e.clientX, y: e.clientY, content: c })}
                />
              ))}
            </div>
          )}

          {/* Files */}
          <div className="mission__cat-head">Files ({nFiles})</div>
          {files.length === 0 ? (
            <div className="mission__none">No files.</div>
          ) : (
            files.map((f) => (
              <button
                key={f.hash}
                type="button"
                className="mission__file"
                title={`Download ${f.name} — right-click for options`}
                onClick={() => downloadContent(f.hash, f.name)}
                onContextMenu={(e) => { e.preventDefault(); setContentMenu({ x: e.clientX, y: e.clientY, content: f }); }}
              >
                <span className="mission__file-icon">▤</span>
                <span className="mission__file-name">{f.name}</span>
                <span className="mission__file-size num">{humanBytes(f.size)}</span>
                <span className="mission__file-dl">↓</span>
              </button>
            ))
          )}

          {/* Change log (newest first) */}
          <div className="mission__cat-head">Log</div>
          {log.length === 0 ? (
            <div className="mission__none">No activity yet.</div>
          ) : (
            <div className="mission__log">
              {log.map((e, i) => (
                <div className="mission__log-row" key={`${e.timestamp}-${i}`}>
                  <div className="mission__log-text">
                    <b>{shortActor(e.actor)}</b> {e.action}
                    {e.target ? <span className="mission__log-target"> {e.target}</span> : null}
                  </div>
                  <div className="mission__log-time">{relativeTime(e.timestamp)}</div>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {contentMenu && (
        <div className="map-menu" style={{ position: 'fixed', left: contentMenu.x, top: contentMenu.y, zIndex: 60 }}>
          <div className="map-menu__head">{contentMenu.content.name}</div>
          <button
            type="button"
            className="map-menu__item"
            onClick={() => { downloadContent(contentMenu.content.hash, contentMenu.content.name); setContentMenu(null); }}
          >
            ↓ Download
          </button>
          <button
            type="button"
            className="map-menu__item"
            onClick={async () => {
              const c = contentMenu.content;
              setContentMenu(null);
              // eslint-disable-next-line no-alert
              if (await confirm(`Remove "${c.name}" from ${m.name}? (the file itself is kept)`)) {
                await removeMissionContent(m.name, c.hash);
                onChanged?.();
              }
            }}
          >
            ✕ Remove from mission
          </button>
        </div>
      )}
    </div>
  );
}

const MarkerRow = memo(function MarkerRow({
  c,
  onDelete,
  contacts,
  sendOpen,
  onToggleSend,
  onSend,
  editOpen,
  onToggleEdit,
  missionNames,
  missionOpen,
  onToggleMission,
  onAddToMission,
  feedback,
  onGoTo,
  onMenu,
  extraAction, // optional { icon, title, onClick } — e.g. remove-from-mission
}) {
  const confirm = useConfirm();
  const color = affiliationColor(c.affiliation);
  const remove = async () => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete ${c.callsign || c.uid} from the board?`))) return;
    onDelete(c.uid);
  };
  return (
    <div
      className="member obj-row"
      onContextMenu={(e) => {
        if (!onMenu) return;
        e.preventDefault();
        onMenu(c, e);
      }}
    >
      <span className="member__avatar obj-chip">
        <ObjectChip c={c} />
      </span>
      <div className="member__main">
        <div className="member__name">{c.callsign || c.uid}</div>
        <div className="member__meta">
          <span className="obj-row__type">{c.type || '—'}</span>
          <span className="member__sep">•</span>
          <span style={{ color }}>{affiliationLabel(c.affiliation)}</span>
        </div>
      </div>
      {/* Right column: buttons on top, last-update age beneath — the age used
          to share the meta row and wrapped into/behind the buttons on narrow
          rosters, blocking go-to. */}
      <div className="obj-side">
      <div className="obj-actions">
        {feedback ? (
          <span className={`obj-feedback ${feedback.ok ? '' : 'obj-feedback--fail'}`}>
            {feedback.label}
          </span>
        ) : (
          <>
            <button
              type="button"
              className="obj-btn"
              title="Go to on map"
              aria-label={`Go to ${c.callsign || c.uid} on the map`}
              onClick={() => onGoTo?.(c)}
            >
              ⌖
            </button>
            <button
              type="button"
              className="obj-btn"
              title="Broadcast to all TAK clients"
              aria-label={`Broadcast ${c.callsign || c.uid}`}
              onClick={() => onSend(c.uid, null)}
            >
              ⇡
            </button>
            <span className="obj-send">
              <button
                type="button"
                className={`obj-btn ${sendOpen ? 'obj-btn--active' : ''}`}
                title="Send to contact…"
                aria-label={`Send ${c.callsign || c.uid} to contact`}
                onClick={onToggleSend}
              >
                ➤
              </button>
              {sendOpen && (
                <span className="obj-send__pop">
                  {contacts.length === 0 ? (
                    <span className="obj-send__none">No online contacts</span>
                  ) : (
                    contacts.map((cs) => (
                      <button
                        key={cs}
                        type="button"
                        className="obj-send__item"
                        onClick={() => onSend(c.uid, cs)}
                      >
                        {cs}
                      </button>
                    ))
                  )}
                </span>
              )}
            </span>
            <span className="obj-mission">
              <button
                type="button"
                className={`obj-btn ${missionOpen ? 'obj-btn--active' : ''}`}
                title="Add to mission…"
                aria-label={`Add ${c.callsign || c.uid} to a mission`}
                onClick={onToggleMission}
              >
                ◆
              </button>
              {missionOpen && (
                <span className="obj-send__pop">
                  {missionNames.length === 0 ? (
                    <span className="obj-send__none">No missions</span>
                  ) : (
                    missionNames.map((n) => (
                      <button
                        key={n}
                        type="button"
                        className="obj-send__item"
                        onClick={() => onAddToMission(c.uid, n)}
                      >
                        {n}
                      </button>
                    ))
                  )}
                </span>
              )}
            </span>
            <span className="obj-edit">
              <button
                type="button"
                className={`obj-btn ${editOpen ? 'obj-btn--active' : ''}`}
                title="Edit name / affiliation"
                aria-label={`Edit ${c.callsign || c.uid}`}
                onClick={onToggleEdit}
              >
                ✎
              </button>
              {editOpen && <MarkerEditPop key={c.uid} c={c} onClose={onToggleEdit} />}
            </span>
            {extraAction && (
              <button
                type="button"
                className="obj-btn"
                title={extraAction.title}
                aria-label={extraAction.title}
                onClick={extraAction.onClick}
              >
                {extraAction.icon}
              </button>
            )}
            {onDelete && (
              <button
                type="button"
                className="obj-btn obj-btn--danger"
                title="Delete from the board"
                aria-label={`Delete ${c.callsign || c.uid}`}
                onClick={remove}
              >
                ✕
              </button>
            )}
          </>
        )}
      </div>
      <div className="obj-time">{relativeTime(c.time)}</div>
      </div>
    </div>
  );
});

export default function Roster({
  members,
  markers,
  channels,
  collapsed,
  onToggleCollapse,
  onDeleteMarker,
  missions,
  missionItems,
  missionDetails,
  hiddenMissions,
  expandedMissions,
  onToggleMissionHidden,
  onToggleMissionExpanded,
  onMissionsChanged,
  casevacs,
  onCancelCasevac,
  alerts,
  onCancelAlert,
  onChatWith,
  onGoTo,
  map,
}) {
  const confirm = useConfirm();
  const [tab, setTab] = useState(() => {
    try { return localStorage.getItem('fttak.roster.tab') || 'members'; } catch { return 'members'; }
  });
  // Remember the selected roster tab across refreshes (like the comms panel).
  useEffect(() => {
    try { localStorage.setItem('fttak.roster.tab', tab); } catch { /* storage disabled */ }
  }, [tab]);
  // The left map-rail "Map Studio" button lives on the map (TakMap.jsx), but
  // its content only renders here (the roster's "Studio" tab) — switch to it
  // on request instead of duplicating the UI as a separate docked sheet.
  useEffect(() => {
    const onOpenStudio = () => setTab('mapstudio');
    window.addEventListener('fttak:open-studio', onOpenStudio);
    return () => window.removeEventListener('fttak:open-studio', onOpenStudio);
  }, []);
  // One right-click menu for every row type: { kind: 'member'|'marker'|'fence'|'casevac', item, x, y }.
  const [ctxMenu, setCtxMenu] = useState(null);
  const openCtxMenu = (kind, item, e) => setCtxMenu({ kind, item, x: e.clientX, y: e.clientY });
  const openMemberMenu = (m, e) => openCtxMenu('member', m, e);
  // MISSIONS tab right-click: Edit opens MissionRow's inline editor, which is
  // that row's local state — this holds the mission name until the row reacts.
  const [missionEditFor, setMissionEditFor] = useState(null);

  useEffect(() => {
    if (!ctxMenu) return undefined;
    // Ignore events in the same tick as the opening right-click (the
    // contextmenu's own mousedown/up would otherwise close it instantly).
    const openedAt = Date.now();
    const maybeClose = (e) => {
      if (Date.now() - openedAt < 50) return;
      if (!e.target.closest?.('.member-menu')) setCtxMenu(null);
    };
    const onKey = (e) => {
      if (e.key === 'Escape') setCtxMenu(null);
    };
    // pointerdown covers mouse + touch; scroll/resize also dismiss.
    window.addEventListener('pointerdown', maybeClose, true);
    window.addEventListener('keydown', onKey);
    window.addEventListener('resize', () => setCtxMenu(null));
    return () => {
      window.removeEventListener('pointerdown', maybeClose, true);
      window.removeEventListener('keydown', onKey);
    };
  }, [ctxMenu]);
  const [sendFor, setSendFor] = useState(null); // uid with the contact list open
  const [editFor, setEditFor] = useState(null); // uid with the edit form open
  const [missionFor, setMissionFor] = useState(null); // uid with the mission list open
  const [feedback, setFeedback] = useState(null); // { uid, ok, label } transient
  const [newMission, setNewMission] = useState('');
  const [missionBusy, setMissionBusy] = useState(false);
  const [missionError, setMissionError] = useState(null);
  const [markerQuery, setMarkerQuery] = useState(''); // MARKERS tab search

  // PACKAGES tab: the data-package list, which packages are drawn on the map
  // (their geolocated contents as a toggleable overlay), and the inline editor.
  const [dataPackages, setDataPackages] = useState(null);
  const [pkgShown, setPkgShown] = useState(() => new Set());
  const [pkgEdit, setPkgEdit] = useState(null); // { id, name, groups } | null
  const [pkgBusy, setPkgBusy] = useState(false);
  const reloadPackages = async () => {
    const l = await getDataPackages();
    if (Array.isArray(l)) setDataPackages(l);
  };
  useEffect(() => {
    reloadPackages();
    // Refresh when a package appears elsewhere — e.g. a DTED/elevation job just
    // finished and published its data package.
    window.addEventListener('fttak:packages-changed', reloadPackages);
    return () => window.removeEventListener('fttak:packages-changed', reloadPackages);
  }, []);
  const togglePkgOnMap = async (p) => {
    if (pkgShown.has(p.id)) {
      window.dispatchEvent(new CustomEvent('fttak:package-overlay', { detail: { id: p.id, name: p.name, items: null } }));
      setPkgShown((prev) => { const n = new Set(prev); n.delete(p.id); return n; });
      return;
    }
    const res = await getDataPackageMapItems(p.id);
    window.dispatchEvent(new CustomEvent('fttak:package-overlay', { detail: { id: p.id, name: p.name, items: res?.items ?? [] } }));
    setPkgShown((prev) => new Set(prev).add(p.id));
  };
  const savePkgEdit = async (e) => {
    e.preventDefault();
    setPkgBusy(true);
    const groups = pkgEdit.groups.split(',').map((s) => s.trim()).filter(Boolean);
    const res = await updateDataPackage(pkgEdit.id, { name: pkgEdit.name.trim() || undefined, groups });
    setPkgBusy(false);
    if (res.ok) {
      setPkgEdit(null);
      reloadPackages();
    }
  };
  const removePkg = async (p) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete data package ${p.name}?`))) return;
    if (pkgShown.has(p.id)) await togglePkgOnMap(p); // pull its items off the map
    await deleteDataPackage(p.id);
    reloadPackages();
  };

  // VIDEO tab: the server's registered feeds (same records as Admin → Video
  // Streams and the map's Video tool). Mutations anywhere announce themselves
  // on 'fttak:videos-changed'; watch/edit requests go the other way, addressed
  // by uid, and the map's VideoTool opens its player/editor.
  const [videos, setVideos] = useState(null);
  const [videoFeedback, setVideoFeedback] = useState(null); // { id, ok, label }
  useEffect(() => {
    const load = () => getVideos().then((l) => Array.isArray(l) && setVideos(l));
    load();
    window.addEventListener('fttak:videos-changed', load);
    return () => window.removeEventListener('fttak:videos-changed', load);
  }, []);

  // Feeds also appear server-side with no web mutation to announce it
  // (ATAK-shared __video CoT, /Marti/vcm posts) — poll while the tab is open,
  // mirroring the missions 10s cadence.
  useEffect(() => {
    if (tab !== 'video') return undefined;
    const t = setInterval(() => {
      getVideos().then((l) => Array.isArray(l) && setVideos(l));
    }, 10000);
    return () => clearInterval(t);
  }, [tab]);

  // CoT gateways: live health in the roster. App re-announces the hub 'gateway'
  // push on fttak:gateways-changed; also poll every 15s so health flips to
  // offline without a push. Same self-fetch pattern as the video tab above.
  const [gateways, setGateways] = useState(null);
  const gatewaysRef = useRef([]);
  useEffect(() => {
    const load = () => getGateways().then((l) => { if (Array.isArray(l)) { setGateways(l); gatewaysRef.current = l; } });
    load();
    // Click-to-place: TakMap fires this with the clicked lat/lon after the 📍
    // button armed placement. Merge into the gateway's existing config (a PUT
    // replaces ConfigJson, so we must keep the other fields).
    const onPlaceAt = async (e) => {
      const { id, lat, lon } = e.detail || {};
      const gw = gatewaysRef.current.find((x) => x.id === id);
      if (!gw) return;
      await updateGateway(id, { config: { ...(gw.config || {}), lat, lon } });
      load();
    };
    window.addEventListener('fttak:gateways-changed', load);
    window.addEventListener('fttak:gateway-place-at', onPlaceAt);
    const t = setInterval(load, 15000);
    return () => {
      window.removeEventListener('fttak:gateways-changed', load);
      window.removeEventListener('fttak:gateway-place-at', onPlaceAt);
      clearInterval(t);
    };
  }, []);

  // Right-click gateway → Logs: live-tail the daemon log the gateway streams up,
  // newest line first (like the Map Studio build log).
  const [gatewayLogs, setGatewayLogs] = useState(null); // { id, name } whose log panel is open
  const [gatewayMessages, setGatewayMessages] = useState(null); // { id, name } whose message-queue panel is open
  const [gatewayMsgs, setGatewayMsgs] = useState(null); // in/out message rows for the open gateway
  const [allGwLogsOpen, setAllGwLogsOpen] = useState(false); // fleet-wide all-logs panel
  const [allGwQueuesOpen, setAllGwQueuesOpen] = useState(false); // fleet-wide all-queues panel
  const [gwLogText, setGwLogText] = useState('');
  const [gwLogMeta, setGwLogMeta] = useState(null);
  const gwLogBoxRef = useRef(null);
  const gwLogPollRef = useRef(null);
  useEffect(() => {
    clearInterval(gwLogPollRef.current);
    if (!gatewayLogs) { setGwLogText(''); setGwLogMeta(null); return undefined; }
    let cancelled = false;
    const pull = async () => {
      const r = await getGatewayLog(gatewayLogs.id);
      if (cancelled || !r) return;
      setGwLogText(r.log || '');
      setGwLogMeta({ exists: r.exists, bytes: r.bytes, truncated: r.truncated });
    };
    pull();
    gwLogPollRef.current = setInterval(pull, 3000);
    return () => { cancelled = true; clearInterval(gwLogPollRef.current); };
  }, [gatewayLogs]);

  // Right-click gateway → View queue: every in/out meshtastic message + its
  // delivery state (bridged / delivered / acked / failed / dropped / not-bridged).
  useEffect(() => {
    if (!gatewayMessages) { setGatewayMsgs(null); return undefined; }
    let cancelled = false;
    const load = async () => {
      const { getGatewayMessages } = await import('../api.js');
      const r = await getGatewayMessages(gatewayMessages.id, { limit: 500 });
      if (!cancelled) setGatewayMsgs(Array.isArray(r) ? r : []);
    };
    load();
    const t = setInterval(load, 4000);
    return () => { cancelled = true; clearInterval(t); };
  }, [gatewayMessages]);
  useEffect(() => {
    if (gwLogBoxRef.current) gwLogBoxRef.current.scrollTop = 0; // newest at top, pin there
  }, [gwLogText]);

  const broadcastVideoRow = async (v) => {
    const res = await sendVideo(v.id);
    setVideoFeedback({ id: v.id, ok: res.ok, label: res.ok ? 'SENT' : 'FAILED' });
    setTimeout(() => setVideoFeedback((f) => (f?.id === v.id ? null : f)), 1500);
  };

  const videoToPackage = async (v) => {
    const res = await addVideoToDataPackage(v.id);
    setVideoFeedback({ id: v.id, ok: res.ok, label: res.ok ? 'PACKAGED' : 'FAILED' });
    setTimeout(() => setVideoFeedback((f) => (f?.id === v.id ? null : f)), 1500);
  };

  const videoToMission = async (v, mission) => {
    const res = await addVideoToMission(v.id, mission);
    setVideoFeedback({ id: v.id, ok: res.ok, label: res.ok ? 'ADDED' : 'FAILED' });
    setTimeout(() => setVideoFeedback((f) => (f?.id === v.id ? null : f)), 1500);
  };

  const removeVideoRow = async (v) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete video feed ${v.alias}?`))) return;
    await deleteVideo(v.id);
    window.dispatchEvent(new CustomEvent('fttak:videos-changed'));
  };

  // OVERLAYS tab: imported KMZ GroundOverlay images. Enabled/opacity/name are
  // SERVER-side (shared by every operator). Each mutation announces itself on
  // 'fttak:overlays-changed'; the map (TakMap) repaints the raster from the
  // same event, and hears mutations made in its own Layers panel, so the two
  // surfaces can never drift.
  const [imgOverlays, setImgOverlays] = useState(null);
  const [ovlEdit, setOvlEdit] = useState(null); // { id, name } | null (inline rename)
  const ovlSaveTimers = useRef(new Map()); // overlay id -> slider save debounce
  useEffect(() => {
    getImageOverlays().then((l) => Array.isArray(l) && setImgOverlays(l));
    const onChanged = (ev) => {
      const { id, patch, removed } = ev.detail || {};
      if (!id) return;
      setImgOverlays((prev) => {
        if (!Array.isArray(prev)) return prev;
        if (removed) return prev.filter((o) => o.id !== id);
        if (!patch) return prev;
        return prev.map((o) => (o.id === id
          ? {
              ...o,
              ...(patch.name != null ? { name: patch.name } : {}),
              ...(patch.enabled != null ? { enabled: patch.enabled } : {}),
              ...(patch.opacityPct != null ? { opacityPct: patch.opacityPct } : {}),
            }
          : o));
      });
    };
    window.addEventListener('fttak:overlays-changed', onChanged);
    return () => window.removeEventListener('fttak:overlays-changed', onChanged);
  }, []);
  const ovlAnnounce = (detail) =>
    window.dispatchEvent(new CustomEvent('fttak:overlays-changed', { detail }));
  const toggleOvl = (o) => {
    updateImageOverlay(o.id, { enabled: !o.enabled });
    ovlAnnounce({ id: o.id, patch: { enabled: !o.enabled } });
  };
  const setOvlOpacity = (o, pct) => {
    ovlAnnounce({ id: o.id, patch: { opacityPct: pct } }); // live repaint now…
    const timers = ovlSaveTimers.current;
    clearTimeout(timers.get(o.id));
    timers.set(o.id, setTimeout(() => updateImageOverlay(o.id, { opacityPct: pct }), 300)); // …debounced save
  };
  const saveOvlEdit = async (e) => {
    e.preventDefault();
    const name = ovlEdit?.name?.trim();
    if (!name) return;
    const res = await updateImageOverlay(ovlEdit.id, { name });
    if (res.ok) {
      ovlAnnounce({ id: ovlEdit.id, patch: { name } });
      setOvlEdit(null);
    }
  };
  const removeOvl = async (o) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete image overlay ${o.name}? The image is removed for every operator.`))) return;
    await deleteImageOverlay(o.id);
    ovlAnnounce({ id: o.id, removed: true });
  };
  const ovlGoTo = (o) => onGoTo?.({ bounds: [[o.west, o.south], [o.east, o.north]] });
  // Overlays whose origin matches a mission name (the importer names the
  // mission after the package by default) — listed inside that mission's
  // detail so the overlay shows up where it came from.
  const normOrigin = (s) => String(s || '').toLowerCase().replace(/\.(zip|kmz|kml|dpk)$/, '').trim();
  const ovlForMission = (m) =>
    (imgOverlays ?? []).filter((o) => o.origin && normOrigin(o.origin) === normOrigin(m.name));
  const [openTypes, setOpenTypes] = useState(() => new Set()); // expanded type groups (collapsed by default)
  const [geofences, setGeofences] = useState([]); // FENCES tab (self-fetched)
  const [cevEditFor, setCevEditFor] = useState(null); // CASEVAC tab: uid with the edit form open

  useEffect(() => {
    let alive = true;
    const load = async () => {
      const g = await getGeofences();
      if (alive && Array.isArray(g)) setGeofences(g);
    };
    load();
    const t = setInterval(load, 30000);
    // Fence mutations from the map context menu announce themselves here.
    window.addEventListener('fttak:geofences-changed', load);
    return () => {
      alive = false;
      clearInterval(t);
      window.removeEventListener('fttak:geofences-changed', load);
    };
  }, []);

  // The map overlay (MapDrawTools) keeps its own fence list — tell it.
  const fencesChanged = () => window.dispatchEvent(new CustomEvent('fttak:geofences-changed'));

  const removeGeofence = async (g) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete geofence ${g.name}?`))) return;
    await deleteGeofence(g.id);
    setGeofences((prev) => prev.filter((x) => x.id !== g.id));
    fencesChanged();
  };

  const toggleFenceActive = async (g) => {
    const patch = { name: g.name, trigger: g.trigger, active: g.active === false };
    if (g.shape !== 'polygon' && g.radiusMeters > 0) patch.radiusMeters = Math.round(g.radiusMeters);
    const res = await updateGeofence(g.id, patch);
    if (res.ok) {
      setGeofences((prev) => prev.map((x) => (x.id === g.id ? { ...x, active: patch.active } : x)));
      fencesChanged();
    }
  };

  // 🔔 Per-fence web zone-alert opt-ins (fence ids, current user) — loaded
  // once; the buttons flip it optimistically. MapDrawTools owns the live
  // sound+popup alerts and keeps its own copy of this set, so every change
  // announces itself on 'fttak:zone-notify-changed' for it to mirror.
  const [notifyIds, setNotifyIds] = useState(() => new Set());
  useEffect(() => {
    getZoneNotifies().then((ids) => Array.isArray(ids) && setNotifyIds(new Set(ids)));
  }, []);
  const toggleFenceNotify = async (g) => {
    const on = !notifyIds.has(g.id);
    const apply = (enable) => {
      setNotifyIds((prev) => {
        const next = new Set(prev);
        if (enable) next.add(g.id);
        else next.delete(g.id);
        return next;
      });
      window.dispatchEvent(new CustomEvent('fttak:zone-notify-changed', { detail: { id: g.id, on: enable } }));
    };
    apply(on); // optimistic…
    const res = await setZoneNotify(g.id, on);
    if (!res.ok) apply(!on); // …reverted on failure
  };

  // 📡 Re-send a fence's shapes to every TAK client now, with the transient
  // SENT/FAILED cue the member/marker rows use.
  const [fenceSent, setFenceSent] = useState(null); // { id, ok } transient
  const sendFenceToAtak = async (g) => {
    const res = await broadcastGeofence(g.id);
    setFenceSent({ id: g.id, ok: res.ok });
    setTimeout(() => setFenceSent((cur) => (cur?.id === g.id ? null : cur)), 1500);
  };

  // Inline fence edit (name / radius / trigger / active) — mirrors the
  // MissionRow pattern: the ✎ toggles a small form under the row.
  const [fenceEdit, setFenceEdit] = useState(null); // { id, shape, name, radius, trigger, active } | null
  const [fenceBusy, setFenceBusy] = useState(false);
  const saveFenceEdit = async (e) => {
    e.preventDefault();
    if (!fenceEdit || fenceBusy) return;
    setFenceBusy(true);
    const patch = {
      name: fenceEdit.name.trim() || undefined,
      trigger: fenceEdit.trigger,
      active: fenceEdit.active,
    };
    if (fenceEdit.shape !== 'polygon' && fenceEdit.radius > 0) patch.radiusMeters = fenceEdit.radius;
    const res = await updateGeofence(fenceEdit.id, patch);
    setFenceBusy(false);
    if (res.ok) {
      setGeofences((prev) =>
        prev.map((g) =>
          g.id === fenceEdit.id
            ? {
                ...g,
                name: patch.name ?? g.name,
                trigger: patch.trigger,
                active: patch.active,
                radiusMeters: patch.radiusMeters ?? g.radiusMeters,
              }
            : g
        )
      );
      setFenceEdit(null);
      fencesChanged();
    }
  };

  // Fly to a fence: fit its whole extent (centering a multi-km fence at a
  // fixed zoom leaves the ring off-screen); fall back to the centre point.
  const fenceGoTo = (g) => {
    const b = fenceBounds(g);
    if (b) {
      onGoTo?.({ bounds: b });
      return;
    }
    const poly = g.shape === 'polygon' && Array.isArray(g.vertices) && g.vertices.length;
    onGoTo?.({ lat: poly ? g.vertices[0][0] : g.centerLat, lon: poly ? g.vertices[0][1] : g.centerLon });
  };

  // One fence row — shared by the FENCES tab and the markers-tab Geofences group.
  const renderFenceRow = (g) => (
    <div key={g.id}>
      <div
        className="member obj-row"
        onContextMenu={(e) => {
          e.preventDefault();
          openCtxMenu('fence', g, e);
        }}
      >
        <span className="member__avatar obj-chip">
          <span className="obj-chip__swatch" style={{ background: g.active ? '#f59e0b' : '#64748b' }} />
        </span>
        <div className="member__main">
          <div className="member__name">{g.name}</div>
          <div className="member__meta">
            <span className="obj-row__type">
              {g.shape === 'polygon'
                ? `polygon · ${(g.vertices || []).length} pts`
                : `circle · ${Math.round(g.radiusMeters)} m`}
            </span>
            <span className="member__sep">•</span>
            <span>{g.trigger}</span>
            {!g.active && (
              <>
                <span className="member__sep">•</span>
                <span>disabled</span>
              </>
            )}
          </div>
        </div>
        <div className="obj-actions">
          {fenceSent?.id === g.id ? (
            <span className={`obj-feedback ${fenceSent.ok ? '' : 'obj-feedback--fail'}`}>
              {fenceSent.ok ? 'SENT TO ATAK' : 'SEND FAILED'}
            </span>
          ) : (
            <>
              <button
                type="button"
                className="obj-btn"
                title="Go to on map"
                aria-label={`Go to geofence ${g.name} on the map`}
                onClick={() => fenceGoTo(g)}
              >
                ⌖
              </button>
              <button
                type="button"
                className={`obj-btn ${notifyIds.has(g.id) ? 'obj-btn--active' : ''}`}
                title={notifyIds.has(g.id)
                  ? 'Zone alerts ON (sound + popup) — click to turn off'
                  : 'Notify me (sound + popup) when something enters/exits'}
                aria-label={`${notifyIds.has(g.id) ? 'Disable' : 'Enable'} zone alerts for geofence ${g.name}`}
                style={notifyIds.has(g.id) ? { color: '#f59e0b' } : undefined}
                onClick={() => toggleFenceNotify(g)}
              >
                {notifyIds.has(g.id) ? '🔔' : '🔕'}
              </button>
              <button
                type="button"
                className="obj-btn"
                title="Send to ATAK now"
                aria-label={`Send geofence ${g.name} to all TAK clients now`}
                onClick={() => sendFenceToAtak(g)}
              >
                📡
              </button>
              <button
                type="button"
                className={`obj-btn ${fenceEdit?.id === g.id ? 'obj-btn--active' : ''}`}
                title="Edit geofence (name / radius / trigger / active)"
                aria-label={`Edit geofence ${g.name}`}
                onClick={() =>
                  setFenceEdit((cur) =>
                    cur?.id === g.id
                      ? null
                      : {
                          id: g.id,
                          shape: g.shape,
                          name: g.name || '',
                          radius: Math.round(g.radiusMeters) || 0,
                          trigger: g.trigger || 'both',
                          active: g.active !== false,
                        }
                  )}
              >
                ✎
              </button>
              <button
                type="button"
                className="obj-btn obj-btn--danger"
                title="Delete geofence"
                aria-label={`Delete geofence ${g.name}`}
                onClick={() => removeGeofence(g)}
              >
                ✕
              </button>
            </>
          )}
        </div>
      </div>
      {fenceEdit?.id === g.id && (
        <form onSubmit={saveFenceEdit} style={{ padding: '6px 10px 10px', display: 'grid', gap: 6 }}>
          <input
            className="field__input"
            placeholder="Fence name"
            value={fenceEdit.name}
            onChange={(e) => setFenceEdit({ ...fenceEdit, name: e.target.value })}
          />
          {g.shape !== 'polygon' && (
            <input
              className="field__input"
              type="number"
              min="10"
              placeholder="Radius (m)"
              value={fenceEdit.radius}
              onChange={(e) =>
                setFenceEdit({ ...fenceEdit, radius: Math.max(10, Number(e.target.value) || 0) })}
            />
          )}
          <select
            className="field__select"
            value={fenceEdit.trigger}
            onChange={(e) => setFenceEdit({ ...fenceEdit, trigger: e.target.value })}
          >
            <option value="both">Enter &amp; exit</option>
            <option value="enter">Enter</option>
            <option value="exit">Exit</option>
          </select>
          <label style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13 }}>
            <input
              type="checkbox"
              checked={fenceEdit.active}
              onChange={() => setFenceEdit({ ...fenceEdit, active: !fenceEdit.active })}
            />
            Active
          </label>
          <div style={{ display: 'flex', gap: 6 }}>
            <button type="submit" className="btn btn--sm" disabled={fenceBusy}>
              {fenceBusy ? 'Saving…' : 'Save'}
            </button>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setFenceEdit(null)}>
              Cancel
            </button>
          </div>
        </form>
      )}
    </div>
  );
  // One image-overlay row — shared by the OVERLAYS tab and the Overlays
  // section of an expanded mission. The eye and the always-visible opacity
  // slider write the SHARED server state (every operator sees the result);
  // the slider repaints the raster live and debounces its save.
  const renderOvlRow = (o) => (
    <div key={o.id}>
      <div
        className="member obj-row"
        onContextMenu={(e) => {
          e.preventDefault();
          openCtxMenu('overlay', o, e);
        }}
      >
        <span className="member__avatar obj-chip">
          <span className="obj-chip__swatch" style={{ background: o.enabled ? '#38bdf8' : '#64748b' }} />
        </span>
        <div className="member__main">
          <div className="member__name">{o.name}</div>
          <div className="member__meta">
            <span className="obj-row__type">image overlay</span>
            {o.origin && (
              <>
                <span className="member__sep">•</span>
                <span>from {o.origin}</span>
              </>
            )}
            {!o.enabled && (
              <>
                <span className="member__sep">•</span>
                <span>HIDDEN FROM MAP</span>
              </>
            )}
          </div>
        </div>
        <div className="obj-actions">
          <button
            type="button"
            className="obj-btn"
            title="Go to on map"
            aria-label={`Go to overlay ${o.name} on the map`}
            onClick={() => ovlGoTo(o)}
          >
            ⌖
          </button>
          <button
            type="button"
            className={`obj-btn ${o.enabled ? 'obj-btn--active' : ''}`}
            title={o.enabled ? 'Shown on map — click to hide (all operators)' : 'Hidden from map — click to show (all operators)'}
            aria-label={`${o.enabled ? 'Hide' : 'Show'} overlay ${o.name} on the map`}
            onClick={() => toggleOvl(o)}
          >
            {o.enabled ? '◉' : '◌'}
          </button>
          <button
            type="button"
            className={`obj-btn ${ovlEdit?.id === o.id ? 'obj-btn--active' : ''}`}
            title="Rename overlay"
            aria-label={`Rename overlay ${o.name}`}
            onClick={() => setOvlEdit((cur) => (cur?.id === o.id ? null : { id: o.id, name: o.name || '' }))}
          >
            ✎
          </button>
          <button
            type="button"
            className="obj-btn obj-btn--danger"
            title="Delete overlay (removes the image for everyone)"
            aria-label={`Delete overlay ${o.name}`}
            onClick={() => removeOvl(o)}
          >
            ✕
          </button>
        </div>
      </div>
      <div style={{ display: 'flex', alignItems: 'center', gap: 8, padding: '0 10px 8px 46px' }}>
        <input
          type="range"
          min="0"
          max="100"
          value={o.opacityPct ?? 70}
          onChange={(e) => setOvlOpacity(o, Number(e.target.value))}
          style={{ flex: 1 }}
          aria-label={`Opacity of overlay ${o.name}`}
        />
        <span className="num" style={{ width: 36, textAlign: 'right', fontSize: 11, opacity: 0.8 }}>
          {o.opacityPct ?? 70}%
        </span>
      </div>
      {ovlEdit?.id === o.id && (
        <form onSubmit={saveOvlEdit} style={{ display: 'flex', gap: 6, padding: '0 10px 10px' }}>
          <input
            className="field__input"
            value={ovlEdit.name}
            onChange={(e) => setOvlEdit({ ...ovlEdit, name: e.target.value })}
            maxLength={64}
            style={{ flex: 1 }}
            aria-label="New overlay name"
          />
          <button type="submit" className="btn btn--sm" disabled={!ovlEdit.name.trim()}>Save</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setOvlEdit(null)}>Cancel</button>
        </form>
      )}
    </div>
  );

  const missionList = missions ?? [];
  const missionNames = missionList.map((m) => m.name);
  const memberList = members ?? [];
  const markerList = markers ?? [];
  const channelList = channels ?? [];
  // Feed-style channels (_AIS_, _<import batch>_…) seen on live frames but not
  // in the server channel list — appended to the filter so a plugin feed or an
  // imported batch (e.g. a data package's grid shapes) can be hidden from the
  // map as one unit.
  const feedChannels = useMemo(() => {
    const known = new Set(channelList.map((c) => c.name));
    const out = new Set();
    for (const f of markerList) {
      for (const n of f.channels || []) {
        if (n && n !== '__ANON__' && n.length > 2 && n.startsWith('_') && n.endsWith('_') && !known.has(n)) {
          out.add(n);
        }
      }
    }
    return [...out].sort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [markers, channels]);
  // Live (≤5 min) vs standby (5min-24h, ATAK backgrounded) — counts show
  // online only; standby rows render greyed in their own section. Both are
  // team-sorted; the online list also gets per-team section headers.
  const online = memberList.filter((m) => !isStale(m.lastSeen));
  const standby = memberList.filter((m) => isStale(m.lastSeen));
  const onlineGroups = groupByTeam(online);
  const standbySorted = groupByTeam(standby).flatMap((g) => g.members);

  // Match each active CasEvac to a member (senderUid, else callsign), and
  // surface any that match no roster member in their own section.
  const casevacList = casevacs ?? [];
  const casevacForMember = useMemo(() => {
    const byUid = new Map();
    for (const m of memberList) {
      const cs = String(m.callsign ?? '').trim().toLowerCase();
      const hit = casevacList.find((c) => {
        if (c.senderUid && c.senderUid === m.uid) return true;
        const cc = String(c.callsign ?? '').trim().toLowerCase();
        return cs && cc && (cc === cs || cc.startsWith(cs));
      });
      if (hit) byUid.set(m.uid, hit);
    }
    return byUid;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [members, casevacs]);
  // The right panel's tabs are config-driven: a new context (Geofences,
  // Sensors, …) is one entry here plus a body branch — no layout surgery.
  // CasEvac/Alerts are alert surfaces: their tabs appear only while they have
  // content (red), so the strip always fits the roster width.
  const alertList = alerts ?? [];
  const activeAlerts = alertList.filter((a) => a.active);
  const TABS = [
    { id: 'members', label: 'Members', count: online.length },
    { id: 'markers', label: 'Markers', count: markerList.length },
    { id: 'missions', label: 'Missions', count: missionList.length },
    { id: 'casevac', label: 'CasEvac', count: casevacList.length, alert: casevacList.length > 0 },
    { id: 'geofences', label: 'Geofences', count: geofences.length },
    { id: 'packages', label: 'Data Packages', count: dataPackages?.length ?? 0 },
    { id: 'overlays', label: 'Overlays', count: imgOverlays?.length ?? 0 },
    { id: 'video', label: 'Video', count: videos?.length ?? 0 },
    ...((gateways ?? []).length > 0
      ? [{ id: 'gateways', label: 'Gateways', count: gateways.length,
          alert: gateways.some((g) => g.health !== 'online') }]
      : []),
    { id: 'channels', label: 'Channels', count: channelList.length },
    { id: 'tools', label: 'Tools' },
    { id: 'mapstudio', label: 'Map Studio' },
    ...(activeAlerts.length > 0
      ? [{ id: 'alerts', label: 'Alerts', count: activeAlerts.length, alert: true }]
      : []),
  ];

  // If the viewed alert tab empties out (last casevac cancelled), fall back.
  // But DON'T bounce off a conditional tab (gateways) while its data is still
  // loading on a refresh — gateways is null until the first fetch returns, so
  // the tab isn't in the strip yet; wait for it before deciding it's gone.
  useEffect(() => {
    if (tab === 'gateways' && gateways == null) return;
    if (!TABS.some((t) => t.id === tab)) setTab('members');
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tab, casevacList.length, activeAlerts.length, gateways]);

  const contacts = useMemo(
    () =>
      [
        ...new Set(
          online
            .filter((m) => String(m.callsign ?? '').trim())
            .map((m) => m.callsign.trim())
        ),
      ].sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [members]
  );

  // Close the per-row contact/mission lists and edit form on click-away/Esc.
  useEffect(() => {
    if (!sendFor && !editFor && !missionFor) return undefined;
    const onDown = (e) => {
      if (sendFor && !e.target.closest?.('.obj-send')) setSendFor(null);
      if (editFor && !e.target.closest?.('.obj-edit')) setEditFor(null);
      if (missionFor && !e.target.closest?.('.obj-mission')) setMissionFor(null);
    };
    const onKey = (e) => {
      if (e.key === 'Escape') {
        setSendFor(null);
        setEditFor(null);
        setMissionFor(null);
      }
    };
    window.addEventListener('mousedown', onDown);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('mousedown', onDown);
      window.removeEventListener('keydown', onKey);
    };
  }, [sendFor, editFor, missionFor]);

  const doSend = async (uid, callsign) => {
    setSendFor(null);
    const res = await sendCot(uid, callsign);
    setFeedback({
      uid,
      ok: res.ok,
      label: res.ok ? (callsign ? `SENT → ${callsign}` : 'SENT TO ALL') : 'SEND FAILED',
    });
    setTimeout(() => setFeedback((f) => (f && f.uid === uid ? null : f)), 1500);
  };

  const doAddToMission = async (uid, name) => {
    setMissionFor(null);
    const res = await addMissionItems(name, [uid]);
    setFeedback({
      uid,
      ok: res.ok,
      label: res.ok ? `ADDED → ${name}` : 'ADD FAILED',
    });
    if (res.ok && onMissionsChanged) onMissionsChanged();
    setTimeout(() => setFeedback((f) => (f && f.uid === uid ? null : f)), 1500);
  };

  // MARKERS tab: filter by the search box, then group by type (a plugin/feed
  // channel counts as a type). Groups are collapsed by default.
  const markerGroups = useMemo(() => {
    // uid → mission name, so mission items group under their mission.
    const uidToMission = new Map();
    for (const [name, frames] of Object.entries(missionItems ?? {})) {
      for (const f of frames ?? []) if (f?.uid) uidToMission.set(f.uid, name);
    }
    const q = markerQuery.trim().toLowerCase();
    const filtered = q
      ? markerList.filter((c) =>
          (c.callsign || '').toLowerCase().includes(q) ||
          (c.uid || '').toLowerCase().includes(q) ||
          (c.type || '').toLowerCase().includes(q) ||
          markerGroupKey(c, uidToMission).toLowerCase().includes(q))
      : markerList;
    const g = new Map();
    for (const c of filtered) {
      const k = markerGroupKey(c, uidToMission);
      if (!g.has(k)) g.set(k, []);
      g.get(k).push(c);
    }
    return [...g.entries()]
      .map(([key, items]) => ({ key, items, isMission: key.startsWith('Mission · ') }))
      .sort((a, b) => a.key.localeCompare(b.key));
  }, [markerList, markerQuery, missionItems]);

  const toggleType = (key) =>
    setOpenTypes((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });

  // opts lets other tabs reuse the full marker row with context-specific
  // bits: the missions tab overrides the right-click menu and appends a
  // remove-from-mission action while keeping search/edit/send/go-to intact.
  const renderMarkerRow = (c, opts = {}) => (
    <MarkerRow
      key={c.uid}
      c={c}
      onDelete={onDeleteMarker}
      contacts={contacts}
      sendOpen={sendFor === c.uid}
      onToggleSend={() => {
        setEditFor(null);
        setMissionFor(null);
        setSendFor((v) => (v === c.uid ? null : c.uid));
      }}
      onSend={doSend}
      editOpen={editFor === c.uid}
      onToggleEdit={() => {
        setSendFor(null);
        setMissionFor(null);
        setEditFor((v) => (v === c.uid ? null : c.uid));
      }}
      missionNames={missionNames}
      missionOpen={missionFor === c.uid}
      onToggleMission={() => {
        setSendFor(null);
        setEditFor(null);
        setMissionFor((v) => (v === c.uid ? null : c.uid));
      }}
      onAddToMission={doAddToMission}
      feedback={feedback && feedback.uid === c.uid ? feedback : null}
      onGoTo={onGoTo}
      onMenu={opts.onMenu ?? ((item, e) => openCtxMenu('marker', item, e))}
      extraAction={opts.extraAction}
    />
  );

  const createNewMission = async (e) => {
    e.preventDefault();
    const name = newMission.trim();
    if (!name || missionBusy) return;
    setMissionBusy(true);
    setMissionError(null);
    const res = await createMission({ name });
    setMissionBusy(false);
    if (res.ok) {
      setNewMission('');
      if (onMissionsChanged) onMissionsChanged();
    } else {
      setMissionError(res.body?.error || `Create failed (HTTP ${res.status || '—'}).`);
    }
  };

  const removeMission = async (m) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete mission ${m.name}? Its items stay on the board.`))) return;
    await deleteMission(m.id);
    if (onMissionsChanged) onMissionsChanged();
  };

  const removeItemFromMission = async (m, f) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Remove ${f.callsign || f.uid} from ${m.name}?`))) return;
    await removeMissionItem(m.name, f.uid);
    if (onMissionsChanged) onMissionsChanged();
  };

  if (collapsed) {
    return (
      <aside className="roster roster--collapsed">
        <button
          type="button"
          className="roster__collapse"
          onClick={onToggleCollapse}
          aria-label="Expand roster"
          title="Expand roster"
        >
          ‹
        </button>
        <div className="roster__collapsed-rail">
          <span className="roster__collapsed-count">
            MEMBERS <b>{online.length}</b>
          </span>
          <span className="roster__collapsed-count">
            MARKERS <b>{markerList.length}</b>
          </span>
          <span className="roster__collapsed-count">
            MISSIONS <b>{missionList.length}</b>
          </span>
        </div>
      </aside>
    );
  }

  return (
    <aside className="roster">
      <button
        type="button"
        className="roster__collapse"
        onClick={onToggleCollapse}
        aria-label="Collapse roster"
        title="Collapse roster"
      >
        ›
      </button>
      <div className="roster__tabs">
        {TABS.map((t) => (
          <button
            key={t.id}
            type="button"
            className={`roster__tab ${tab === t.id ? 'roster__tab--active' : ''}`}
            onClick={() => setTab(t.id)}
          >
            {t.label}
            {t.count != null && (
              <span className={`count ${t.alert ? 'count--alert' : ''}`}>
                {t.count > 9999 ? `${Math.round(t.count / 1000)}k` : t.count > 999 ? `${(t.count / 1000).toFixed(1)}k` : t.count}
              </span>
            )}
          </button>
        ))}
      </div>

      <div className="roster__body">
        {tab === 'members' ? (
          <>
            <div className="roster__section-head">Team · On Network</div>
            {online.length === 0 ? (
              <div className="roster__empty">No devices reporting presence.</div>
            ) : (
              onlineGroups.map((g) => (
                <div key={g.name || '(none)'}>
                  <div className="roster__team-head">
                    <span
                      className="roster__team-dot"
                      style={{ background: g.name ? teamColor(g.name) : 'var(--ink-muted)' }}
                    />
                    {g.name || 'No team'}
                  </div>
                  {g.members.map((m) => (
                    <MemberRow
                      key={m.uid}
                      m={m}
                      casevac={casevacForMember.get(m.uid)}
                      onCancelCasevac={onCancelCasevac}
                      onMenu={openMemberMenu}
                    />
                  ))}
                </div>
              ))
            )}
            {standbySorted.length > 0 && (
              <>
                <div className="roster__section-head">Standby · Seen 24h</div>
                {standbySorted.map((m) => (
                  <MemberRow
                    key={m.uid}
                    m={m}
                    standby
                    casevac={casevacForMember.get(m.uid)}
                    onCancelCasevac={onCancelCasevac}
                    onMenu={openMemberMenu}
                  />
                ))}
              </>
            )}
          </>
        ) : tab === 'markers' ? (
          <>
            <div style={{ padding: '8px 10px 4px' }}>
              <input
                className="field__input"
                type="search"
                placeholder="Search markers…"
                value={markerQuery}
                onChange={(e) => setMarkerQuery(e.target.value)}
                style={{ width: '100%' }}
              />
            </div>
            {/* Geofences surface here too (they also have their own Fences tab) —
                a collapsible group above the marker type groups. */}
            {geofences.length > 0 && (
              <div>
                <div
                  style={{
                    display: 'flex', alignItems: 'center', gap: 8, width: '100%',
                    padding: '5px 10px', background: 'rgba(255,255,255,0.03)',
                    borderTop: '1px solid var(--line, #26303a)',
                    color: 'var(--ink-secondary, #9fb0bd)', fontSize: 11,
                    letterSpacing: '0.08em', textTransform: 'uppercase',
                  }}
                >
                  <button
                    type="button"
                    onClick={() => toggleType('Geofences')}
                    style={{
                      display: 'flex', alignItems: 'center', gap: 8, flex: 1,
                      background: 'none', border: 'none', color: 'inherit',
                      font: 'inherit', letterSpacing: 'inherit', textTransform: 'inherit',
                      cursor: 'pointer', textAlign: 'left', padding: 0,
                    }}
                  >
                    <span style={{ width: 10, opacity: 0.8 }}>{openTypes.has('Geofences') ? '▾' : '▸'}</span>
                    <span style={{ flex: 1, fontWeight: 700 }}>Geofences</span>
                    <span style={{ opacity: 0.7 }}>{geofences.length}</span>
                  </button>
                </div>
                {openTypes.has('Geofences') && geofences.map(renderFenceRow)}
              </div>
            )}
            {markerList.length === 0 ? (
              <div className="roster__empty">No markers on the board.</div>
            ) : markerGroups.length === 0 ? (
              <div className="roster__empty">No markers match “{markerQuery}”.</div>
            ) : (
              markerGroups.map(({ key, items, isMission }) => {
                // Search auto-expands matching groups; otherwise collapsed by default.
                const open = markerQuery.trim() !== '' || openTypes.has(key);
                return (
                  <div key={key}>
                    <div
                      style={{
                        display: 'flex', alignItems: 'center', gap: 8, width: '100%',
                        padding: '5px 10px', background: 'rgba(255,255,255,0.03)',
                        borderTop: '1px solid var(--line, #26303a)',
                        color: 'var(--ink-secondary, #9fb0bd)', fontSize: 11,
                        letterSpacing: '0.08em', textTransform: 'uppercase',
                      }}
                    >
                      <button
                        type="button"
                        onClick={() => toggleType(key)}
                        style={{
                          display: 'flex', alignItems: 'center', gap: 8, flex: 1,
                          background: 'none', border: 'none', color: 'inherit',
                          font: 'inherit', letterSpacing: 'inherit', textTransform: 'inherit',
                          cursor: 'pointer', textAlign: 'left', padding: 0,
                        }}
                      >
                        <span style={{ width: 10, opacity: 0.8 }}>{open ? '▾' : '▸'}</span>
                        <span style={{ flex: 1, fontWeight: 700 }}>{key}</span>
                        <span style={{ opacity: 0.7 }}>{items.length}</span>
                      </button>
                      {/* Mission groups are managed in the Missions tab (hide/delete
                          there) — no duplicate bulk actions layered here. */}
                      {!isMission && (
                        <button
                          type="button"
                          className="obj-btn obj-btn--danger"
                          title={`Delete all ${items.length} in ${key}`}
                          onClick={async () => {
                            // eslint-disable-next-line no-alert
                            if (!(await confirm(`Delete all ${items.length} markers in ${key}?`))) return;
                            for (const c of items) await onDeleteMarker?.(c.uid);
                          }}
                        >
                          ✕
                        </button>
                      )}
                    </div>
                    {open && items.map(renderMarkerRow)}
                  </div>
                );
              })
            )}
          </>
        ) : tab === 'geofences' ? (
          <>
            <div className="roster__section-head">Geofences</div>
            {geofences.length === 0 ? (
              <div className="roster__empty">No geofences. Draw one with the ⬡ map tool.</div>
            ) : (
              geofences.map(renderFenceRow)
            )}
          </>
        ) : tab === 'packages' ? (
          <>
            <div className="roster__section-head">Data Packages</div>
            {dataPackages == null ? (
              <div className="roster__empty">Loading…</div>
            ) : dataPackages.length === 0 ? (
              <div className="roster__empty">No data packages yet — upload via Admin → Data Packages or Import.</div>
            ) : (
              dataPackages.map((p) => (pkgEdit?.id === p.id ? (
                <form
                  key={p.id}
                  className="form"
                  onSubmit={savePkgEdit}
                  style={{ border: '1px solid var(--line, #26303a)', borderRadius: 8, padding: 8, margin: '4px 0' }}
                >
                  <label className="field">
                    <span className="field__label">Name</span>
                    <input className="field__input" autoFocus value={pkgEdit.name}
                      onChange={(ev) => setPkgEdit({ ...pkgEdit, name: ev.target.value })} />
                  </label>
                  <label className="field">
                    <span className="field__label">Groups (comma separated · empty = everyone)</span>
                    <input className="field__input" value={pkgEdit.groups}
                      onChange={(ev) => setPkgEdit({ ...pkgEdit, groups: ev.target.value })} />
                  </label>
                  <div className="form-actions">
                    <button className="btn btn--sm" type="submit" disabled={pkgBusy}>{pkgBusy ? 'Saving…' : 'Save'}</button>
                    <button className="btn btn--ghost btn--sm" type="button" onClick={() => setPkgEdit(null)}>Cancel</button>
                  </div>
                </form>
              ) : (
                <div
                  key={p.id}
                  className="member obj-row"
                  onContextMenu={(e) => { e.preventDefault(); openCtxMenu('package', p, e); }}
                >
                  <div className="member__main">
                    <div className="member__name">{p.name}</div>
                    <div className="member__meta">
                      <span>{humanBytes(p.sizeBytes)}</span>
                      <span className="member__sep">•</span>
                      <span>{(p.assignedGroups ?? p.groups ?? []).join(', ') || 'everyone'}</span>
                    </div>
                  </div>
                  <div className="obj-actions">
                    <button type="button" className={`obj-btn ${pkgShown.has(p.id) ? 'obj-btn--active' : ''}`}
                      title={pkgShown.has(p.id) ? 'Contents shown on map — click to hide' : 'Show contents on the map'}
                      aria-label={`${pkgShown.has(p.id) ? 'Hide' : 'Show'} ${p.name} on the map`}
                      onClick={() => togglePkgOnMap(p)}>{pkgShown.has(p.id) ? '◉' : '◌'}</button>
                    <button type="button" className="obj-btn" title="Download package"
                      aria-label={`Download ${p.name}`}
                      onClick={() => downloadDataPackage(p.id, p.name)}>⇓</button>
                    <button type="button" className="obj-btn" title="Edit name / groups"
                      aria-label={`Edit ${p.name}`}
                      onClick={() => setPkgEdit({
                        id: p.id,
                        name: p.name || '',
                        groups: (p.assignedGroups ?? p.groups ?? []).join(', '),
                      })}>✎</button>
                    <button type="button" className="obj-btn obj-btn--danger" title="Delete package"
                      aria-label={`Delete ${p.name}`}
                      onClick={() => removePkg(p)}>✕</button>
                  </div>
                </div>
              )))
            )}
          </>
        ) : tab === 'overlays' ? (
          <>
            <div className="roster__section-head">Imported Overlays · Shared</div>
            {imgOverlays == null ? (
              <div className="roster__empty">Loading overlays…</div>
            ) : imgOverlays.length === 0 ? (
              <div className="roster__empty">
                No image overlays. Import a KMZ (or a data package containing
                one) with georeferenced imagery via Admin → Import.
              </div>
            ) : (
              imgOverlays.map((o) => renderOvlRow(o))
            )}
          </>
        ) : tab === 'video' ? (
          <>
            <div className="roster__section-head">Video Feeds · Server</div>
            {videos == null ? (
              <div className="roster__empty">Loading feeds…</div>
            ) : videos.length === 0 ? (
              <div className="roster__empty">
                No video feeds. Open the map's Video tool (▶ in the left rail)
                or right-click the map → “Place video feed here”.
              </div>
            ) : (
              videos.map((v) => (
                <div
                  key={v.id}
                  className="member"
                  onContextMenu={(e) => { e.preventDefault(); openCtxMenu('video', v, e); }}
                >
                  <span className="member__avatar">▶</span>
                  <div className="member__main">
                    <div className="member__name">{v.alias}</div>
                    <div className="member__meta">
                      <span>{String(v.protocol || '').toUpperCase()}</span>
                      {v.active === false && (
                        <>
                          <span className="member__sep">•</span>
                          <span>IDLE</span>
                        </>
                      )}
                      {v.lat != null && (
                        <>
                          <span className="member__sep">•</span>
                          <span>ON MAP</span>
                        </>
                      )}
                    </div>
                  </div>
                  <div className="obj-actions">
                    {videoFeedback && videoFeedback.id === v.id ? (
                      <span className={`obj-feedback ${videoFeedback.ok ? '' : 'obj-feedback--fail'}`}>
                        {videoFeedback.label}
                      </span>
                    ) : (
                      <>
                        <button
                          type="button"
                          className="obj-btn"
                          title="Watch (opens the map's video player)"
                          aria-label={`Watch ${v.alias}`}
                          onClick={() => window.dispatchEvent(
                            new CustomEvent('fttak:video-watch', { detail: { uid: v.uid } })
                          )}
                        >
                          ▶
                        </button>
                        {v.lat != null && (
                          <button
                            type="button"
                            className="obj-btn"
                            title="Go to on map"
                            aria-label={`Go to ${v.alias}`}
                            onClick={() => onGoTo?.({ lat: v.lat, lon: v.lon })}
                          >
                            ⌖
                          </button>
                        )}
                        <button
                          type="button"
                          className="obj-btn"
                          title="Broadcast to every TAK client"
                          aria-label={`Broadcast ${v.alias}`}
                          onClick={() => broadcastVideoRow(v)}
                        >
                          ⇡
                        </button>
                        <button
                          type="button"
                          className="obj-btn"
                          title="Edit (opens the map's video editor)"
                          aria-label={`Edit ${v.alias}`}
                          onClick={() => window.dispatchEvent(
                            new CustomEvent('fttak:video-edit', { detail: { uid: v.uid } })
                          )}
                        >
                          ✎
                        </button>
                        <button
                          type="button"
                          className="obj-btn obj-btn--danger"
                          title="Delete feed"
                          aria-label={`Delete ${v.alias}`}
                          onClick={() => removeVideoRow(v)}
                        >
                          ✕
                        </button>
                      </>
                    )}
                  </div>
                </div>
              ))
            )}
          </>
        ) : tab === 'gateways' ? (
          <>
            <div className="roster__section-head">CoT Gateways</div>
            <div className="roster-tools">
              <button type="button" className="roster-tools__btn"
                title="View ALL logs from every gateway at once"
                aria-label="View all gateway logs"
                onClick={() => setAllGwLogsOpen(true)}>
                <span className="roster-tools__icon" aria-hidden="true">📜</span>
                <span>All logs</span>
              </button>
              <button type="button" className="roster-tools__btn"
                title="View ALL message queues from every gateway & node at once"
                aria-label="View all gateway message queues"
                onClick={() => setAllGwQueuesOpen(true)}>
                <span className="roster-tools__icon" aria-hidden="true">📨</span>
                <span>All queues</span>
              </button>
            </div>
            {(gateways ?? []).length === 0 ? (
              <div className="roster__empty">No gateways configured.</div>
            ) : gateways.map((g) => {
              const color = g.health === 'online' ? 'var(--status-ok, #35c3b0)'
                : g.health === 'degraded' ? 'var(--status-warning, #e0a030)'
                  : 'var(--status-fault, #ef4444)';
              const located = Number.isFinite(g.config?.lat) && Number.isFinite(g.config?.lon);
              // Arm click-to-place: TakMap shows a crosshair + hint, and the next
              // map click drops the gateway there (handled by onPlaceAt above).
              const armPlace = () => window.dispatchEvent(
                new CustomEvent('fttak:place-gateway', { detail: { id: g.id, name: g.name } }));
              return (
                <div key={g.id} className="member obj-row"
                  onContextMenu={(e) => { e.preventDefault(); openCtxMenu('gateway', g, e); }}>
                  <span className="member__avatar" style={{ display: 'inline-flex', alignItems: 'center', justifyContent: 'center' }}>
                    <span style={{ width: 11, height: 11, borderRadius: '50%', background: color,
                      boxShadow: g.health === 'online' ? `0 0 6px ${color}` : 'none' }} />
                  </span>
                  <div className="member__main">
                    <div className="member__name">{g.name}</div>
                    <div className="member__meta">
                      <span>{g.type}</span>
                      <span className="member__sep">•</span>
                      <span>{g.health || 'unknown'}</span>
                      {g.status?.nodes != null && (<><span className="member__sep">•</span><span>{g.status.nodes} nodes</span></>)}
                    </div>
                    <div className="member__meta">
                      <span>{g.lastHeartbeat ? `seen ${relativeTime(g.lastHeartbeat)}` : 'never seen'}</span>
                      {g.version && (<><span className="member__sep">•</span><span>{g.version}</span></>)}
                    </div>
                  </div>
                  <div className="obj-actions">
                    {located && (
                      <button type="button" className="obj-btn" title="Go to on map"
                        onClick={() => onGoTo?.({ lat: g.config.lat, lon: g.config.lon })}>⌖</button>
                    )}
                    <button type="button" className="obj-btn"
                      title={located ? 'Move this gateway — click, then click the map' : 'Place this gateway on the map — click, then click the map (admin)'}
                      onClick={armPlace}>📍</button>
                  </div>
                </div>
              );
            })}
          </>
        ) : tab === 'channels' ? (
          <>
            <div className="roster__section-head">Channels · Map Visibility</div>
            <ChannelFilter channels={channelList} extra={feedChannels} />
          </>
        ) : tab === 'tools' ? (
          <RosterTools onShowPackages={() => setTab('packages')} onGoTo={onGoTo} />
        ) : tab === 'mapstudio' ? (
          <>
            <div className="roster__section-head">Map Studio</div>
            <MapStudioContent map={map} />
          </>
        ) : tab === 'casevac' ? (
          <>
            <div className="roster__section-head roster__section-head--alert">
              Active CasEvacs · {casevacList.length}
            </div>
            {casevacList.length === 0 ? (
              <div className="roster__empty">No active CasEvacs.</div>
            ) : (
              casevacList.map((c) => (
                <div key={c.uid}>
                  <div
                    className="member cev-row"
                    onContextMenu={(e) => {
                      e.preventDefault();
                      openCtxMenu('casevac', c, e);
                    }}
                  >
                    <span className="member__avatar cev-row__avatar">✚</span>
                    <div className="member__main">
                      <div className="member__name">{c.title || c.callsign || c.uid}</div>
                      <div className="member__meta">
                        <span className="member__status member__status--alert">MEDEVAC</span>
                        <span className="member__sep">•</span>
                        <span>{casevacUrgency(c.medevac).label}</span>
                      </div>
                    </div>
                    <div className="obj-side">
                      <div className="obj-actions">
                        {feedback && feedback.uid === c.uid ? (
                          <span className={`obj-feedback ${feedback.ok ? '' : 'obj-feedback--fail'}`}>
                            {feedback.label}
                          </span>
                        ) : (
                          <>
                            <button
                              type="button"
                              className="obj-btn"
                              title="Go to on map"
                              aria-label={`Go to CasEvac ${c.title || c.callsign || c.uid} on the map`}
                              onClick={() => onGoTo?.({ lat: c.lat, lon: c.lon })}
                            >
                              ⌖
                            </button>
                            <button
                              type="button"
                              className="obj-btn"
                              title="Broadcast to all TAK clients"
                              aria-label={`Broadcast CasEvac ${c.title || c.callsign || c.uid}`}
                              onClick={() => doSend(c.uid, null)}
                            >
                              ⇡
                            </button>
                            <button
                              type="button"
                              className={`obj-btn ${cevEditFor === c.uid ? 'obj-btn--active' : ''}`}
                              title="Edit CasEvac (9-line)"
                              aria-label={`Edit CasEvac ${c.title || c.callsign || c.uid}`}
                              onClick={() => setCevEditFor((v) => (v === c.uid ? null : c.uid))}
                            >
                              ✎
                            </button>
                            <CasevacBadge casevac={c} onCancel={onCancelCasevac} />
                          </>
                        )}
                      </div>
                      <div className="obj-time">{relativeTime(c.receivedAt || c.timestamp)}</div>
                    </div>
                  </div>
                  {cevEditFor === c.uid && (
                    <div style={{ padding: '0 10px 8px' }}>
                      {/* Save = replace: create the new casevac first, then delete the
                          old uid via the App handler (which also prunes its state). */}
                      <CasevacEditForm
                        casevac={c}
                        onReplaced={(uid) => onCancelCasevac?.(uid)}
                        onClose={() => setCevEditFor(null)}
                      />
                    </div>
                  )}
                </div>
              ))
            )}
          </>
        ) : tab === 'alerts' ? (
          <>
            <div className="roster__section-head roster__section-head--alert">Emergency Alerts</div>
            {alertList.length === 0 ? (
              <div className="roster__empty">No emergency alerts.</div>
            ) : (
              alertList.map((a) => (
                <div className="member" key={a.uid}>
                  <span className="member__avatar cev-row__avatar">⚠</span>
                  <div className="member__main">
                    <div className="member__name">{a.callsign || a.uid}</div>
                    <div className="member__meta">
                      <span className={`member__status ${a.active ? 'member__status--alert' : ''}`}>
                        {a.active ? alertTypeLabel(a.type) : 'CLEARED'}
                      </span>
                      <span className="member__sep">•</span>
                      <span>{coord(a.lat, a.lon)}</span>
                    </div>
                  </div>
                  <div className="obj-side">
                    {a.active && onCancelAlert && (
                      <button
                        type="button"
                        className="btn btn--ghost btn--sm"
                        onClick={() => onCancelAlert(a.uid)}
                        title="Clear this emergency server-side"
                      >
                        Cancel
                      </button>
                    )}
                    <div className="obj-time">{relativeTime(a.receivedAt || a.time)}</div>
                  </div>
                </div>
              ))
            )}
          </>
        ) : (
          <>
            <div className="roster__section-head">Missions · Shared Boards</div>
            <form className="mission-new" onSubmit={createNewMission}>
              <input
                className="field__input"
                value={newMission}
                onChange={(e) => {
                  setNewMission(e.target.value);
                  setMissionError(null);
                }}
                placeholder="New mission name…"
                maxLength={64}
              />
              <button
                type="submit"
                className="btn btn--sm"
                disabled={missionBusy || !newMission.trim()}
              >
                {missionBusy ? 'Adding' : 'Add'}
              </button>
            </form>
            {missionError && <div className="mission-new__error">{missionError}</div>}
            {missionList.length === 0 ? (
              <div className="roster__empty">No missions yet.</div>
            ) : (
              missionList.map((m) => (
                <MissionRow
                  key={m.id ?? m.name}
                  m={m}
                  items={missionItems?.[m.name] ?? null}
                  detail={missionDetails?.[m.name] ?? null}
                  expanded={expandedMissions?.includes(m.name)}
                  hidden={hiddenMissions?.includes(m.name)}
                  onToggleExpand={() => onToggleMissionExpanded?.(m.name)}
                  onToggleHidden={() => onToggleMissionHidden?.(m.name)}
                  onDelete={() => removeMission(m)}
                  onRemoveItem={(f) => removeItemFromMission(m, f)}
                  onChanged={onMissionsChanged}
                  onMenu={(mm, e) => openCtxMenu('mission', mm, e)}
                  onItemMenu={(f, e) => openCtxMenu('missionItem', { f, mission: m }, e)}
                  editRequest={missionEditFor === m.name}
                  onEditHandled={() => setMissionEditFor(null)}
                  renderItem={renderMarkerRow}
                  overlays={ovlForMission(m)}
                  renderOverlay={renderOvlRow}
                />
              ))
            )}
          </>
        )}
      </div>
      {ctxMenu && createPortal(
        (() => {
          const { kind, item } = ctxMenu;
          const close = () => setCtxMenu(null);
          const act = (fn) => () => {
            fn();
            close();
          };
          const title =
            kind === 'fence' ? item.name
            : kind === 'casevac' ? `MEDEVAC · ${item.title || item.callsign || item.uid}`
            : kind === 'mission' ? `MISSION · ${item.name}`
            : kind === 'missionItem' ? (item.f.callsign || item.f.uid)
            : kind === 'overlay' ? `OVERLAY · ${item.name}`
            : kind === 'gateway' ? `GATEWAY · ${item.name}`
            : kind === 'package' ? `PACKAGE · ${item.name}`
            : kind === 'video' ? `VIDEO · ${item.alias}`
            : item.callsign || item.uid;
          return (
            <div
              className="member-menu"
              style={{
                left: Math.min(ctxMenu.x, window.innerWidth - 200),
                top: Math.min(ctxMenu.y, window.innerHeight - 220),
              }}
            >
              <div className="member-menu__head">{title}</div>
              {kind === 'member' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => onChatWith?.(item))}>
                    💬 Chat
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => onGoTo?.(item))}>
                    ◎ Go to on map
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => navigator.clipboard?.writeText(item.uid))}>
                    ⧉ Copy UID
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(async () => {
                      // eslint-disable-next-line no-alert
                      if (!(await confirm(`Delete device "${item.callsign || item.uid}"?\nThis revokes its certificate and drops its connection — it can't reconnect until re-enrolled.`))) return;
                      const res = await deleteEud(item.uid);
                      // eslint-disable-next-line no-alert
                      if (!res.ok) window.alert(res.body?.error || 'Could not delete this device (not permitted).');
                    })}
                  >
                    🗑 Delete device
                  </button>
                </>
              )}
              {kind === 'marker' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => onGoTo?.(item))}>
                    ◎ Go to on map
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => doSend(item.uid, null))}>
                    ⇡ Broadcast
                  </button>
                  <button
                    type="button"
                    className="member-menu__item"
                    onClick={act(() => {
                      setSendFor(null);
                      setMissionFor(null);
                      setEditFor(item.uid);
                    })}
                  >
                    ✎ Edit
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => navigator.clipboard?.writeText(item.uid))}>
                    ⧉ Copy UID
                  </button>
                  {onDeleteMarker && (
                    <button
                      type="button"
                      className="member-menu__item member-menu__item--danger"
                      onClick={act(async () => {
                        // eslint-disable-next-line no-alert
                        if (!(await confirm(`Delete ${item.callsign || item.uid} from the board?`))) return;
                        onDeleteMarker(item.uid);
                      })}
                    >
                      ✕ Delete
                    </button>
                  )}
                </>
              )}
              {kind === 'fence' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => fenceGoTo(item))}>
                    ◎ Go to on map
                  </button>
                  <button
                    type="button"
                    className="member-menu__item"
                    onClick={act(() =>
                      setFenceEdit({
                        id: item.id,
                        shape: item.shape,
                        name: item.name || '',
                        radius: Math.round(item.radiusMeters) || 0,
                        trigger: item.trigger || 'both',
                        active: item.active !== false,
                      }))}
                  >
                    ✎ Edit
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => toggleFenceNotify(item))}>
                    {notifyIds.has(item.id) ? '🔕 Zone alerts off' : '🔔 Zone alerts on'}
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => sendFenceToAtak(item))}>
                    📡 Send to ATAK now
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => toggleFenceActive(item))}>
                    {item.active !== false ? '⏸ Disable' : '▶ Enable'}
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(() => removeGeofence(item))}
                  >
                    ✕ Delete
                  </button>
                </>
              )}
              {kind === 'overlay' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => ovlGoTo(item))}>
                    ◎ Go to on map
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => toggleOvl(item))}>
                    {item.enabled ? '◌ Hide on map' : '◉ Show on map'}
                  </button>
                  <button
                    type="button"
                    className="member-menu__item"
                    onClick={act(() => setOvlEdit({ id: item.id, name: item.name || '' }))}
                  >
                    ✎ Rename
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(() => removeOvl(item))}
                  >
                    ✕ Delete
                  </button>
                </>
              )}
              {kind === 'gateway' && (
                <>
                  {Number.isFinite(item.config?.lat) && Number.isFinite(item.config?.lon) && (
                    <button type="button" className="member-menu__item"
                      onClick={act(() => onGoTo?.({ lat: item.config.lat, lon: item.config.lon }))}>
                      ◎ Go to on map
                    </button>
                  )}
                  <button type="button" className="member-menu__item" onClick={act(() => {
                    window.dispatchEvent(new CustomEvent('fttak:place-gateway',
                      { detail: { id: item.id, name: item.name } }));
                  })}>
                    📍 Place on map — click the map
                  </button>
                  {Number.isFinite(item.config?.lat) && Number.isFinite(item.config?.lon) && (
                    <button type="button" className="member-menu__item" onClick={act(async () => {
                      await updateGateway(item.id, { config: { ...(item.config || {}), lat: null, lon: null } });
                      window.dispatchEvent(new CustomEvent('fttak:gateways-changed'));
                    })}>
                      ◌ Remove from map
                    </button>
                  )}
                  <button type="button" className="member-menu__item" onClick={act(() => setGatewayLogs({ id: item.id, name: item.name }))}>
                    📜 Logs
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => setGatewayMessages({ id: item.id, name: item.name }))}>
                    📨 View queue · every in/out message
                  </button>
                  <a className="member-menu__item" href="/admin/gateways" onClick={close}>
                    ⚙ Configure in admin
                  </a>
                </>
              )}
              {kind === 'package' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => togglePkgOnMap(item))}>
                    {pkgShown.has(item.id) ? '◉ Hide contents from map' : '◌ Show contents on map'}
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => downloadDataPackage(item.id, item.name))}>
                    ⇓ Download package
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => setPkgEdit({
                    id: item.id,
                    name: item.name || '',
                    groups: (item.assignedGroups ?? item.groups ?? []).join(', '),
                  }))}>
                    ✎ Edit name / groups
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(() => removePkg(item))}
                  >
                    ✕ Delete
                  </button>
                </>
              )}
              {kind === 'video' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => broadcastVideoRow(item))}>
                    ⇡ Broadcast to all
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => videoToPackage(item))}>
                    📦 Add to data package
                  </button>
                  {missionList.length === 0 ? (
                    <div className="member-menu__item" style={{ opacity: 0.55 }}>No missions to add to</div>
                  ) : (
                    <>
                      <div className="member-menu__sep" style={{ opacity: 0.55, fontSize: 11, padding: '4px 10px 2px' }}>Add to mission</div>
                      <div style={{ maxHeight: 180, overflowY: 'auto' }}>
                        {missionList.map((m) => (
                          <button key={m.id || m.name} type="button" className="member-menu__item" onClick={act(() => videoToMission(item, m.name))}>
                            → {m.name}
                          </button>
                        ))}
                      </div>
                    </>
                  )}
                </>
              )}
              {kind === 'mission' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => onToggleMissionExpanded?.(item.name))}>
                    {expandedMissions?.includes(item.name) ? '▾ Collapse' : '▸ Expand'}
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => onToggleMissionHidden?.(item.name))}>
                    {hiddenMissions?.includes(item.name) ? '◉ Show on map' : '◌ Hide on map'}
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(async () => {
                    // Re-add = actually re-PUBLISH the mission's items onto the
                    // map: POST /missions/{name}/restore (empty uids = all items)
                    // re-ingests each item's live-or-snapshotted CoT with a fresh
                    // timestamp. Un-hiding + a metadata refresh alone never put
                    // deleted/aged-out markers back — only re-ingestion does, so
                    // the old handler (hidden-toggle + onMissionsChanged) looked
                    // like a no-op for any mission whose markers weren't still live.
                    if (hiddenMissions?.includes(item.name)) onToggleMissionHidden?.(item.name);
                    await restoreMissionItems(item.name, []);
                    onMissionsChanged?.();
                  })}>
                    ⟳ Re-add to map
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => setMissionEditFor(item.name))}>
                    ✎ Edit
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(() => removeMission(item))}
                  >
                    ✕ Delete
                  </button>
                </>
              )}
              {kind === 'missionItem' && (
                <>
                  {Number.isFinite(item.f.lat) && Number.isFinite(item.f.lon) && (
                    <button type="button" className="member-menu__item" onClick={act(() => onGoTo?.(item.f))}>
                      ◎ Go to on map
                    </button>
                  )}
                  <button type="button" className="member-menu__item" onClick={act(() => doSend(item.f.uid, null))}>
                    ⇡ Broadcast to all
                  </button>
                  <button
                    type="button"
                    className="member-menu__item"
                    onClick={act(() => removeItemFromMission(item.mission, item.f))}
                  >
                    ⊖ Remove from {item.mission.name}
                  </button>
                  {onDeleteMarker && (
                    <button
                      type="button"
                      className="member-menu__item member-menu__item--danger"
                      onClick={act(async () => {
                        // eslint-disable-next-line no-alert
                        if (!(await confirm(`Delete ${item.f.callsign || item.f.uid} from the board?`))) return;
                        onDeleteMarker(item.f.uid);
                      })}
                    >
                      ✕ Delete from board
                    </button>
                  )}
                </>
              )}
              {kind === 'casevac' && (
                <>
                  <button type="button" className="member-menu__item" onClick={act(() => onGoTo?.({ lat: item.lat, lon: item.lon }))}>
                    ◎ Go to on map
                  </button>
                  <button type="button" className="member-menu__item" onClick={act(() => doSend(item.uid, null))}>
                    ⇡ Broadcast to all
                  </button>
                  <button
                    type="button"
                    className="member-menu__item"
                    onClick={act(() => {
                      setTab('casevac');
                      setCevEditFor(item.uid);
                    })}
                  >
                    ✎ Edit 9-line
                  </button>
                  <button
                    type="button"
                    className="member-menu__item member-menu__item--danger"
                    onClick={act(async () => {
                      // eslint-disable-next-line no-alert
                      if (!(await confirm(`Clear CasEvac ${item.title || item.callsign || item.uid}?`))) return;
                      onCancelCasevac?.(item.uid);
                    })}
                  >
                    ✕ Clear CasEvac
                  </button>
                </>
              )}
            </div>
          );
        })(),
        document.body,
      )}
      {gatewayLogs && createPortal(
        <div
          onClick={() => setGatewayLogs(null)}
          style={{ position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.55)', zIndex: 9999, display: 'flex', alignItems: 'center', justifyContent: 'center' }}
        >
          <div
            onClick={(e) => e.stopPropagation()}
            style={{ width: 'min(780px, 92vw)', maxHeight: '82vh', display: 'flex', flexDirection: 'column', background: 'var(--panel, #12151c)', border: '1px solid rgba(255,255,255,0.14)', borderRadius: 10, overflow: 'hidden' }}
          >
            <div style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '10px 14px', borderBottom: '1px solid rgba(255,255,255,0.1)' }}>
              <b style={{ flex: 1 }}>Gateway log · {gatewayLogs.name}</b>
              <span className="page-head__sub" style={{ fontSize: 11 }}>live · newest first</span>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setGatewayLogs(null)}>Close</button>
            </div>
            <pre
              ref={gwLogBoxRef}
              style={{ margin: 0, padding: 12, overflow: 'auto', fontSize: 11, lineHeight: 1.45, whiteSpace: 'pre-wrap', wordBreak: 'break-word', flex: 1, background: 'rgba(0,0,0,0.3)' }}
            >
              {gwLogText
                ? gwLogText.split('\n').reverse().join('\n')
                : (gwLogMeta && !gwLogMeta.exists
                  ? 'No logs yet — this gateway hasn’t pushed any. Update the daemon to a build that streams logs (fleet auto-update), then wait for its next push.'
                  : 'Loading…')}
              {gwLogText && gwLogMeta?.truncated ? '\n— older output truncated —' : ''}
            </pre>
          </div>
        </div>,
        document.body,
      )}

      {gatewayMessages && createPortal(
        <div
          style={{ position: 'fixed', inset: 0, background: 'rgba(0,0,0,0.55)', zIndex: 1000, display: 'flex', alignItems: 'center', justifyContent: 'center' }}
          onClick={() => setGatewayMessages(null)}
        >
          <div
            onClick={(e) => e.stopPropagation()}
            style={{ width: 'min(1000px, 95vw)', maxHeight: '85vh', display: 'flex', flexDirection: 'column', background: 'var(--panel, #12151c)', border: '1px solid rgba(255,255,255,0.14)', borderRadius: 10, overflow: 'hidden' }}
          >
            <div style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '10px 14px', borderBottom: '1px solid rgba(255,255,255,0.1)' }}>
              <b style={{ flex: 1 }}>Message queue · {gatewayMessages.name}</b>
              <span className="page-head__sub" style={{ fontSize: 11 }}>every in/out meshtastic message + delivery state · live</span>
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => setGatewayMessages(null)}>Close</button>
            </div>
            <div style={{ overflow: 'auto', flex: 1 }}>
              <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: 11 }}>
                <thead>
                  <tr style={{ textAlign: 'left', borderBottom: '1px solid rgba(255,255,255,0.12)' }}>
                    <th style={{ padding: 6 }}>Dir</th>
                    <th style={{ padding: 6 }}>Type</th>
                    <th style={{ padding: 6 }}>Idx</th>
                    <th style={{ padding: 6 }}>Channel</th>
                    <th style={{ padding: 6 }}>Sender</th>
                    <th style={{ padding: 6 }}>Text</th>
                    <th style={{ padding: 6 }}>Bridged</th>
                    <th style={{ padding: 6 }}>State</th>
                    <th style={{ padding: 6 }}>Detail</th>
                    <th style={{ padding: 6 }}>Time</th>
                  </tr>
                </thead>
                <tbody>
                  {(gatewayMsgs ?? []).map((m, i) => (
                    <tr key={m.id ?? i} style={{ borderBottom: '1px solid rgba(255,255,255,0.06)' }}>
                      <td style={{ padding: 6 }}>{m.direction === 'outbound' ? '→' : '←'}</td>
                      <td style={{ padding: 6 }}>{m.messageType || 'chat'}</td>
                      <td style={{ padding: 6 }}>{m.index}</td>
                      <td style={{ padding: 6 }}>{m.channel}</td>
                      <td style={{ padding: 6 }}>{m.sender}</td>
                      <td style={{ padding: 6, maxWidth: 260, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{m.text}</td>
                      <td style={{ padding: 6 }}>{m.bridged ? '✓' : '✕'}</td>
                      <td style={{ padding: 6 }}><b>{m.outcome}</b></td>
                      <td style={{ padding: 6, maxWidth: 220, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{m.detail || ''}</td>
                      <td style={{ padding: 6 }}>{m.updatedAt || m.createdAt}</td>
                    </tr>
                  ))}
                  {(gatewayMsgs ?? []).length === 0 && (
                    <tr><td colSpan={10} style={{ padding: 12, opacity: 0.6 }}>{gatewayMsgs === null ? 'Loading…' : 'No messages logged for this gateway yet.'}</td></tr>
                  )}
                </tbody>
              </table>
            </div>
          </div>
        </div>,
        document.body,
      )}
      {allGwLogsOpen && <GatewayAllLogsModal onClose={() => setAllGwLogsOpen(false)} />}
      {allGwQueuesOpen && <GatewayAllQueuesModal onClose={() => setAllGwQueuesOpen(false)} />}
    </aside>
  );
}
