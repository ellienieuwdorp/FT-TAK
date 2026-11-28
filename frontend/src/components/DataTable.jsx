// Reusable dark data table.
//
//   columns:      [{ key, header, num?, render?(row) }]
//   rows:         array of records
//   rowKey:       (row, i) => key   (defaults to row.id ?? i)
//   rowId:        (row) => string   (optional <tr> DOM id, for in-page anchors)
//   rowClassName: (row) => string   (optional per-row <tr> class)
//   empty:        message shown when there are no rows

export default function DataTable({ columns, rows, rowKey, rowId, rowClassName, empty = 'No records.' }) {
  const list = rows ?? [];
  return (
    <div className="data-table-wrap">
      <table className="data-table">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.key} className={c.num ? 'num' : undefined}>
                {c.header}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {list.length === 0 ? (
            <tr>
              <td className="data-table__empty" colSpan={columns.length}>
                {empty}
              </td>
            </tr>
          ) : (
            list.map((row, i) => (
              <tr
                key={rowKey ? rowKey(row, i) : row.id ?? i}
                id={rowId ? rowId(row) : undefined}
                className={rowClassName ? rowClassName(row) : undefined}
              >
                {columns.map((c) => (
                  <td key={c.key} className={c.num ? 'num' : undefined}>
                    {c.render ? c.render(row) : row[c.key] ?? '—'}
                  </td>
                ))}
              </tr>
            ))
          )}
        </tbody>
      </table>
    </div>
  );
}
