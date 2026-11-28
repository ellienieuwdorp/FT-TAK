import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// base './' => relative asset URLs, so the same bundle serves at / behind
// nginx. Dev proxy: REST under /api and the SignalR hub under /hub both go to
// the FrostTak.Api host (exposed as :5080 by docker-compose; `dotnet run`
// serves the same routes). The hub needs ws:true for the WebSocket upgrade.
export default defineConfig({
  // Served at the domain root (dev + nginx), so absolute asset URLs — this is
  // required for deep links like /admin/security to load their assets.
  base: '/',
  plugins: [react()],
  server: {
    port: 5173,
    proxy: {
      '/api': {
        target: 'http://localhost:5080',
        changeOrigin: true,
      },
      '/hub': {
        target: 'http://localhost:5080',
        changeOrigin: true,
        ws: true,
      },
    },
  },
});
