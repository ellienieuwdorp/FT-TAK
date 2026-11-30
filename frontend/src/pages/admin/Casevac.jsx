// CasEvac: 9-line MEDEVAC requests — list + detail (full 9-line + ZMIST), a
// "Raise CasEvac" form, and delete.
//   GET    /api/casevac            [{uid, callsign, title, lat, lon, medevac, zmist, …}]
//   POST   /api/casevac            { title, lat, lon, senderUid?, fields:{…} }
//   DELETE /api/casevac/{uid}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field, CheckField } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getCasevacs, createCasevac, deleteCasevac } from '../../api.js';
import { casevacUrgency, coord, dateTime } from '../../format.js';

const URGENCIES = [
  { key: 'urgent', label: 'Urgent' },
  { key: 'priority', label: 'Priority' },
  { key: 'routine', label: 'Routine' },
];

const EMPTY_FORM = {
  title: '',
  lat: '',
  lon: '',
  urgency: 'priority',
  ambulatory: false,
  litter: false,
  hoist: false,
  hlz_marking: '',
  friendlies: '',
  freq: '',
};

/** Pretty label for a 9-line attribute key ("hlz_marking" → "Hlz Marking"). */
function prettyKey(k) {
  return String(k)
    .replace(/[_-]+/g, ' ')
    .replace(/\b\w/g, (c) => c.toUpperCase());
}

function urgencyChip(fields) {
  const u = casevacUrgency(fields);
  const tone = u.key === 'urgent' ? 'chip--warn' : u.key === 'priority' ? 'chip--blue' : 'chip--off';
  return <span className={`chip ${u.key === 'unknown' ? 'chip--off' : tone}`}>{u.label}</span>;
}

export default function Casevac() {
  const [reports, setReports] = useState(null);
  const [openUid, setOpenUid] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [custom, setCustom] = useState([]); // [{ key, value }]
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const confirm = useConfirm();

  const load = async () => {
    const r = await getCasevacs();
    if (r) setReports(r);
  };

  useEffect(() => {
    load();
  }, []);

  const set = (k) => (v) => setForm((f) => ({ ...f, [k]: v }));

  const submit = async (e) => {
    e.preventDefault();
    if (!form.title.trim()) return;
    setBusy(true);
    setFeedback(null);
    const fields = { [form.urgency]: 'true' };
    if (form.ambulatory) fields.ambulatory = 'true';
    if (form.litter) fields.litter = 'true';
    if (form.hoist) fields.hoist = 'true';
    if (form.hlz_marking.trim()) fields.hlz_marking = form.hlz_marking.trim();
    if (form.friendlies.trim()) fields.friendlies = form.friendlies.trim();
    if (form.freq.trim()) fields.freq = form.freq.trim();
    for (const row of custom) {
      if (row.key.trim()) fields[row.key.trim()] = row.value;
    }
    const res = await createCasevac({
      title: form.title.trim(),
      lat: form.lat === '' ? 0 : Number(form.lat),
      lon: form.lon === '' ? 0 : Number(form.lon),
      fields,
    });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'CasEvac raised.' });
      setForm(EMPTY_FORM);
      setCustom([]);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (r) => {
    if (!(await confirm(`Delete CasEvac ${r.title || r.uid}?`))) return;
    await deleteCasevac(r.uid);
    if (openUid === r.uid) setOpenUid(null);
    load();
  };

  const columns = [
    { key: 'title', header: 'Title', render: (r) => <span className="data-table__mono">{r.title || '—'}</span> },
    { key: 'callsign', header: 'Callsign', render: (r) => r.callsign || '—' },
    { key: 'urgency', header: 'Urgency', render: (r) => urgencyChip(r.medevac) },
    { key: 'hlz', header: 'HLZ Marking', render: (r) => r.medevac?.hlz_marking || '—' },
    { key: 'loc', header: 'Location', render: (r) => <span className="data-table__mono">{coord(r.lat, r.lon)}</span> },
    { key: 'time', header: 'Time', render: (r) => dateTime(r.timestamp || r.receivedAt) },
    {
      key: 'actions',
      header: '',
      render: (r) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => setOpenUid((v) => (v === r.uid ? null : r.uid))}>
            {openUid === r.uid ? 'Close' : 'Detail'}
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(r)}>
            Delete
          </button>
        </div>
      ),
    },
  ];

  const openReport = (reports ?? []).find((r) => r.uid === openUid);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">CasEvac</h1>
        <div className="page-head__sub">9-line MEDEVAC requests</div>
      </div>

      <Panel title="Raise CasEvac">
        <form className="form" onSubmit={submit}>
          <Field label="Title" value={form.title} onChange={set('title')} placeholder="CASEVAC Alpha" required />
          <Field label="Latitude" value={form.lat} onChange={set('lat')} placeholder="48.1000" />
          <Field label="Longitude" value={form.lon} onChange={set('lon')} placeholder="11.5000" />
          <label className="field">
            <span className="field__label">Urgency</span>
            <div className="radio-row">
              {URGENCIES.map((u) => (
                <label key={u.key} className="radio-row__opt">
                  <input
                    type="radio"
                    name="urgency"
                    checked={form.urgency === u.key}
                    onChange={() => set('urgency')(u.key)}
                  />
                  {u.label}
                </label>
              ))}
            </div>
          </label>
          <CheckField label="Ambulatory" checked={form.ambulatory} onChange={set('ambulatory')} />
          <CheckField label="Litter" checked={form.litter} onChange={set('litter')} />
          <CheckField label="Hoist required" checked={form.hoist} onChange={set('hoist')} />
          <Field label="HLZ marking" value={form.hlz_marking} onChange={set('hlz_marking')} placeholder="Red smoke" />
          <Field label="Friendlies" value={form.friendlies} onChange={set('friendlies')} placeholder="4 PAX" />
          <Field label="Frequency" value={form.freq} onChange={set('freq')} placeholder="31.55 / FH-1" />

          <div className="field field--wide">
            <span className="field__label">Custom fields</span>
            {custom.map((row, i) => (
              <div key={i} className="kv-row">
                <input
                  className="field__input"
                  value={row.key}
                  placeholder="key (e.g. obstacles)"
                  onChange={(e) =>
                    setCustom((c) => c.map((r, j) => (j === i ? { ...r, key: e.target.value } : r)))
                  }
                />
                <input
                  className="field__input"
                  value={row.value}
                  placeholder="value"
                  onChange={(e) =>
                    setCustom((c) => c.map((r, j) => (j === i ? { ...r, value: e.target.value } : r)))
                  }
                />
                <button
                  type="button"
                  className="btn btn--ghost btn--sm"
                  onClick={() => setCustom((c) => c.filter((_, j) => j !== i))}
                >
                  ✕
                </button>
              </div>
            ))}
            <button
              type="button"
              className="btn btn--ghost btn--sm"
              style={{ alignSelf: 'flex-start', marginTop: 6 }}
              onClick={() => setCustom((c) => [...c, { key: '', value: '' }])}
            >
              + Add field
            </button>
          </div>

          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.title.trim()}>
              {busy ? 'Raising…' : 'Raise CasEvac'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title={`CasEvac Reports · ${reports?.length ?? 0}`}>
        <DataTable columns={columns} rows={reports} rowKey={(r) => r.uid} empty="No CasEvac reports." />
      </Panel>

      {openReport && (
        <Panel title={`9-Line · ${openReport.title || openReport.uid}`}>
          <div className="ninel">
            {Object.entries(openReport.medevac ?? {}).length === 0 ? (
              <div className="data-table__empty">No 9-line attributes.</div>
            ) : (
              Object.entries(openReport.medevac).map(([k, v]) => (
                <div className="ninel__row" key={k}>
                  <span className="ninel__k">{prettyKey(k)}</span>
                  <span className="ninel__v">{String(v)}</span>
                </div>
              ))
            )}
          </div>
          {openReport.zmist && (
            <>
              <div className="panel__note" style={{ marginTop: 16, marginBottom: 8 }}>ZMIST</div>
              <div className="ninel">
                {Object.entries(openReport.zmist).map(([k, v]) => (
                  <div className="ninel__row" key={k}>
                    <span className="ninel__k">{prettyKey(k)}</span>
                    <span className="ninel__v">{String(v)}</span>
                  </div>
                ))}
              </div>
            </>
          )}
        </Panel>
      )}
    </>
  );
}
