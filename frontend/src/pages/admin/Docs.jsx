import { useEffect, useMemo, useState } from 'react';
import Panel from '../../components/Panel.jsx';
import { getDocList, getDoc } from '../../api.js';
import { renderMarkdown } from '../../markdown.js';

// Scoped styling for rendered Markdown — injected once. Keyed to .ftdoc so it
// can't leak into the rest of the console.
const DOC_CSS = `
.ftdoc { color: var(--ink-primary); line-height: 1.65; font-size: 14px; }
.ftdoc h1 { font-size: 24px; margin: 0 0 14px; }
.ftdoc h2 { font-size: 19px; margin: 26px 0 10px; border-bottom: 1px solid var(--line, #26303a); padding-bottom: 6px; }
.ftdoc h3 { font-size: 16px; margin: 20px 0 8px; }
.ftdoc h4 { font-size: 14px; margin: 16px 0 6px; color: var(--ink-secondary, #9fb0bd); }
.ftdoc p { margin: 10px 0; }
.ftdoc ul, .ftdoc ol { margin: 10px 0; padding-left: 22px; }
.ftdoc li { margin: 4px 0; }
.ftdoc a { color: var(--brand, #35c3b0); }
.ftdoc code { font-family: var(--font-mono); font-size: 12.5px; background: rgba(53,195,176,0.10); padding: 1px 5px; border-radius: 4px; }
.ftdoc pre { background: var(--panel-2, #0e151b); border: 1px solid var(--line, #26303a); border-radius: 8px; padding: 14px; overflow-x: auto; margin: 12px 0; }
.ftdoc pre code { background: none; padding: 0; font-size: 12.5px; line-height: 1.55; color: var(--ink-primary); }
.ftdoc blockquote { margin: 12px 0; padding: 8px 14px; border-left: 3px solid var(--brand, #35c3b0); background: rgba(53,195,176,0.06); color: var(--ink-secondary, #9fb0bd); }
.ftdoc hr { border: none; border-top: 1px solid var(--line, #26303a); margin: 20px 0; }
.ftdoc table { border-collapse: collapse; width: 100%; margin: 14px 0; font-size: 13px; }
.ftdoc th, .ftdoc td { border: 1px solid var(--line, #26303a); padding: 7px 10px; text-align: left; vertical-align: top; }
.ftdoc th { background: var(--panel-2, #0e151b); font-weight: 600; }
.ftdoc .ftdoc-img { display: block; max-width: 100%; height: auto; margin: 14px 0; border: 1px solid var(--line, #26303a); border-radius: 8px; }
.ftdoc a[data-doc] { cursor: pointer; }
`;

export default function Docs() {
  const [docs, setDocs] = useState(null); // [{id,title,category}] | null
  const [activeId, setActiveId] = useState(null);
  const [content, setContent] = useState(null); // {id,title,markdown} | 'loading' | {error}

  useEffect(() => {
    (async () => {
      const res = await getDocList();
      const list = res?.docs ?? [];
      setDocs(list);
      if (list.length) setActiveId(list[0].id);
    })();
  }, []);

  useEffect(() => {
    if (!activeId) return;
    setContent('loading');
    (async () => {
      const res = await getDoc(activeId);
      setContent(res ?? { error: 'Failed to load document.' });
    })();
  }, [activeId]);

  // Group the nav by category, preserving first-seen order.
  const grouped = useMemo(() => {
    const g = new Map();
    for (const d of docs ?? []) {
      if (!g.has(d.category)) g.set(d.category, []);
      g.get(d.category).push(d);
    }
    return [...g.entries()];
  }, [docs]);

  const html = useMemo(
    () => (content && content.markdown ? renderMarkdown(content.markdown) : ''),
    [content],
  );

  // In-portal doc-to-doc navigation: the server rewrites relative .md links to
  // doc:<id>, which the renderer emits as <a data-doc="id">. Intercept the click
  // and switch the active doc instead of letting the browser follow href="#".
  const onDocClick = (e) => {
    const a = e.target.closest('a[data-doc]');
    if (!a) return;
    const id = a.getAttribute('data-doc');
    if (id && docs?.some((d) => d.id === id)) {
      e.preventDefault();
      setActiveId(id);
      window.scrollTo({ top: 0 });
    }
  };

  return (
    <>
      <style>{DOC_CSS}</style>
      <div className="page-head">
        <h1 className="page-head__title">Docs</h1>
        <div className="page-head__sub">Project documentation · served from this build</div>
      </div>

      <div style={{ display: 'grid', gridTemplateColumns: 'minmax(180px, 240px) 1fr', gap: 20, alignItems: 'start' }}>
        <Panel title="Documents">
          {docs === null && <span className="panel__note">Loading…</span>}
          {docs !== null && docs.length === 0 && <span className="panel__note">No docs shipped in this build.</span>}
          {grouped.map(([category, items]) => (
            <div key={category} style={{ marginBottom: 12 }}>
              <div className="admin__nav-group" style={{ padding: '4px 0', opacity: 0.7 }}>{category}</div>
              {items.map((d) => (
                <button
                  key={d.id}
                  type="button"
                  onClick={() => setActiveId(d.id)}
                  className="btn btn--ghost btn--sm"
                  style={{
                    display: 'block', width: '100%', textAlign: 'left', marginBottom: 4,
                    fontWeight: d.id === activeId ? 700 : 400,
                    color: d.id === activeId ? 'var(--brand, #35c3b0)' : undefined,
                  }}
                >
                  {d.title}
                </button>
              ))}
            </div>
          ))}
        </Panel>

        <Panel title={content && content.title ? content.title : 'Document'}>
          {content === 'loading' && <span className="panel__note">Loading…</span>}
          {content && content.error && (
            <span className="form-feedback form-feedback--error">{content.error}</span>
          )}
          {content && content.markdown && (
            <div className="ftdoc" onClick={onDocClick} dangerouslySetInnerHTML={{ __html: html }} />
          )}
          {content === null && docs !== null && docs.length === 0 && (
            <span className="panel__note">Nothing to show.</span>
          )}
        </Panel>
      </div>
    </>
  );
}
