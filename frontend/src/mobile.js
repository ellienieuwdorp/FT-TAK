// Reactive "is this a small phone" hook. On phones FT-TAK drops the WebGL map
// entirely — the mobile experience is Admin + Chat only — so this gates which
// shell App renders. Breakpoint matches the CSS mobile breakpoint (640px).

import { useEffect, useState } from 'react';

export const MOBILE_QUERY = '(max-width: 640px)';

export function useIsMobile() {
  const [mobile, setMobile] = useState(
    () => typeof window !== 'undefined' && window.matchMedia(MOBILE_QUERY).matches
  );

  useEffect(() => {
    const mq = window.matchMedia(MOBILE_QUERY);
    const onChange = (e) => setMobile(e.matches);
    mq.addEventListener('change', onChange);
    return () => mq.removeEventListener('change', onChange);
  }, []);

  return mobile;
}
