// Map Sources: ATAK-compatible tile sources. Create from a web {z}/{x}/{y}
// URL template, upload an ATAK <customMapSource> XML, download the XML to
// import into ATAK (or bundle into a data package), and delete (not builtins).
//   GET    /api/mapsources
//   POST   /api/mapsources           { name, url, minZoom?, maxZoom?, tileType?, backgroundColor? }
//   POST   /api/mapsources/upload    (multipart xml)
//   GET    /api/mapsources/{id}/xml
//   PUT    /api/mapsources/{id}      { installOnEnrollment }
//   DELETE /api/mapsources/{id}

import { useEffect, useRef, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getMapSources,
  createMapSource,
  uploadMapSource,
  exportMapSources,
  downloadMapSourceXml,
  updateMapSource,
  deleteMapSource,
  getImageOverlays,
  updateImageOverlay,
  deleteImageOverlay,
  getSettings,
  updateSettings,
} from '../../api.js';
import { dateTime } from '../../format.js';

const TILE_TYPES = [
  { value: 'png', label: 'PNG' },
  { value: 'jpg', label: 'JPG' },
];

const EMPTY_FORM = { name: '', url: '', minZoom: '0', maxZoom: '19', tileType: 'png' };

export default function MapSources() {
  const confirm = useConfirm();
  const [sources, setSources] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [upBusy, setUpBusy] = useState(false);
  const [upFeedback, setUpFeedback] = useState(null);
  const upRef = useRef(null);

  // Imported image overlays (KMZ GroundOverlays) — the same server-shared
  // records the operator map drapes; enabled/opacity edits here show up on
  // every operator's map immediately.
  const [overlays, setOverlays] = useState(null);
  const ovlTimers = useRef(new Map()); // overlay id -> opacity save debounce

  // Global enrollment switch: bundles Map Sources into the enrollment profile
  // at all. Per-source "Enrollment" chips (below) only matter while this is on.
  const [deployOnEnrollment, setDeployOnEnrollment] = useState(true);
  // Default the per-source chip gets when a source is first created/imported —
  // flip to "do not" to gate a batch of new/imported sources until reviewed,
  // without touching any source that already exists.
  const [deployNewByDefault, setDeployNewByDefault] = useState(true);

  const load = async () => {
    const s = await getMapSources();
    if (s) setSources(s);
  };

  const loadOverlays = async () => {
    const o = await getImageOverlays();
    if (Array.isArray(o)) setOverlays(o);
  };

  useEffect(() => {
    load();
    loadOverlays();
    getSettings().then((s) => {
      if (!s) return;
      setDeployOnEnrollment(s.enrollmentDeployMapSources ?? true);
      setDeployNewByDefault(s.enrollmentDeployNewMapSourcesByDefault ?? true);
    });
  }, []);

  const toggleDeployOnEnrollment = async (checked) => {
    setDeployOnEnrollment(checked);
    await updateSettings({ enrollmentDeployMapSources: checked });
  };

  const toggleDeployNewByDefault = async (checked) => {
    setDeployNewByDefault(checked);
    await updateSettings({ enrollmentDeployNewMapSourcesByDefault: checked });
  };

  const toggleOverlay = async (o) => {
    setOverlays((prev) => prev.map((x) => (x.id === o.id ? { ...x, enabled: !o.enabled } : x)));
    await updateImageOverlay(o.id, { enabled: !o.enabled });
  };

  const setOverlayOpacity = (o, pct) => {
    setOverlays((prev) => prev.map((x) => (x.id === o.id ? { ...x, opacityPct: pct } : x)));
    clearTimeout(ovlTimers.current.get(o.id));
    ovlTimers.current.set(o.id, setTimeout(() => updateImageOverlay(o.id, { opacityPct: pct }), 300));
  };

  const removeOverlay = async (o) => {
    if (!(await confirm(`Delete image overlay ${o.name}? The image is removed for every operator.`))) return;
    await deleteImageOverlay(o.id);
    loadOverlays();
  };

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));

  const submit = async (e) => {
    e.preventDefault();
    if (!form.name.trim() || !form.url.trim()) return;
    setBusy(true);
    setFeedback(null);
    const res = await createMapSource({
      name: form.name.trim(),
      url: form.url.trim(),
      minZoom: form.minZoom === '' ? undefined : Number(form.minZoom),
      maxZoom: form.maxZoom === '' ? undefined : Number(form.maxZoom),
      tileType: form.tileType,
    });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: `Added ${res.body?.name || form.name}.` });
      setForm(EMPTY_FORM);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const upload = async (e) => {
    const files = [...(e.target.files ?? [])];
    if (files.length === 0) return;
    setUpBusy(true);
    setUpFeedback(null);
    const res = await uploadMapSource(files);
    setUpBusy(false);
    if (upRef.current) upRef.current.value = '';
    if (res.ok) {
      const n = res.body?.imported ?? 0;
      const skip = res.body?.skipped ? ` · ${res.body.skipped} skipped (duplicate name)` : '';
      setUpFeedback({ ok: true, msg: `Imported ${n} source${n === 1 ? '' : 's'}${skip}.` });
      load();
    } else {
      setUpFeedback({ ok: false, msg: res.body?.error || `Upload failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (s) => {
    if (!(await confirm(`Delete map source ${s.name}?`))) return;
    await deleteMapSource(s.id);
    load();
  };

  const toggleEnrollment = async (s) => {
    setSources((prev) => prev.map((x) => (x.id === s.id ? { ...x, installOnEnrollment: !s.installOnEnrollment } : x)));
    await updateMapSource(s.id, { installOnEnrollment: !s.installOnEnrollment });
  };

  const columns = [
    { key: 'name', header: 'Name', render: (s) => <span className="data-table__mono">{s.name}</span> },
    {
      key: 'builtIn',
      header: 'Origin',
      render: (s) => <span className={`chip ${s.builtIn ? 'chip--brand' : 'chip--off'}`}>{s.builtIn ? 'built-in' : 'custom'}</span>,
    },
    { key: 'zoom', header: 'Zoom', render: (s) => `${s.minZoom ?? 0}–${s.maxZoom ?? 19}` },
    { key: 'tileType', header: 'Tiles', render: (s) => (s.tileType || '—').toUpperCase() },
    {
      key: 'installOnEnrollment',
      header: 'Enrollment',
      render: (s) => (
        <button
          type="button"
          className={`toggle-btn ${s.installOnEnrollment ? 'toggle-btn--on' : 'toggle-btn--off'}`}
          title="Click to toggle whether this source is bundled into ATAK's enrollment profile"
          onClick={() => toggleEnrollment(s)}
        >
          {s.installOnEnrollment ? 'deploys' : 'excluded'}
        </button>
      ),
    },
    {
      key: 'url',
      header: 'URL',
      render: (s) => (
        <span className="data-table__mono" title={s.webUrl || s.url} style={{ display: 'inline-block', maxWidth: 300, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', verticalAlign: 'bottom' }}>
          {s.webUrl || s.url}
        </span>
      ),
    },
    {
      key: 'actions',
      header: '',
      render: (s) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => downloadMapSourceXml(s.id, s.name)}>
            Download XML
          </button>
          {!s.builtIn && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(s)}>
              Delete
            </button>
          )}
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Map Sources</h1>
        <div className="page-head__sub">ATAK-compatible tile sources</div>
      </div>

      <Panel title="Add Map Source">
        <p className="panel__note">
          ATAK-compatible tile sources. Download the XML to import into ATAK, or bundle into a data package.
        </p>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={set('name')} placeholder="OSM Topo" required />
          <Field label="URL template ({z}/{x}/{y})" value={form.url} onChange={set('url')} placeholder="https://tile.example.com/{z}/{x}/{y}.png" wide required />
          <Field label="Min zoom" value={form.minZoom} onChange={set('minZoom')} placeholder="0" />
          <Field label="Max zoom" value={form.maxZoom} onChange={set('maxZoom')} placeholder="19" />
          <SelectField label="Tile type" value={form.tileType} onChange={set('tileType')} options={TILE_TYPES} />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.name.trim() || !form.url.trim()}>
              {busy ? 'Adding…' : 'Add Source'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>

        <div className="form-actions" style={{ marginTop: 16, flexWrap: 'wrap' }}>
          <label className="field" style={{ maxWidth: 360 }}>
            <span className="field__label">Import ATAK map-source XML — customMapSource or WMS/WMTS variants (multiple files OK)</span>
            <input ref={upRef} className="field__input" type="file" accept=".xml,text/xml,application/xml" multiple onChange={upload} disabled={upBusy} />
          </label>
          {upFeedback && (
            <span className={`form-feedback ${upFeedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {upFeedback.msg}
            </span>
          )}
        </div>
      </Panel>

      <Panel
        title={`Map Sources · ${sources?.length ?? 0}`}
        actions={
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={exportMapSources}
            disabled={!sources?.some((s) => !s.builtIn)}
            title="Download all custom sources as one ATAK XML"
          >
            Export all custom
          </button>
        }
      >
        <CheckField
          label="Deploy map sources to ATAK on enrollment"
          checked={deployOnEnrollment}
          onChange={toggleDeployOnEnrollment}
        />
        <p className="note">
          Bundles the sources below into the enrollment profile so a freshly enrolled device
          imports the same basemaps as the web map. Only applies at enrollment, not on every
          reconnect. Turn individual sources off below without touching this switch.
        </p>
        <CheckField
          label={deployNewByDefault ? 'New sources: deploy automatically' : 'New sources: do not deploy automatically'}
          checked={deployNewByDefault}
          onChange={toggleDeployNewByDefault}
        />
        <p className="note">
          The Enrollment chip a source gets the moment it's added or imported (above) — on means
          it goes out immediately, off means it starts excluded until you flip its chip below.
          Only affects sources created from now on; existing ones keep whatever they're already set to.
        </p>
        <DataTable columns={columns} rows={sources} rowKey={(s) => s.id} empty="No map sources." />
      </Panel>

      <Panel title={`Image Overlays · ${overlays?.length ?? 0}`}>
        <p className="panel__note">
          Georeferenced images imported from KMZ GroundOverlays (Import page → “Map overlay”).
          Visibility and opacity are shared server-side — every operator&apos;s map reflects
          changes immediately. Operators manage the same list from the roster&apos;s OVERLAYS tab.
        </p>
        <DataTable
          columns={[
            { key: 'name', header: 'Name', render: (o) => <span className="data-table__mono">{o.name}</span> },
            {
              key: 'origin',
              header: 'From',
              render: (o) => (o.origin ? <span className="chip chip--off">{o.origin}</span> : '—'),
            },
            {
              key: 'bounds',
              header: 'Bounds N/S/E/W',
              render: (o) => (
                <span className="data-table__mono">
                  {Number(o.north).toFixed(4)} / {Number(o.south).toFixed(4)} / {Number(o.east).toFixed(4)} / {Number(o.west).toFixed(4)}
                </span>
              ),
            },
            {
              key: 'enabled',
              header: 'Visible',
              render: (o) => (
                <button
                  type="button"
                  className={`chip ${o.enabled ? 'chip--brand' : 'chip--off'}`}
                  style={{ cursor: 'pointer' }}
                  title="Toggle map visibility (all operators)"
                  onClick={() => toggleOverlay(o)}
                >
                  {o.enabled ? 'visible' : 'hidden'}
                </button>
              ),
            },
            {
              key: 'opacity',
              header: 'Opacity',
              render: (o) => (
                <span style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
                  <input
                    type="range"
                    min="0"
                    max="100"
                    value={o.opacityPct ?? 70}
                    onChange={(e) => setOverlayOpacity(o, Number(e.target.value))}
                    aria-label={`Opacity of overlay ${o.name}`}
                  />
                  <span className="data-table__mono">{o.opacityPct ?? 70}%</span>
                </span>
              ),
            },
            {
              key: 'actions',
              header: '',
              render: (o) => (
                <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
                  <button type="button" className="btn btn--ghost btn--sm" onClick={() => removeOverlay(o)}>
                    Delete
                  </button>
                </div>
              ),
            },
          ]}
          rows={overlays}
          rowKey={(o) => o.id}
          empty="No image overlays imported."
        />
      </Panel>
    </>
  );
}
