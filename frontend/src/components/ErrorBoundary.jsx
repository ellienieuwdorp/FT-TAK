// Catches render/runtime errors in a subtree so one broken view can't blank the
// whole app. Keeps the shell (top bar, nav) alive and shows a readable notice.

import { Component } from 'react';

export default class ErrorBoundary extends Component {
  constructor(props) {
    super(props);
    this.state = { error: null };
  }

  static getDerivedStateFromError(error) {
    return { error };
  }

  componentDidCatch(error, info) {
    console.error('UI error boundary caught:', error, info);
  }

  render() {
    if (this.state.error) {
      return (
        this.props.fallback ?? (
          <div
            style={{
              padding: '48px 24px',
              textAlign: 'center',
              fontFamily: 'var(--font-label, Lato), sans-serif',
            }}
          >
            <div style={{ letterSpacing: '2px', color: 'var(--ink-secondary, #c3c9cf)', fontSize: 14 }}>
              SOMETHING WENT WRONG
            </div>
            <div style={{ marginTop: 8, color: 'var(--ink-muted, #8b929e)', fontSize: 13 }}>
              {String(this.state.error?.message || this.state.error)}
            </div>
          </div>
        )
      );
    }

    return this.props.children;
  }
}
