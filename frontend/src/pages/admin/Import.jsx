// Universal importer: drop a KMZ/KML/zip/CoT/map-source file, the server
// classifies it into routable items, and you choose a destination for each —
// the live map board, a mission, the map-source library, or ignore — then Apply.
// Built for bulk: set-all / per-type / selected-rows controls fan one choice
// out over many rows (only rows whose kind accepts it), and "New mission…"
// routes items into a mission the server creates on apply.
//   POST /api/import/inspect  (multipart)  -> { importId, items:[…] }
//   POST /api/import/apply    { importId, items:[{ id, action }] }

import { useEffect, useMemo, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { inspectImport, applyImport, getMissionsOverview } from '../../api.js';

const KIND_LABEL = {
  geo: 'Geo overlay (KML)',
  overlay: 'Image overlay (KMZ)',
  mbtiles: 'Offline map (MBTiles)',
  cot: 'CoT objects',
  mapsource: 'Map source',
  manifest: 'Package manifest',
  cert: 'Certificate / key',
  file: 'File',
};

// Sentinel action: resolved to `mission:<typed name>` at apply time; the
// backend creates the mission if it doesn't exist yet.
const NEW_MISSION = 'newmission';

// A "pick an action" dropdown that never holds a value — it fires once and
// snaps back to its placeholder, so it reads as a command, not a state.
function BulkSelect({ placeholder, options, onPick, disabled }) {
  return (
    <select
      className="field__input"
      value=""
      onChange={(e) => e.target.value && onPick(e.target.value)}
      disabled={disabled || options.length === 0}
    >
      <option value="">{placeholder}</option>
      {options.map((o) => (
        <option key={o.value} value={o.value}>{o.label}</option>
      ))}
    </select>
  );
}

export default function Import() {
  const [inspecting, setInspecting] = useState(false);
  const [session, setSession] = useState(null); // { importId, file, items }
  const [plan, setPlan] = useState({}); // itemId -> action
  const [missions, setMissions] = useState([]);
  const [feedback, setFeedback] = useState(null);
  const [applying, setApplying] = useState(false);
  const [selected, setSelected] = useState(() => new Set()); // itemIds
  const [filter, setFilter] = useState('');
  const [newMissionName, setNewMissionName] = useState('');
  const fileRef = useRef(null);

  const loadMissions = () =>
    getMissionsOverview().then((m) => Array.isArray(m) && setMissions(m.map((x) => x.name).filter(Boolean)));
  useEffect(() => { loadMissions(); }, []);

  const onFile = async (e) => {
    const files = [...(e.target.files ?? [])];
    e.target.value = '';
    if (files.length === 0) return;
    setInspecting(true);
    setFeedback(null);
    setSession(null);
    setSelected(new Set());
    setFilter('');
    setNewMissionName('');
    const res = await inspectImport(files);
    setInspecting(false);
    if (res.ok && res.body?.items) {
      setSession(res.body);
      // Seed the plan with each item's default action.
      setPlan(Object.fromEntries(res.body.items.map((it) => [it.id, it.defaultAction])));
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Inspect failed (HTTP ${res.status || '—'}).` });
    }
  };

  const apply = async () => {
    if (!session) return;
    const name = newMissionName.trim();
    if (session.items.some((it) => plan[it.id] === NEW_MISSION) && !name) {
      setFeedback({ ok: false, msg: 'Name the new mission first (field above the table).' });
      return;
    }
    setApplying(true);
    setFeedback(null);
    const items = session.items
      .map((it) => ({ id: it.id, action: plan[it.id] === NEW_MISSION ? `mission:${name}` : plan[it.id] }))
      .filter((x) => x.action && x.action !== 'ignore');
    const res = await applyImport(session.importId, items);
    setApplying(false);
    if (res.ok) {
      const total = (res.body?.applied ?? []).reduce((n, a) => n + (a.ingested ?? a.added ?? 0), 0);
      setFeedback({ ok: true, msg: `Imported ${total} object(s). ${items.length} item(s) applied.` });
      setSession(null);
      setPlan({});
      setSelected(new Set());
      setFilter('');
      setNewMissionName('');
      loadMissions(); // a just-created mission should show up next time
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Apply failed (HTTP ${res.status || '—'}).` });
    }
  };

  // Destination options available for an item kind — every item can be skipped.
  const optionsFor = (it) => {
    const out = [];
    if (it.actions.includes('board')) out.push({ value: 'board', label: 'Live map board' });
    if (it.actions.includes('mission')) {
      for (const m of missions) out.push({ value: `mission:${m}`, label: `Mission · ${m}` });
      out.push({ value: NEW_MISSION, label: 'New mission…' });
    }
    if (it.actions.includes('overlay')) out.push({ value: 'overlay', label: 'Map overlay (image, with opacity)' });
    if (it.actions.includes('offlinemap')) out.push({ value: 'offlinemap', label: 'Offline map (served tiles)' });
    if (it.actions.includes('mapsource')) out.push({ value: 'mapsource', label: 'Map sources (backend)' });
    if (it.actions.includes('content')) out.push({ value: 'content', label: 'Attach as content (file store)' });
    out.push({ value: 'ignore', label: '— Do nothing / skip —' });
    return out;
  };

  const validFor = (it, value) => optionsFor(it).some((o) => o.value === value);

  // Union of options over a set of items, deduped, first-seen order.
  const unionOptions = (list) => {
    const seen = new Map();
    for (const it of list) for (const o of optionsFor(it)) if (!seen.has(o.value)) seen.set(o.value, o);
    return [...seen.values()];
  };

  // The bulk primitive: set `value` on every target row it's valid for;
  // incompatible rows silently keep their current action. Per-row dropdowns
  // keep working afterwards — this is just a fan-out over the same plan state.
  const bulkSet = (value, targets) => {
    setPlan((p) => {
      const next = { ...p };
      for (const it of targets) if (validFor(it, value)) next[it.id] = value;
      return next;
    });
  };

  const visible = useMemo(() => {
    if (!session) return [];
    const q = filter.trim().toLowerCase();
    if (!q) return session.items;
    return session.items.filter((it) =>
      it.name.toLowerCase().includes(q)
      || (KIND_LABEL[it.kind] || it.kind).toLowerCase().includes(q)
      || (it.declared || '').toLowerCase().includes(q));
  }, [session, filter]);

  const kinds = session ? [...new Set(session.items.map((it) => it.kind))] : [];
  const ofKind = (k) => session.items.filter((it) => it.kind === k);
  const selectedItems = session ? session.items.filter((it) => selected.has(it.id)) : [];
  const needsNewName = session?.items.some((it) => plan[it.id] === NEW_MISSION);

  const allVisibleSelected = visible.length > 0 && visible.every((it) => selected.has(it.id));
  const toggleAll = () =>
    setSelected((s) => {
      const next = new Set(s);
      for (const it of visible) allVisibleSelected ? next.delete(it.id) : next.add(it.id);
      return next;
    });
  const toggleOne = (id) =>
    setSelected((s) => {
      const next = new Set(s);
      next.has(id) ? next.delete(id) : next.add(id);
      return next;
    });

  const columns = [
    {
      key: 'sel',
      header: (
        <input
          type="checkbox"
          checked={allVisibleSelected}
          onChange={toggleAll}
          title="Select all (filtered) rows"
        />
      ),
      render: (it) => (
        <input type="checkbox" checked={selected.has(it.id)} onChange={() => toggleOne(it.id)} />
      ),
    },
    { key: 'kind', header: 'Type', render: (it) => <span className="chip chip--brand">{KIND_LABEL[it.kind] || it.kind}</span> },
    {
      key: 'name',
      header: 'Contents',
      render: (it) => (
        <>
          <span className="data-table__mono">{it.name}</span>
          {it.declared && <div className="note">{it.declared}</div>}
        </>
      ),
    },
    { key: 'count', header: 'Count', num: true, render: (it) => it.count },
    {
      key: 'dest',
      header: 'Do what with it',
      render: (it) => (
        <select
          className="field__input"
          value={plan[it.id] ?? it.defaultAction}
          onChange={(e) => setPlan((p) => ({ ...p, [it.id]: e.target.value }))}
        >
          {optionsFor(it).map((o) => (
            <option key={o.value} value={o.value}>{o.label}</option>
          ))}
        </select>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Import</h1>
        <div className="page-head__sub">KMZ · KML · CoT · map sources · data packages</div>
      </div>

      <Panel title="Import a file">
        <p className="note">
          Drop <b>KMZ/KML</b> overlays, <b>CoT</b> files, ATAK <b>map sources</b>, <b>data
          packages</b> (zips — nested folders and archives are walked, and package manifests
          are decoded), or pick a whole <b>folder</b>. The server reads what&apos;s inside; you
          then choose per file where it goes — the live map, a mission, the map-source
          library, the content store — or do nothing.
        </p>
        <div className="form" style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
          <label className="field" style={{ maxWidth: 340 }}>
            <span className="field__label">File(s)</span>
            <input
              ref={fileRef}
              type="file"
              className="field__input"
              accept=".kmz,.kml,.zip,.dpk,.cot,.xml,application/zip,application/vnd.google-earth.kmz,application/vnd.google-earth.kml+xml"
              multiple
              onChange={onFile}
              disabled={inspecting}
            />
          </label>
          <label className="field" style={{ maxWidth: 340 }}>
            <span className="field__label">…or a whole folder</span>
            <input
              type="file"
              className="field__input"
              webkitdirectory=""
              onChange={onFile}
              disabled={inspecting}
            />
          </label>
          {inspecting && <span className="note">Inspecting…</span>}
          {feedback && (
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>{feedback.msg}</span>
          )}
        </div>
      </Panel>

      {session && (
        <Panel
          title={`Detected in ${session.file}`}
          actions={
            <button type="button" className="btn btn--sm" onClick={apply} disabled={applying}>
              {applying ? 'Applying…' : 'Apply'}
            </button>
          }
        >
          {/* Bulk toolbar: each dropdown fans one action out over its scope;
              rows that can't take the action keep whatever they had. */}
          <div className="form" style={{ display: 'flex', gap: 10, alignItems: 'flex-end', flexWrap: 'wrap', marginBottom: 10 }}>
            <label className="field" style={{ maxWidth: 180 }}>
              <span className="field__label">Filter rows</span>
              <input
                className="field__input"
                value={filter}
                onChange={(e) => setFilter(e.target.value)}
                placeholder="name / type…"
              />
            </label>
            <label className="field" style={{ maxWidth: 230 }}>
              <span className="field__label">Every row</span>
              <BulkSelect
                placeholder="Set ALL rows to…"
                options={unionOptions(session.items)}
                onPick={(v) => bulkSet(v, session.items)}
              />
            </label>
            {kinds
              .filter((k) => unionOptions(ofKind(k)).length > 1) // skip-only kinds (certs, manifests) have nothing to bulk-set
              .map((k) => (
                <label className="field" key={k} style={{ maxWidth: 230 }}>
                  <span className="field__label">By type ({ofKind(k).length})</span>
                  <BulkSelect
                    placeholder={`All ${KIND_LABEL[k] || k} →`}
                    options={unionOptions(ofKind(k))}
                    onPick={(v) => bulkSet(v, ofKind(k))}
                  />
                </label>
              ))}
            <label className="field" style={{ maxWidth: 230 }}>
              <span className="field__label">Selected ({selected.size})</span>
              <BulkSelect
                placeholder="Apply action to selected…"
                options={unionOptions(selectedItems)}
                onPick={(v) => bulkSet(v, selectedItems)}
                disabled={selected.size === 0}
              />
            </label>
            {needsNewName && (
              <label className="field" style={{ maxWidth: 230 }}>
                <span className="field__label">New mission name</span>
                <input
                  className="field__input"
                  value={newMissionName}
                  onChange={(e) => setNewMissionName(e.target.value)}
                  placeholder="created on Apply"
                />
              </label>
            )}
          </div>

          <DataTable columns={columns} rows={visible} rowKey={(it) => it.id} empty={filter ? 'No rows match the filter.' : 'Nothing importable.'} />
          <p className="note" style={{ marginTop: 10 }}>
            {filter && `Showing ${visible.length} of ${session.items.length} rows (bulk "ALL"/"by type" still cover every row). `}
            Set destinations per row or in bulk, then <b>Apply</b>. Geo overlays and CoT land as map objects;
            sent to a mission they also sync to subscribed TAK clients. <b>New mission…</b> creates the named
            mission on apply and files those items into it.
          </p>
        </Panel>
      )}
    </>
  );
}
