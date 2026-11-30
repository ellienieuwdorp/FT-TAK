// Alerts: emergency beacons (b-a-…). List with active ones highlighted and a
// Cancel action for active alerts.
//   GET  /api/alerts?activeOnly=
//   POST /api/alerts/{uid}/cancel

import { useEffect, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import DataTable from '../../components/DataTable.jsx';
import { useConfirm } from '../../components/ConfirmDialog.jsx';
import { getAlerts, cancelAlert } from '../../api.js';
import { alertTypeLabel, coord, dateTime } from '../../format.js';

export default function Alerts() {
  const [alerts, setAlerts] = useState(null);
  const confirm = useConfirm();

  const load = async () => {
    const a = await getAlerts();
    if (a) setAlerts(a);
  };

  useEffect(() => {
    load();
    const timer = setInterval(load, 5000);
    return () => clearInterval(timer);
  }, []);

  const cancel = async (a) => {
    if (!(await confirm(`Cancel alert from ${a.callsign || a.uid}?`))) return;
    await cancelAlert(a.uid);
    load();
  };

  const columns = [
    { key: 'callsign', header: 'Callsign', render: (a) => <span className="data-table__mono">{a.callsign || a.uid}</span> },
    { key: 'type', header: 'Type', render: (a) => alertTypeLabel(a.type) },
    { key: 'loc', header: 'Location', render: (a) => <span className="data-table__mono">{coord(a.lat, a.lon)}</span> },
    {
      key: 'active',
      header: 'Status',
      render: (a) => (
        <span className={`chip ${a.active ? 'chip--fault' : 'chip--off'}`}>{a.active ? 'active' : 'cleared'}</span>
      ),
    },
    { key: 'time', header: 'Time', render: (a) => dateTime(a.time || a.receivedAt) },
    {
      key: 'actions',
      header: '',
      render: (a) =>
        a.active ? (
          <button type="button" className="btn btn--ghost btn--sm" onClick={() => cancel(a)}>
            Cancel
          </button>
        ) : (
          '—'
        ),
    },
  ];

  const activeCount = (alerts ?? []).filter((a) => a.active).length;

  return (
    <>
      <div className="page-head">
        <h1 className="page-head__title">Alerts</h1>
        <div className="page-head__sub">Emergency beacons · {activeCount} active</div>
      </div>

      <Panel title={`Alerts · ${alerts?.length ?? 0}`}>
        <DataTable
          columns={columns}
          rows={alerts}
          rowKey={(a) => a.uid}
          rowClassName={(a) => (a.active ? 'data-table__row--alert' : '')}
          empty="No alerts."
        />
      </Panel>
    </>
  );
}
