// Certificate-binding status chip, shared by the Devices table and the
// Security Map. Derives one of four states from a native /api/certs row
// (rows carry commonName/serialNumber/issuedAt/notAfter/revoked plus the
// username/eudUid/revokedAt binding columns), or its absence:
//
//   none     — no certificate bound to the device (neutral)
//   revoked  — cert revoked; blocked at the TLS handshake (red)
//   expiring — notAfter within 30 days, incl. already lapsed (amber)
//   valid    — green; the chip shows the serial tail, the title the expiry

import { dateTime } from '../format.js';

const EXPIRY_WINDOW_MS = 30 * 24 * 60 * 60 * 1000;

/** Compact serial for display: the last `n` hex chars, e.g. "…9F8E21AB". */
export function serialTail(serial, n = 8) {
  const s = String(serial ?? '');
  if (!s) return '—';
  return s.length > n ? `…${s.slice(-n)}` : s;
}

/** { key, label, cls, title } for a cert row; cert == null → 'none'. */
export function certStatus(cert) {
  if (!cert) {
    return {
      key: 'none',
      label: 'none',
      cls: 'chip--off',
      title: 'No certificate bound to this device',
    };
  }
  const expiry = cert.notAfter ? `expires ${dateTime(cert.notAfter)}` : 'no expiry recorded';
  const base = `${cert.commonName || '—'} · ${serialTail(cert.serialNumber)} · ${expiry}`;
  if (cert.revoked) {
    return {
      key: 'revoked',
      label: 'revoked',
      cls: 'chip--fault',
      title: cert.revokedAt ? `${base} · revoked ${dateTime(cert.revokedAt)}` : base,
    };
  }
  const t = cert.notAfter ? new Date(cert.notAfter).getTime() : NaN;
  if (!Number.isNaN(t) && t - Date.now() < EXPIRY_WINDOW_MS) {
    return { key: 'expiring', label: 'expiring', cls: 'chip--warn', title: base };
  }
  return {
    key: 'valid',
    label: `valid ${serialTail(cert.serialNumber)}`,
    cls: 'chip--ok',
    title: base,
  };
}

/**
 * Of several certs bound to the same EUD (re-enrolment leaves old rows
 * behind), the one worth showing: prefer non-revoked, then latest expiry.
 */
export function bestCert(certs) {
  if (!certs || certs.length === 0) return null;
  return [...certs].sort((a, b) => {
    if (!!a.revoked !== !!b.revoked) return a.revoked ? 1 : -1;
    return new Date(b.notAfter ?? 0) - new Date(a.notAfter ?? 0);
  })[0];
}

export default function CertChip({ cert }) {
  const s = certStatus(cert);
  return (
    <span className={`chip ${s.cls}`} title={s.title}>
      {s.label}
    </span>
  );
}
