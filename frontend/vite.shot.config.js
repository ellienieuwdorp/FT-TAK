// TEMPORARY throwaway config for the 3D-city screenshot session.
// Proxies to the scratch API on :5090 and serves the SPA on :5175 so it does
// not collide with the dev servers already on :5173/:5174. Delete after use.
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

export default defineConfig({
  base: '/',
  plugins: [react()],
  server: {
    port: 5280,
    strictPort: true,
    proxy: {
      '/api': { target: 'http://localhost:5090', changeOrigin: true },
      '/hub': { target: 'http://localhost:5090', changeOrigin: true, ws: true },
    },
  },
});
