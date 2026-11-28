// A single dashboard counter tile: uppercase label, big display value, hint.
// With `onClick` it renders as a button (Security Map uses tiles as pivot
// filters); `active` marks the currently applied filter.

export default function StatTile({ label, value, hint, onClick, active }) {
  const cls = `stat-tile${onClick ? ' stat-tile--click' : ''}${active ? ' stat-tile--active' : ''}`;
  const body = (
    <>
      <div className="stat-tile__label">{label}</div>
      <div className="stat-tile__value num">{value ?? '—'}</div>
      {hint && <div className="stat-tile__hint">{hint}</div>}
    </>
  );
  if (onClick) {
    return (
      <button type="button" className={cls} onClick={onClick}>
        {body}
      </button>
    );
  }
  return <div className={cls}>{body}</div>;
}
