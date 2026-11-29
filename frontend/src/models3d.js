// Instanced 3D models for the operator map's 3D / 3D+ view modes.
//
// A MapLibre CustomLayerInterface (renderingMode '3d' — shares the depth
// buffer, so models occlude correctly against exaggerated terrain) rendered
// with three.js into the map's own GL context. One THREE.InstancedMesh per
// model kind (aircraft / vessel / person / marker) keeps thousands of tracks
// at one draw call each; geometry is procedural low-poly built in code — no
// .glb assets, no CDN — so air-gapped deployments need nothing extra.
//
// TakMap dynamic-import()s this module the first time a 3D mode activates;
// 2D-only operators never download the three.js chunk. The reconcile effect
// owns WHAT renders (routing, budgets, altitude policy) and pushes plain
// instance descriptors through update(); this module only turns them into
// per-instance matrices and draws.

import * as THREE from 'three';
import { mergeGeometries } from 'three/examples/jsm/utils/BufferGeometryUtils.js';
import maplibregl from 'maplibre-gl';

// Per-kind instance ceiling (TakMap budgets the total below this anyway).
const MAX_INSTANCES = 2048;

// Real-world model size (metres) plus a screen-size floor (px): at distance a
// true-scale aircraft is sub-pixel, so the effective size is clamped to stay
// readable — max(real metres, minPx × metres-per-pixel at the model's lat).
const KIND_SIZE = {
  aircraft: { meters: 35, minPx: 20 },
  vessel: { meters: 60, minPx: 18 },
  person: { meters: 2.2, minPx: 11 },
  marker: { meters: 10, minPx: 13 },
};

// ---- procedural geometry ----
// Convention: nose/front along +Y (= north at course 0 — see the instance
// matrix note below), +Z up, sizes normalised to ~unit length so the instance
// scale is "metres". Surface kinds keep their base at z=0 (ground plane).

/** Low-poly fixed-wing silhouette (~120 tris): fuselage + swept wings + tail. */
function aircraftGeometry() {
  const parts = [];
  const fuselage = new THREE.CylinderGeometry(0.05, 0.065, 0.6, 6);
  fuselage.translate(0, 0, 0);
  parts.push(fuselage);
  const nose = new THREE.ConeGeometry(0.05, 0.18, 6);
  nose.translate(0, 0.39, 0);
  parts.push(nose);
  // Swept wings: two slabs angled back from just ahead of the centreline
  // (nose is +Y, so each tip rotates toward −Y — aft).
  for (const side of [-1, 1]) {
    const wing = new THREE.BoxGeometry(0.46, 0.15, 0.02);
    wing.rotateZ(-side * (Math.PI / 7)); // sweep
    wing.translate(side * 0.26, 0.02, 0);
    parts.push(wing);
  }
  // Tailplane + fin at the rear.
  const tailplane = new THREE.BoxGeometry(0.3, 0.09, 0.015);
  tailplane.translate(0, -0.26, 0.01);
  parts.push(tailplane);
  const fin = new THREE.BoxGeometry(0.02, 0.1, 0.14);
  fin.translate(0, -0.26, 0.08);
  parts.push(fin);
  return mergeGeometries(parts);
}

/** Low-poly vessel (~80 tris): hull + bow wedge + superstructure, keel at z=0. */
function vesselGeometry() {
  const parts = [];
  const hull = new THREE.BoxGeometry(0.2, 0.68, 0.1);
  hull.translate(0, -0.08, 0.05);
  parts.push(hull);
  // Bow: a 4-sided cone laid flat makes a wedge-shaped prow.
  const bow = new THREE.ConeGeometry(0.1, 0.24, 4);
  bow.rotateY(Math.PI / 4); // square cross-section aligned with the hull
  bow.scale(1.4, 1, 1); // widen to the hull beam
  bow.translate(0, 0.38, 0.05);
  parts.push(bow);
  const superstructure = new THREE.BoxGeometry(0.14, 0.26, 0.1);
  superstructure.translate(0, -0.06, 0.15);
  parts.push(superstructure);
  const bridge = new THREE.BoxGeometry(0.1, 0.12, 0.07);
  bridge.translate(0, 0.04, 0.23);
  parts.push(bridge);
  return mergeGeometries(parts);
}

/** EUD member: a simple standing capsule, base at z=0. */
function personGeometry() {
  const g = new THREE.CapsuleGeometry(0.22, 0.56, 2, 8);
  g.rotateX(Math.PI / 2); // capsule axis +Y → +Z (upright)
  g.translate(0, 0, 0.5);
  return g;
}

/** Generic marker: an upside-down cone pin, apex on the ground point. */
function markerGeometry() {
  const g = new THREE.ConeGeometry(0.3, 0.9, 8);
  g.rotateX(-Math.PI / 2); // apex (+Y) → −Z: point-down pin
  g.translate(0, 0, 0.55); // apex at z≈0.1, base up — hovers just off the ground
  return g;
}

const GEOMETRY_BUILDERS = {
  aircraft: aircraftGeometry,
  vessel: vesselGeometry,
  person: personGeometry,
  marker: markerGeometry,
};

/**
 * Create the 'tak-models' custom layer.
 *
 *   const { layer, update, dispose } = createModelLayer(map);
 *   map.addLayer(layer, 'tak-tracks-label');
 *   update([{ kind, lat, lon, alt, course, color }, …], { sizeFactor });
 *
 * alt is metres (exaggeration already applied by the caller); course is true
 * degrees or null (null → no rotation, model faces north). update() rebuilds
 * the instance matrices and triggers one repaint — call it only when the
 * instance set actually changed.
 */
export function createModelLayer(map) {
  const scene = new THREE.Scene();
  const camera = new THREE.Camera();
  let renderer = null;
  const meshes = {}; // kind → InstancedMesh
  let stemLines = null; // aircraft altitude stems (ground → model), one LineSegments
  let stemVerts = []; // [x,y,z, x,y,z, …] relative to `origin`, 2 per stem
  // Per-vertex dash-pattern distance, normalised to [0,1] PER STEM (not real
  // mercator length) — a 36,000ft airliner and a 500ft helicopter both read as
  // the same handful of dashes instead of one solid line and one all-gaps.
  let stemDist = [];
  let instances = [];
  let sizeFactor = 1;
  let builtZoom = null; // zoom the matrices were built at (px-floor depends on it)
  let dirty = false;

  // Flat directional lighting — enough to read the low-poly facets. The scene
  // is mercator space (x = east, y = SOUTH, z = up), so the hemisphere light's
  // "sky" axis must be +Z — its default +Y would lay the sky/ground gradient
  // on its side (sky colour arriving from the southern horizon). Lights only
  // care about direction, so the tiny mercator scale is irrelevant.
  const hemi = new THREE.HemisphereLight(0xffffff, 0x3a4350, 2.4);
  hemi.position.set(0, 0, 1);
  scene.add(hemi);
  const sun = new THREE.DirectionalLight(0xffffff, 1.8);
  sun.position.set(0.4, -0.6, 1); // up-and-from-the-north
  scene.add(sun);

  const tmpMat = new THREE.Matrix4();
  const tmpRot = new THREE.Matrix4();
  const tmpScale = new THREE.Matrix4();
  const tmpColor = new THREE.Color();
  const originMat = new THREE.Matrix4();

  // Per-instance values that do NOT depend on zoom, derived once per update():
  // absolute mercator position (kept in float64 JS numbers), the metres →
  // mercator-unit factor, cos(lat) for the px floor, course radians, colour.
  // Zoom-driven rebuilds then only recompose the scale term — no
  // MercatorCoordinate allocations, no colour-string parsing.
  let prepared = [];
  // Precision: instance translations are stored RELATIVE to this origin (the
  // first instance), so the float32 instanceMatrix carries small numbers at
  // full precision; the origin is re-added in float64 on the CPU each frame
  // (camera matrix × T(origin)). Absolute ~0.5 mercator translations in
  // float32 quantize at ~1–2 m — visible vertex jitter past ~z16.
  let origin = { x: 0, y: 0, z: 0 };

  const prepare = () => {
    prepared = [];
    for (const ins of instances) {
      if (!KIND_SIZE[ins.kind]) continue;
      const merc = maplibregl.MercatorCoordinate.fromLngLat(
        [ins.lon, ins.lat], Number.isFinite(ins.alt) ? ins.alt : 0);
      prepared.push({
        kind: ins.kind,
        x: merc.x,
        y: merc.y,
        z: merc.z,
        unit: merc.meterInMercatorCoordinateUnits(),
        cosLat: Math.cos((ins.lat * Math.PI) / 180),
        courseRad: Number.isFinite(ins.course) ? (ins.course * Math.PI) / 180 : null,
        color: ins.color || '#8a8f98',
      });
    }
    origin = prepared.length
      ? { x: prepared[0].x, y: prepared[0].y, z: prepared[0].z }
      : { x: 0, y: 0, z: 0 };

    // Altitude stems: a line from each aircraft down to the ground point, so
    // its height reads at a glance. Endpoints are zoom-independent (unlike the
    // model scale), stored relative to the shared origin like the matrices.
    stemVerts = [];
    stemDist = [];
    for (const ins of instances) {
      if (ins.kind !== 'aircraft' || !Number.isFinite(ins.stemFrom) || !(ins.alt > ins.stemFrom)) continue;
      const top = maplibregl.MercatorCoordinate.fromLngLat([ins.lon, ins.lat], ins.alt);
      const bot = maplibregl.MercatorCoordinate.fromLngLat([ins.lon, ins.lat], ins.stemFrom);
      stemVerts.push(top.x - origin.x, top.y - origin.y, top.z - origin.z,
        bot.x - origin.x, bot.y - origin.y, bot.z - origin.z);
      stemDist.push(0, 1); // normalised — see the field comment above
    }
  };

  // Push the prepared stem endpoints into the LineSegments geometry. Called on
  // the update() path only — stems don't change with zoom.
  const applyStems = () => {
    if (!stemLines) return;
    stemLines.geometry.setAttribute('position', new THREE.Float32BufferAttribute(stemVerts, 3));
    stemLines.geometry.setAttribute('lineDistance', new THREE.Float32BufferAttribute(stemDist, 1));
    stemLines.geometry.setDrawRange(0, stemVerts.length / 3);
    stemLines.geometry.attributes.position.needsUpdate = true;
    stemLines.geometry.attributes.lineDistance.needsUpdate = true;
  };

  // withColors: colours only change with the instance set (update() path), so
  // zoom-driven rebuilds skip setColorAt and the instanceColor upload.
  const rebuildMatrices = (withColors) => {
    if (!renderer) {
      dirty = true; // update() before onAdd — built once the layer attaches
      return;
    }
    dirty = false;
    let zoom = 10;
    try { zoom = map.getZoom(); } catch { /* map torn down */ }
    builtZoom = zoom;
    const counts = { aircraft: 0, vessel: 0, person: 0, marker: 0 };
    for (const p of prepared) {
      const mesh = meshes[p.kind];
      const size = KIND_SIZE[p.kind];
      if (!mesh || !size) continue;
      const i = counts[p.kind];
      if (i >= MAX_INSTANCES) continue;
      // Screen-size floor: metres-per-pixel at this lat/zoom.
      const mpp = (156543.03392 * p.cosLat) / 2 ** zoom;
      const meters = Math.max(size.meters, size.minPx * mpp) * sizeFactor;
      const s = p.unit * meters;
      // T · Rz(course) · S(s, −s, s): mercator y grows SOUTH, so the −y scale
      // maps the geometry's +Y nose to north; with that mirror in place a +Z
      // rotation by the course radians turns the nose to the true heading
      // (course 90° → east). No course → no rotation → faces north.
      tmpMat.makeTranslation(p.x - origin.x, p.y - origin.y, p.z - origin.z);
      if (p.courseRad != null) tmpMat.multiply(tmpRot.makeRotationZ(p.courseRad));
      tmpMat.multiply(tmpScale.makeScale(s, -s, s));
      mesh.setMatrixAt(i, tmpMat);
      if (withColors) mesh.setColorAt(i, tmpColor.set(p.color));
      counts[p.kind] += 1;
    }
    for (const [kind, mesh] of Object.entries(meshes)) {
      const n = counts[kind];
      mesh.count = n;
      if (n === 0) continue; // nothing drawn — no upload for empty meshes
      mesh.instanceMatrix.needsUpdate = true;
      // Bound the GPU upload to the live rows, not the full 2048-slot buffer.
      mesh.instanceMatrix.clearUpdateRanges();
      mesh.instanceMatrix.addUpdateRange(0, n * 16);
      if (withColors && mesh.instanceColor) {
        mesh.instanceColor.needsUpdate = true;
        mesh.instanceColor.clearUpdateRanges();
        mesh.instanceColor.addUpdateRange(0, n * 3);
      }
    }
  };

  const layer = {
    id: 'tak-models',
    type: 'custom',
    renderingMode: '3d',

    onAdd(m, gl) {
      for (const [kind, build] of Object.entries(GEOMETRY_BUILDERS)) {
        // DoubleSide: the −y mirror in the instance matrix flips the winding,
        // and it lives outside object.matrixWorld so three can't auto-correct
        // the front face — double-siding sidesteps the culling entirely.
        const material = new THREE.MeshLambertMaterial({ color: 0xffffff, side: THREE.DoubleSide });
        const mesh = new THREE.InstancedMesh(build(), material, MAX_INSTANCES);
        mesh.count = 0;
        // Bounding-sphere culling breaks with a world-spanning instance set;
        // TakMap already budgets/culls what gets instanced.
        mesh.frustumCulled = false;
        mesh.instanceMatrix.setUsage(THREE.DynamicDrawUsage);
        meshes[kind] = mesh;
        scene.add(mesh);
      }
      // Aircraft altitude stems — white dashed gl.LINES, plane→ground. dashSize/
      // gapSize are in the SAME normalised [0,1]-per-stem units as lineDistance
      // (prepare()), not mercator metres, so ~6 dashes render per stem
      // regardless of the aircraft's actual altitude.
      stemLines = new THREE.LineSegments(
        new THREE.BufferGeometry(),
        new THREE.LineDashedMaterial({
          color: 0xffffff, dashSize: 1 / 12, gapSize: 1 / 12, transparent: true, opacity: 0.85,
        }),
      );
      stemLines.frustumCulled = false;
      scene.add(stemLines);

      renderer = new THREE.WebGLRenderer({ canvas: m.getCanvas(), context: gl });
      renderer.autoClear = false; // draw over the map, never clear it
      if (dirty) rebuildMatrices(true);
      applyStems();
    },

    render(gl, matrix) {
      if (!renderer) return;
      // The px size floor was computed at builtZoom — rebuild once the camera
      // has zoomed meaningfully so distant models keep their readable size.
      // Scale-only: positions and colours are zoom-independent (prepared at
      // update() time), so a continuous zoom never re-derives or re-uploads
      // them; 0.25 hysteresis keeps the recompose off the per-frame path.
      let zoom = builtZoom;
      try { zoom = map.getZoom(); } catch { /* ignore */ }
      if (dirty) rebuildMatrices(true);
      else if (builtZoom != null && Math.abs(zoom - builtZoom) > 0.25) rebuildMatrices(false);
      if (!prepared.length) return;
      // Re-add the relative-translation origin in float64 on the CPU
      // (THREE.Matrix4 elements are doubles): map matrix × T(origin).
      camera.projectionMatrix
        .fromArray(matrix)
        .multiply(originMat.makeTranslation(origin.x, origin.y, origin.z));
      // The canvas resizes with the map; three caches its viewport, so pin it.
      const canvas = map.getCanvas();
      renderer.resetState();
      renderer.setViewport(0, 0, canvas.width, canvas.height);
      renderer.render(scene, camera);
    },

    onRemove() {
      for (const mesh of Object.values(meshes)) {
        scene.remove(mesh);
        mesh.geometry.dispose();
        mesh.material.dispose();
        mesh.dispose();
      }
      for (const kind of Object.keys(meshes)) delete meshes[kind];
      if (stemLines) {
        scene.remove(stemLines);
        stemLines.geometry.dispose();
        stemLines.material.dispose();
        stemLines = null;
      }
      // Deliberately no renderer.dispose(): the GL context belongs to the map.
      renderer = null;
    },
  };

  const update = (next, opts = {}) => {
    instances = Array.isArray(next) ? next : [];
    const f = Number(opts.sizeFactor);
    sizeFactor = Number.isFinite(f) && f > 0 ? f : 1;
    prepare();
    rebuildMatrices(true);
    applyStems();
    try { map.triggerRepaint(); } catch { /* map torn down */ }
  };

  const dispose = () => {
    try {
      if (map.getLayer(layer.id)) map.removeLayer(layer.id); // fires onRemove
    } catch { /* style already gone */ }
  };

  return { layer, update, dispose };
}
