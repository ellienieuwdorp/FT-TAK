// Geofences: create/list/delete monitored regions. Server-side evaluation
// (GeofenceEvaluatorService) watches live positions and raises a COT EVENT — and
// optionally a TAK b-a-g alert — when a tracked object crosses the boundary.
//   GET/POST/PUT/DELETE /api/geofences
// A circle is centre + radius; a polygon can also be drawn on the operator map
// (the geofence rail tool POSTs the ring).

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, SelectField, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getGeofences, createGeofence, updateGeofence, deleteGeofence, getAllChannels } from '../../api.js';
import { dateTime } from '../../format.js';

const TRIGGERS = [
  { value: 'both', label: 'Enter & exit' },
  { value: 'enter', label: 'Enter only' },
  { value: 'exit', label: 'Exit only' },
];

const BLANK_FORM = {
  name: '', centerLat: '', centerLon: '', radiusMeters: '500',
  trigger: 'both', alertGroups: [], active: true,
};

export default function Geofences() {
  const [fences, setFences] = useState(null);
  const [channels, setChannels] = useState([]);
  const [form, setForm] = useState(BLANK_FORM);
  // The id of the fence currently loaded into the form above, or null when
  // the form is in "create" mode. The PUT endpoint only accepts name/active/
  // trigger/watchGroups/alertGroups/radius (circle) — not centre or shape —
  // so those fields stay disabled while editing (move a fence by redrawing
  // it on the operator map instead).
  const [editingId, setEditingId] = useState(null);
  const [feedback, setFeedback] = useState(null);
  const [busy, setBusy] = useState(false);
  const confirm = useConfirm();

  const load = async () => {
    const f = await getGeofences();
    if (f) setFences(f);
  };

  useEffect(() => {
    load();
    getAllChannels().then((c) => c && setChannels(c.map((x) => x.name || x)));
  }, []);

  const startEdit = (g) => {
    setEditingId(g.id);
    setForm({
      name: g.name,
      centerLat: g.centerLat ?? '',
      centerLon: g.centerLon ?? '',
      radiusMeters: g.radiusMeters ? String(Math.round(g.radiusMeters)) : '',
      trigger: g.trigger || 'both',
      alertGroups: g.alertGroups ?? [],
      active: g.active !== false,
      shape: g.shape,
    });
    setFeedback(null);
  };

  const cancelEdit = () => {
    setEditingId(null);
    setForm(BLANK_FORM);
    setFeedback(null);
  };

  const submit = async (e) => {
    e.preventDefault();
    setBusy(true);
    setFeedback(null);
    const res = editingId
      ? await updateGeofence(editingId, {
        name: form.name,
        trigger: form.trigger,
        alertGroups: form.alertGroups,
        active: form.active,
        ...(form.shape !== 'polygon' && form.radiusMeters ? { radiusMeters: Number(form.radiusMeters) } : {}),
      })
      : await createGeofence({
        name: form.name,
        shape: 'circle',
        centerLat: Number(form.centerLat),
        centerLon: Number(form.centerLon),
        radiusMeters: Number(form.radiusMeters),
        trigger: form.trigger,
        alertGroups: form.alertGroups,
        active: form.active,
      });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: editingId ? `Geofence ${form.name} updated.` : `Geofence ${form.name} created.` });
      if (editingId) {
        setEditingId(null);
        setForm(BLANK_FORM);
      } else {
        setForm({ ...form, name: '', centerLat: '', centerLon: '' });
      }
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (g) => {
    if (!(await confirm(`Delete geofence ${g.name}?`))) return;
    const res = await deleteGeofence(g.id);
    if (res.ok) {
      if (editingId === g.id) cancelEdit();
      load();
    }
  };

  const columns = [
    { key: 'name', header: 'Name', render: (g) => <span className="data-table__mono">{g.name}</span> },
    { key: 'shape', header: 'Shape', render: (g) => <span className="chip chip--brand">{g.shape}</span> },
    {
      key: 'where',
      header: 'Region',
      render: (g) => g.shape === 'circle'
        ? <span className="data-table__mono">{g.centerLat?.toFixed(4)}, {g.centerLon?.toFixed(4)} · r{Math.round(g.radiusMeters)}m</span>
        : <span className="data-table__mono">{g.vertices?.length ?? 0} vertices</span>,
    },
    { key: 'trigger', header: 'Trigger', render: (g) => g.trigger },
    { key: 'alertGroups', header: 'Alerts to', render: (g) => (g.alertGroups?.length ? g.alertGroups.join(', ') : '—') },
    { key: 'active', header: 'Active', render: (g) => (g.active ? 'yes' : 'no') },
    { key: 'createdAt', header: 'Created', render: (g) => dateTime(g.createdAt) },
    {
      key: 'actions',
      header: '',
      render: (g) => (
        <span className="data-table__actions">
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => startEdit(g)}>Edit</button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(g)}>Delete</button>
        </span>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Geofences</h1>
        <div className="page-head__sub">Server-side monitored regions</div>
      </div>

      <Panel title={editingId ? `Edit Geofence · ${form.name}` : 'New Geofence (circle)'}>
        <form className="form" onSubmit={submit}>
          <Field label="Name" value={form.name} onChange={(v) => setForm({ ...form, name: v })} placeholder="FOB perimeter" required />
          <Field
            label="Centre latitude"
            type="number"
            value={form.centerLat}
            onChange={(v) => setForm({ ...form, centerLat: v })}
            placeholder="52.3676"
            disabled={!!editingId}
          />
          <Field
            label="Centre longitude"
            type="number"
            value={form.centerLon}
            onChange={(v) => setForm({ ...form, centerLon: v })}
            placeholder="4.9041"
            disabled={!!editingId}
          />
          {(!editingId || form.shape !== 'polygon') && (
            <Field label="Radius (metres)" type="number" value={form.radiusMeters} onChange={(v) => setForm({ ...form, radiusMeters: v })} placeholder="500" />
          )}
          <SelectField label="Trigger on" value={form.trigger} onChange={(v) => setForm({ ...form, trigger: v })} options={TRIGGERS} />
          <SelectField
            label="Broadcast TAK alert to channel"
            value={form.alertGroups[0] || ''}
            onChange={(v) => setForm({ ...form, alertGroups: v ? [v] : [] })}
            options={[{ value: '', label: 'None (event log only)' }, ...channels.map((c) => ({ value: c, label: c }))]}
          />
          <CheckField label="Active" checked={form.active} onChange={(v) => setForm({ ...form, active: v })} />
          <p className="note">
            A geofence is evaluated against every live position (EUDs and plugin tracks like AIS/ADS-B).
            Crossings appear in the operator's CoT Events feed; with an alert channel set, a native TAK
            emergency is also broadcast to that channel. Polygons can be drawn directly on the operator map.
            {editingId && ' Centre/shape can’t be edited here — redraw or redrag the fence on the operator map to move it.'}
          </p>
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.name.trim()}>
              {busy ? 'Saving…' : editingId ? 'Save Changes' : 'Create Geofence'}
            </button>
            {editingId && (
              <button type="button" className="btn btn--ghost" onClick={cancelEdit} disabled={busy}>Cancel</button>
            )}
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title={`Geofences · ${fences?.length ?? 0}`}>
        <DataTable columns={columns} rows={fences} empty="No geofences yet." />
      </Panel>
    </>
  );
}
