// Video Recordings: stored mp4 captures. The recording endpoint is bearer-
// gated, so each player fetches the file as an authenticated blob and plays it
// from an object URL (revoked on unmount). Blobs are loaded on demand (one
// click per row) rather than all at once, to avoid pulling every file eagerly.
//   GET    /api/videos/recordings
//   GET    /api/videos/recordings/{path}   (range-enabled video/mp4, bearer)
//   DELETE /api/videos/recordings/{path}

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import {
  getVideoRecordings, fetchRecordingBlob, deleteVideoRecording, downloadVideoRecording,
} from '../../api.js';
import { dateTime, humanBytes } from '../../format.js';

function RecordingRow({ rec, onDeleted }) {
  const [url, setUrl] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState(false);
  const confirm = useConfirm();

  // Revoke the object URL when it changes / the row unmounts.
  useEffect(() => {
    return () => {
      if (url) URL.revokeObjectURL(url);
    };
  }, [url]);

  const loadPlayer = async () => {
    setLoading(true);
    setError(false);
    const blob = await fetchRecordingBlob(rec.path);
    setLoading(false);
    if (blob) setUrl(URL.createObjectURL(blob));
    else setError(true);
  };

  return (
    <div className="recording">
      <div className="recording__head">
        <div className="recording__meta">
          <div className="recording__name">{rec.name || rec.path}</div>
          <div className="recording__sub">
            {humanBytes(rec.sizeBytes)} · {dateTime(rec.recordedAt)}
          </div>
        </div>
        <div style={{ display: 'flex', gap: 8 }}>
          {!url && (
            <button type="button" className="btn btn--ghost btn--sm" onClick={loadPlayer} disabled={loading}>
              {loading ? 'Loading…' : 'Load player'}
            </button>
          )}
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => downloadVideoRecording(rec.path, rec.name)}
          >
            Download
          </button>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={async () => {
              if (!(await confirm(`Delete recording ${rec.name || rec.path}?`))) return;
              await deleteVideoRecording(rec.path);
              onDeleted();
            }}
          >
            Delete
          </button>
        </div>
      </div>
      {url && (
        <video className="video-player" src={url} controls>
          <track kind="captions" />
        </video>
      )}
      {error && <p className="form-feedback form-feedback--error">Could not load this recording.</p>}
    </div>
  );
}

export default function VideoRecordings() {
  const [recordings, setRecordings] = useState(null);

  const load = () =>
    getVideoRecordings().then((r) => {
      if (r) setRecordings(r);
    });

  useEffect(() => {
    load();
  }, []);

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Video Recordings</h1>
        <div className="page-head__sub">Stored captures</div>
      </div>

      <Panel title={`Recordings · ${recordings?.length ?? 0}`}>
        {recordings == null ? (
          <div className="data-table__empty">Loading…</div>
        ) : recordings.length === 0 ? (
          <div className="data-table__empty">No recordings stored.</div>
        ) : (
          <div className="recordings">
            {recordings.map((rec) => (
              <RecordingRow key={rec.path} rec={rec} onDeleted={load} />
            ))}
          </div>
        )}
      </Panel>
    </>
  );
}
