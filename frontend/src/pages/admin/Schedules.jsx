// Schedules: planned maintenance jobs (purge old CoT, expired tokens, stale
// EUDs). Jobs are code-defined kinds seeded by the server; this page plans
// them — enable/disable, interval, age threshold — and can run one now.
//   GET  /api/jobs
//   PUT  /api/jobs/{id}   { enabled?, intervalMinutes?, paramDays? }
//   POST /api/jobs/{id}/run

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field } from '../../components/Field.jsx';
import { getJobs, updateJob, runJob } from '../../api.js';
import { dateTime, relativeTime } from '../../format.js';

function interval(minutes) {
  if (!minutes) return '—';
  if (minutes % 1440 === 0) return `${minutes / 1440}d`;
  if (minutes % 60 === 0) return `${minutes / 60}h`;
  return `${minutes}m`;
}

export default function Schedules() {
  const [jobs, setJobs] = useState(null);
  const [editing, setEditing] = useState(null); // { id, name, intervalMinutes, paramDays }
  const [feedback, setFeedback] = useState(null);
  const [runningId, setRunningId] = useState(null);

  const load = async () => {
    const j = await getJobs();
    if (j) setJobs(j);
  };

  useEffect(() => {
    load();
    const timer = setInterval(load, 30000);
    return () => clearInterval(timer);
  }, []);

  const toggle = async (job) => {
    const res = await updateJob(job.id, { enabled: !job.enabled });
    if (res.ok) load();
    else setFeedback({ ok: false, msg: res.body?.error || `Toggle failed (HTTP ${res.status || '—'}).` });
  };

  const runNow = async (job) => {
    setRunningId(job.id);
    setFeedback(null);
    const res = await runJob(job.id);
    setRunningId(null);
    if (res.ok) {
      setFeedback({ ok: true, msg: `${job.name}: ${res.body?.result} (${res.body?.durationMs ?? '—'} ms)` });
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Run failed (HTTP ${res.status || '—'}).` });
    }
  };

  const saveEdit = async (e) => {
    e.preventDefault();
    const res = await updateJob(editing.id, {
      intervalMinutes: Number(editing.intervalMinutes) || undefined,
      paramDays: Number(editing.paramDays) || undefined,
    });
    if (res.ok) {
      setFeedback({ ok: true, msg: `${editing.name} rescheduled.` });
      setEditing(null);
      load();
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Update failed (HTTP ${res.status || '—'}).` });
    }
  };

  const columns = [
    {
      key: 'name',
      header: 'Job',
      render: (j) => (
        <div>
          <div className="data-table__mono">{j.name}</div>
          {j.description && <div style={{ opacity: 0.65, fontSize: 12 }}>{j.description}</div>}
        </div>
      ),
    },
    {
      key: 'enabled',
      header: 'Status',
      render: (j) => (
        <span className={`chip ${j.enabled ? 'chip--ok' : 'chip--off'}`}>
          <span className="chip__dot" />
          {j.enabled ? 'ENABLED' : 'DISABLED'}
        </span>
      ),
    },
    { key: 'intervalMinutes', header: 'Every', render: (j) => interval(j.intervalMinutes) },
    { key: 'paramDays', header: 'Older than', render: (j) => (j.paramDays ? `${j.paramDays}d` : '—') },
    {
      key: 'lastRunAt',
      header: 'Last run',
      render: (j) =>
        j.lastRunAt ? (
          <div>
            <div title={dateTime(j.lastRunAt)}>{relativeTime(j.lastRunAt)}</div>
            {j.lastResult && <div style={{ opacity: 0.65, fontSize: 12 }}>{j.lastResult}</div>}
          </div>
        ) : (
          'never'
        ),
    },
    {
      key: 'nextRunAt',
      header: 'Next run',
      render: (j) => (j.enabled && j.nextRunAt ? dateTime(j.nextRunAt) : j.enabled ? 'on next pass' : '—'),
    },
    {
      key: 'actions',
      header: '',
      render: (j) => (
        <span className="data-table__actions" style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            disabled={runningId === j.id || !j.runnable}
            onClick={() => runNow(j)}
          >
            {runningId === j.id ? 'Running…' : 'Run now'}
          </button>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => toggle(j)}>
            {j.enabled ? 'Disable' : 'Enable'}
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() =>
              setEditing({
                id: j.id,
                name: j.name,
                intervalMinutes: String(j.intervalMinutes),
                paramDays: String(j.paramDays ?? ''),
              })
            }
          >
            Edit
          </button>
        </span>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Schedules</h1>
        <div className="page-head__sub">Planned maintenance jobs — purges &amp; housekeeping</div>
      </div>

      {editing && (
        <Panel title={`Reschedule · ${editing.name}`}>
          <form className="form" onSubmit={saveEdit}>
            <Field
              label="Interval (minutes)"
              type="number"
              value={editing.intervalMinutes}
              onChange={(v) => setEditing({ ...editing, intervalMinutes: v })}
              placeholder="1440"
            />
            <Field
              label="Older than (days)"
              type="number"
              value={editing.paramDays}
              onChange={(v) => setEditing({ ...editing, paramDays: v })}
              placeholder="30"
            />
            <div className="form-actions">
              <button className="btn" type="submit">Save</button>
              <button className="btn btn--ghost" type="button" onClick={() => setEditing(null)}>
                Cancel
              </button>
            </div>
          </form>
        </Panel>
      )}

      <Panel title={`Jobs · ${jobs?.length ?? 0}`}>
        <DataTable columns={columns} rows={jobs} empty="No scheduled jobs." />
        {feedback && (
          <div style={{ marginTop: 10 }}>
            <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
              {feedback.msg}
            </span>
          </div>
        )}
      </Panel>

      <Panel title="About">
        <p className="panel__note">
          Jobs are defined by the server and run sequentially once their interval elapses.
          The data-retention sweep configured under Settings runs independently of this page.
        </p>
      </Panel>
    </>
  );
}
