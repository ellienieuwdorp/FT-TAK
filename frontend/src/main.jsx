// Entry point: mounts the FT-TAK browser TAK client.

import React from 'react';
import { createRoot } from 'react-dom/client';
import App from './App.jsx';
import './theme.css';
import 'maplibre-gl/dist/maplibre-gl.css';

createRoot(document.getElementById('root')).render(
  <React.StrictMode>
    <App />
  </React.StrictMode>
);
