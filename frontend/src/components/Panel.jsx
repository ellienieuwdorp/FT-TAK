// A titled dark panel with the teal underline accent. The optional `actions`
// render on the right of the title row; `id` enables in-page anchors.

export default function Panel({ id, title, actions, children, className = '' }) {
  return (
    <section id={id} className={`panel ${className}`}>
      {(title || actions) && (
        <div className="panel__head">
          {title && <h2 className="panel__title">{title}</h2>}
          {actions && <div className="panel__actions">{actions}</div>}
        </div>
      )}
      {children}
    </section>
  );
}
