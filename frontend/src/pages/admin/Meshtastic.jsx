// Meshtastic: manage the mesh channels the server bridges CoT/chat onto.
//   GET    /api/meshtastic/channel?per_page=50   (OTS paginated; api.js unwraps .results)
//   POST   /api/meshtastic/channel { url, name? } — a multi-channel share URL
//          splits into one row per channel server-side, so we refetch after create
//   DELETE /api/meshtastic/channel?url=<encoded canonical url>
//   GET    /api/meshtastic/generate_psk → { success, psk } (not stored server-side)

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { Field } from '../../components/Field.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getMeshtasticChannels,
  createMeshtasticChannel,
  deleteMeshtasticChannel,
  generateMeshtasticPsk,
} from '../../api.js';

function copy(text) {
  try {
    navigator.clipboard?.writeText(text);
  } catch {
    /* clipboard unavailable (insecure context) */
  }
}

/** "abcdefgh…" — full value goes in the title attribute. */
const truncate = (s, n) => {
  const v = String(s ?? '');
  return v.length > n ? `${v.slice(0, n)}…` : v;
};

const EMPTY_FORM = { url: '', name: '' };

export default function Meshtastic() {
  const [channels, setChannels] = useState(null);
  const [form, setForm] = useState(EMPTY_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState(null);
  const [psk, setPsk] = useState(null);
  const [pskBusy, setPskBusy] = useState(false);
  const confirm = useConfirm();

  const load = async () => {
    const c = await getMeshtasticChannels();
    if (c) setChannels(c);
  };

  useEffect(() => {
    load();
  }, []);

  const submit = async (e) => {
    e.preventDefault();
    if (!form.url.trim()) return;
    setBusy(true);
    setFeedback(null);
    const res = await createMeshtasticChannel({
      url: form.url.trim(),
      name: form.name.trim() || undefined,
    });
    setBusy(false);
    if (res.ok) {
      setFeedback({ ok: true, msg: 'Channel added.' });
      setForm(EMPTY_FORM);
      load(); // a multi-channel URL may have produced several rows
    } else {
      setFeedback({ ok: false, msg: res.body?.error || `Failed (HTTP ${res.status || '—'}).` });
    }
  };

  const remove = async (c) => {
    // eslint-disable-next-line no-alert
    if (!(await confirm(`Delete mesh channel ${c.name || c.url}?`))) return;
    const res = await deleteMeshtasticChannel(c.url);
    if (!res.ok) {
      // eslint-disable-next-line no-alert
      window.alert(res.body?.error || `Failed to delete (HTTP ${res.status || '—'}).`);
    }
    load();
  };

  const generate = async () => {
    setPskBusy(true);
    const res = await generateMeshtasticPsk();
    setPskBusy(false);
    // Contract shape: { success: true, psk: "<urlsafe base64>" }.
    setPsk(res?.psk ?? null);
  };

  const columns = [
    { key: 'name', header: 'Name', render: (c) => <span className="data-table__mono">{c.name || '—'}</span> },
    {
      key: 'modem_preset',
      header: 'Preset',
      render: (c) => <span className="chip chip--brand">{c.modem_preset || '—'}</span>,
    },
    { key: 'lora_region', header: 'Region', render: (c) => c.lora_region || '—' },
    {
      key: 'psk',
      header: 'PSK',
      render: (c) =>
        c.psk ? (
          <span className="data-table__mono" title={c.psk}>{truncate(c.psk, 12)}</span>
        ) : (
          <span className="chip chip--off">unencrypted</span>
        ),
    },
    {
      key: 'links',
      header: 'Up / Down',
      render: (c) => (
        <span style={{ display: 'inline-flex', gap: 6 }}>
          <span className={`chip ${c.uplink_enabled ? 'chip--ok' : 'chip--off'}`}>up</span>
          <span className={`chip ${c.downlink_enabled ? 'chip--ok' : 'chip--off'}`}>down</span>
        </span>
      ),
    },
    {
      key: 'url',
      header: 'URL',
      render: (c) => (
        <span className="video-url">
          <span className="data-table__mono" title={c.url}>{truncate(c.url, 32)}</span>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => copy(c.url)}>Copy</button>
        </span>
      ),
    },
    {
      key: 'actions',
      header: '',
      render: (c) => (
        <div style={{ display: 'flex', gap: 8, justifyContent: 'flex-end' }}>
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => remove(c)}>Delete</button>
        </div>
      ),
    },
  ];

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Meshtastic</h1>
        <div className="page-head__sub">Mesh channels bridged by the server</div>
      </div>

      <Panel title="Add Channel">
        <p className="panel__note">
          Paste a meshtastic.org share URL (https://meshtastic.org/e/#…). A URL carrying several
          channels is split into one entry per channel.
        </p>
        <form className="form" onSubmit={submit}>
          <Field
            label="Meshtastic URL"
            value={form.url}
            onChange={(v) => setForm({ ...form, url: v })}
            placeholder="https://meshtastic.org/e/#…"
            wide
            required
          />
          <Field
            label="Name (optional)"
            value={form.name}
            onChange={(v) => setForm({ ...form, name: v })}
            placeholder="LongFast"
          />
          <div className="form-actions">
            <button className="btn" type="submit" disabled={busy || !form.url.trim()}>
              {busy ? 'Adding…' : 'Add Channel'}
            </button>
            {feedback && (
              <span className={`form-feedback ${feedback.ok ? 'form-feedback--ok' : 'form-feedback--error'}`}>
                {feedback.msg}
              </span>
            )}
          </div>
        </form>
      </Panel>

      <Panel title="PSK Generator">
        <p className="panel__note">
          Mints a random 32-byte pre-shared key (urlsafe base64). Nothing is stored — copy it into
          your Meshtastic channel settings.
        </p>
        <div className="form">
          {psk !== null && (
            <Field label="Generated PSK" value={psk} onChange={() => {}} readOnly wide />
          )}
          <div className="form-actions">
            <button type="button" className="btn" onClick={generate} disabled={pskBusy}>
              {pskBusy ? 'Generating…' : 'Generate PSK'}
            </button>
            {psk !== null && (
              <button type="button" className="btn btn--ghost" onClick={() => copy(psk)}>
                Copy
              </button>
            )}
          </div>
        </div>
      </Panel>

      <Panel title={`Channels · ${channels?.length ?? 0}`}>
        <DataTable columns={columns} rows={channels} rowKey={(c) => c.url} empty="No mesh channels configured." />
      </Panel>
    </>
  );
}
