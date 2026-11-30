// App-wide replacement for window.confirm(): a themed modal mounted once at
// the app root (see App.jsx). useConfirm() returns a confirm(message, opts)
// function that resolves true/false exactly like window.confirm, so
// `if (!(await confirm(...))) return;` is a drop-in swap for
// `if (!window.confirm(...)) return;` — just add `await` and make the
// enclosing function async.
import { createContext, useCallback, useContext, useEffect, useRef, useState } from 'react';

const ConfirmContext = createContext(null);

export function ConfirmProvider({ children }) {
  const [state, setState] = useState(null); // { message, title, danger, confirmLabel, cancelLabel }
  const resolver = useRef(null);

  const confirm = useCallback((message, opts = {}) => new Promise((resolve) => {
    resolver.current = resolve;
    setState({
      message,
      title: opts.title ?? 'Confirm',
      danger: opts.danger ?? true,
      confirmLabel: opts.confirmLabel ?? 'Confirm',
      cancelLabel: opts.cancelLabel ?? 'Cancel',
    });
  }), []);

  const close = useCallback((result) => {
    resolver.current?.(result);
    resolver.current = null;
    setState(null);
  }, []);

  useEffect(() => {
    if (!state) return undefined;
    const onKey = (e) => { if (e.key === 'Escape') close(false); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [state, close]);

  return (
    <ConfirmContext.Provider value={confirm}>
      {children}
      {state && (
        <div className="confirm-dialog__backdrop" onMouseDown={() => close(false)}>
          <div
            className="confirm-dialog"
            role="alertdialog"
            aria-modal="true"
            onMouseDown={(e) => e.stopPropagation()}
          >
            <div className="confirm-dialog__title">{state.title}</div>
            <div className="confirm-dialog__message">{state.message}</div>
            <div className="confirm-dialog__actions">
              <button type="button" className="btn btn--ghost btn--sm" onClick={() => close(false)}>
                {state.cancelLabel}
              </button>
              <button
                type="button"
                className={`btn btn--sm ${state.danger ? 'btn--danger' : ''}`}
                onClick={() => close(true)}
                autoFocus
              >
                {state.confirmLabel}
              </button>
            </div>
          </div>
        </div>
      )}
    </ConfirmContext.Provider>
  );
}

/** confirm(message, { title, danger, confirmLabel, cancelLabel }) => Promise<boolean> */
export function useConfirm() {
  const ctx = useContext(ConfirmContext);
  if (!ctx) {
    throw new Error('useConfirm() must be used within <ConfirmProvider>');
  }

  return ctx;
}
