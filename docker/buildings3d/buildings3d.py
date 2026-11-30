#!/usr/bin/env python3
"""
buildings3d — turn an OSM extract's building footprints + heights into a
3D-buildings data package for TAK clients. Produces, in the output dir:

  overlay.geojson   footprints (lon/lat) with a `height` property — universal,
                    renders as 2D polygons in any ATAK via a KML/GeoJSON overlay
  overlay.kml       the same footprints, extruded (relativeToGround) — a stock
                    ATAK fallback that shows building boxes without a plugin
  tileset.json      OGC 3D Tiles 1.1 root, ENU->ECEF georeferenced
  buildings.glb     glTF 2.0 extruded meshes (walls + roof, flat-shaded)

The 3D Tiles half is what a Cesium-capable TAK plugin (Cesium ion for TAK /
GoTAK "3D Tiles") renders as real 3D buildings; the overlay is the no-plugin
fallback. Heights come from OSM `height`, else `building:levels` x 3.2 m, else a
default. Run by the mapbuilder sidecar for a Map Studio `format:"3dbuildings"`
job — see docker/mapbuilder-watch.sh.
"""
import argparse
import json
import math
import os
import uuid
import xml.sax.saxutils as sx
import zipfile

import numpy as np
import osmium
import mapbox_earcut as earcut
from pygltflib import (
    GLTF2, Scene, Node, Mesh, Primitive, Attributes, Buffer, BufferView,
    Accessor, Material, PbrMetallicRoughness,
    ARRAY_BUFFER, ELEMENT_ARRAY_BUFFER, FLOAT, UNSIGNED_INT, SCALAR, VEC3,
)

WGS84_A = 6378137.0
WGS84_E2 = 6.69437999014e-3  # first eccentricity squared
DEFAULT_HEIGHT = 6.0
LEVEL_HEIGHT = 3.2


def parse_height(tags):
    """Metres. Prefer an explicit height tag, then building:levels, then default."""
    h = tags.get("height")
    if h:
        try:
            return max(float(str(h).lower().replace("m", "").strip().split()[0]), 2.0)
        except (ValueError, IndexError):
            pass
    lv = tags.get("building:levels")
    if lv:
        try:
            return max(float(str(lv).split(";")[0]) * LEVEL_HEIGHT, 2.0)
        except ValueError:
            pass
    return DEFAULT_HEIGHT


class BuildingCollector(osmium.SimpleHandler):
    """Assembles building areas (closed ways + multipolygon relations) to polygons."""

    def __init__(self):
        super().__init__()
        self._fab = osmium.geom.GeoJSONFactory()
        self.buildings = []  # list of (list[polygon], height); polygon = [ring, *holes]; ring = [(lon,lat)]

    def area(self, a):
        if a.tags.get("building") in (None, "no"):
            return
        try:
            geo = json.loads(self._fab.create_multipolygon(a))
        except Exception:
            return
        polys = []
        if geo["type"] == "MultiPolygon":
            for poly in geo["coordinates"]:
                polys.append([[(x, y) for x, y in ring] for ring in poly])
        elif geo["type"] == "Polygon":
            polys.append([[(x, y) for x, y in ring] for ring in geo["coordinates"]])
        if polys:
            self.buildings.append((polys, parse_height(a.tags)))


def ecef(lon, lat, h=0.0):
    lon, lat = math.radians(lon), math.radians(lat)
    n = WGS84_A / math.sqrt(1.0 - WGS84_E2 * math.sin(lat) ** 2)
    return (
        (n + h) * math.cos(lat) * math.cos(lon),
        (n + h) * math.cos(lat) * math.sin(lon),
        (n * (1.0 - WGS84_E2) + h) * math.sin(lat),
    )


def enu_to_ecef_transform(lon0, lat0):
    """Column-major 4x4 that maps local ENU metres at the origin to ECEF."""
    rlon, rlat = math.radians(lon0), math.radians(lat0)
    east = (-math.sin(rlon), math.cos(rlon), 0.0)
    north = (-math.sin(rlat) * math.cos(rlon), -math.sin(rlat) * math.sin(rlon), math.cos(rlat))
    up = (math.cos(rlat) * math.cos(rlon), math.cos(rlat) * math.sin(rlon), math.sin(rlat))
    o = ecef(lon0, lat0, 0.0)
    return [
        east[0], east[1], east[2], 0.0,
        north[0], north[1], north[2], 0.0,
        up[0], up[1], up[2], 0.0,
        o[0], o[1], o[2], 1.0,
    ]


def write_geojson(buildings, path):
    feats = []
    for polys, height in buildings:
        if len(polys) == 1:
            geom = {"type": "Polygon", "coordinates": [[list(p) for p in ring] for ring in polys[0]]}
        else:
            geom = {"type": "MultiPolygon",
                    "coordinates": [[[list(p) for p in ring] for ring in poly] for poly in polys]}
        feats.append({"type": "Feature", "properties": {"height": round(height, 1)}, "geometry": geom})
    with open(path, "w") as f:
        json.dump({"type": "FeatureCollection", "features": feats}, f)


def write_kml(buildings, path, name):
    out = ['<?xml version="1.0" encoding="UTF-8"?>',
           '<kml xmlns="http://www.opengis.net/kml/2.2"><Document>',
           '<name>%s — 3D buildings</name>' % sx.escape(name),
           '<Style id="b"><LineStyle><color>ff2fc1b9</color><width>1</width></LineStyle>'
           '<PolyStyle><color>a0d9b85a</color></PolyStyle></Style>']
    for polys, height in buildings:
        for poly in polys:
            out.append('<Placemark><styleUrl>#b</styleUrl><Polygon>'
                       '<extrude>1</extrude><altitudeMode>relativeToGround</altitudeMode>')
            for i, ring in enumerate(poly):
                coords = " ".join("%.7f,%.7f,%.1f" % (x, y, height) for x, y in ring)
                tag = "outerBoundaryIs" if i == 0 else "innerBoundaryIs"
                out.append("<%s><LinearRing><coordinates>%s</coordinates></LinearRing></%s>" % (tag, coords, tag))
            out.append("</Polygon></Placemark>")
    out.append("</Document></kml>")
    with open(path, "w") as f:
        f.write("\n".join(out))


def build_glb(buildings, lon0, lat0, out_glb):
    """Extrude footprints to flat-shaded triangles in glTF Y-up (x=East, y=Up, z=-North)."""
    mlat = math.pi / 180.0 * WGS84_A
    mlon = mlat * math.cos(math.radians(lat0))

    def enu(lon, lat):  # -> (east, north) metres from origin
        return ((lon - lon0) * mlon, (lat - lat0) * mlat)

    pos, nrm = [], []

    def tri(a, b, c):
        ux, uy, uz = b[0] - a[0], b[1] - a[1], b[2] - a[2]
        vx, vy, vz = c[0] - a[0], c[1] - a[1], c[2] - a[2]
        nx, ny, nz = uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx
        ln = math.sqrt(nx * nx + ny * ny + nz * nz) or 1.0
        nx, ny, nz = nx / ln, ny / ln, nz / ln
        for p in (a, b, c):
            pos.extend(p)
            nrm.extend((nx, ny, nz))

    for polys, height in buildings:
        for poly in polys:
            # walls: each ring edge -> quad from ground to height
            for ring in poly:
                for i in range(len(ring) - 1):
                    e0, n0 = enu(*ring[i])
                    e1, n1 = enu(*ring[i + 1])
                    g0 = (e0, 0.0, -n0); g1 = (e1, 0.0, -n1)
                    t0 = (e0, height, -n0); t1 = (e1, height, -n1)
                    tri(g0, g1, t1)
                    tri(g0, t1, t0)
            # roof: triangulate the footprint (exterior + holes) at z=height
            verts2d, rings_end = [], []
            for ring in poly:
                r = ring[:-1] if len(ring) > 1 and ring[0] == ring[-1] else ring
                for x, y in r:
                    verts2d.append(enu(x, y))
                rings_end.append(len(verts2d))
            if len(verts2d) < 3:
                continue
            arr = np.array(verts2d, dtype=np.float32)
            try:
                idx = earcut.triangulate_float32(arr, np.array(rings_end, dtype=np.uint32))
            except Exception:
                continue
            for k in range(0, len(idx) - 2, 3):
                a = verts2d[idx[k]]; b = verts2d[idx[k + 1]]; c = verts2d[idx[k + 2]]
                tri((a[0], height, -a[1]), (b[0], height, -b[1]), (c[0], height, -c[1]))

    if not pos:
        raise SystemExit("no building geometry produced")

    positions = np.array(pos, dtype=np.float32)
    normals = np.array(nrm, dtype=np.float32)
    count = positions.shape[0] // 3
    indices = np.arange(count, dtype=np.uint32)

    idx_b = indices.tobytes()
    pos_b = positions.astype(np.float32).tobytes()
    nrm_b = normals.astype(np.float32).tobytes()
    # 4-byte aligned concatenation (all float32/uint32, already aligned)
    blob = idx_b + pos_b + nrm_b
    pmin = positions.reshape(-1, 3).min(axis=0).tolist()
    pmax = positions.reshape(-1, 3).max(axis=0).tolist()

    gltf = GLTF2()
    gltf.scenes = [Scene(nodes=[0])]
    gltf.scene = 0
    gltf.nodes = [Node(mesh=0)]
    gltf.materials = [Material(
        pbrMetallicRoughness=PbrMetallicRoughness(
            baseColorFactor=[0.80, 0.80, 0.84, 1.0], metallicFactor=0.0, roughnessFactor=0.95),
        doubleSided=True, name="building")]
    gltf.meshes = [Mesh(primitives=[Primitive(
        attributes=Attributes(POSITION=1, NORMAL=2), indices=0, material=0, mode=4)])]
    gltf.accessors = [
        Accessor(bufferView=0, componentType=UNSIGNED_INT, count=count, type=SCALAR,
                 min=[0], max=[count - 1]),
        Accessor(bufferView=1, componentType=FLOAT, count=count, type=VEC3, min=pmin, max=pmax),
        Accessor(bufferView=2, componentType=FLOAT, count=count, type=VEC3),
    ]
    gltf.bufferViews = [
        BufferView(buffer=0, byteOffset=0, byteLength=len(idx_b), target=ELEMENT_ARRAY_BUFFER),
        BufferView(buffer=0, byteOffset=len(idx_b), byteLength=len(pos_b), target=ARRAY_BUFFER),
        BufferView(buffer=0, byteOffset=len(idx_b) + len(pos_b), byteLength=len(nrm_b), target=ARRAY_BUFFER),
    ]
    gltf.buffers = [Buffer(byteLength=len(blob))]
    gltf.set_binary_blob(blob)
    gltf.save(out_glb)
    return count, pmin, pmax


def package_zip(out_dir, zip_path, name):
    """Bundle the artifacts into a TAK-importable mission/data package zip.

    The KML overlay is listed in the manifest Contents so stock ATAK imports it;
    the 3dtiles/ files ride along for a Cesium-capable plugin to pick up.
    """
    uid = str(uuid.uuid4())
    manifest = (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        '<MissionPackageManifest version="2">\n'
        '  <Configuration>\n'
        '    <Parameter name="uid" value="%s"/>\n'
        '    <Parameter name="name" value="%s 3D buildings"/>\n'
        '    <Parameter name="onReceiveDelete" value="false"/>\n'
        '  </Configuration>\n'
        '  <Contents>\n'
        '    <Content ignore="false" zipEntry="overlay/%s.kml"/>\n'
        '  </Contents>\n'
        '</MissionPackageManifest>\n'
    ) % (uid, sx.escape(name), name)
    readme = (
        "%s - 3D buildings package\n\n"
        "3dtiles/tileset.json + buildings.glb : OGC 3D Tiles 1.1, for a Cesium-capable\n"
        "  TAK plugin (Cesium ion for TAK / GoTAK 3D Tiles) - true on-device 3D.\n"
        "overlay/%s.kml      : extruded footprints - imports into any ATAK, no plugin.\n"
        "overlay/%s.geojson  : footprints with a height attribute.\n"
    ) % (name, name, name)
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("MANIFEST/manifest.xml", manifest)
        z.writestr("README.txt", readme)
        z.write(os.path.join(out_dir, "tileset.json"), "3dtiles/tileset.json")
        z.write(os.path.join(out_dir, "buildings.glb"), "3dtiles/buildings.glb")
        z.write(os.path.join(out_dir, "overlay.kml"), "overlay/%s.kml" % name)
        z.write(os.path.join(out_dir, "overlay.geojson"), "overlay/%s.geojson" % name)


def main():
    global DEFAULT_HEIGHT
    ap = argparse.ArgumentParser(description="OSM buildings -> 3D Tiles + footprint overlay package")
    ap.add_argument("src", help="input .osm.pbf extract")
    ap.add_argument("out_dir", help="directory for the generated artifacts")
    ap.add_argument("--name", default="area", help="package name / slug")
    ap.add_argument("--zip", dest="zip_path", default=None, help="also bundle a data-package zip here")
    ap.add_argument("--default-height", type=float, default=DEFAULT_HEIGHT, help="fallback building height (m)")
    args = ap.parse_args()

    DEFAULT_HEIGHT = args.default_height
    os.makedirs(args.out_dir, exist_ok=True)

    col = BuildingCollector()
    col.apply_file(args.src, locations=True)
    buildings = col.buildings
    if not buildings:
        raise SystemExit("no buildings found in extract")

    # origin = bbox centre of all footprint vertices
    xs = [x for polys, _ in buildings for poly in polys for ring in poly for x, _ in ring]
    ys = [y for polys, _ in buildings for poly in polys for ring in poly for _, y in ring]
    lon0 = (min(xs) + max(xs)) / 2.0
    lat0 = (min(ys) + max(ys)) / 2.0

    write_geojson(buildings, os.path.join(args.out_dir, "overlay.geojson"))
    write_kml(buildings, os.path.join(args.out_dir, "overlay.kml"), args.name)
    count, pmin, pmax = build_glb(buildings, lon0, lat0, os.path.join(args.out_dir, "buildings.glb"))

    # 3D Tiles 1.1 root. boundingVolume.box in the ENU tile frame (x=E,y=N,z=U).
    # glTF is authored Y-up; the renderer's Y-up->Z-up puts (E,Up,-N) -> (E,N,Up).
    e_min, u_min, nn_max = pmin   # pmin = (east_min, up_min, -north_max)
    e_max, u_max, nn_min = pmax
    n_min, n_max = -nn_min, -nn_max
    cx, cy, cz = (e_min + e_max) / 2, (n_min + n_max) / 2, (u_min + u_max) / 2
    hx, hy, hz = (e_max - e_min) / 2 or 1, (n_max - n_min) / 2 or 1, (u_max - u_min) / 2 or 1
    tileset = {
        "asset": {"version": "1.1", "tilesetVersion": "buildings3d-1"},
        "geometricError": 512.0,
        "root": {
            "transform": enu_to_ecef_transform(lon0, lat0),
            "boundingVolume": {"box": [cx, cy, cz, hx, 0, 0, 0, hy, 0, 0, 0, hz]},
            "geometricError": 0.0,
            "refine": "ADD",
            "content": {"uri": "buildings.glb"},
        },
    }
    with open(os.path.join(args.out_dir, "tileset.json"), "w") as f:
        json.dump(tileset, f)

    if args.zip_path:
        package_zip(args.out_dir, args.zip_path, args.name)

    print("buildings=%d triangles=%d origin=%.5f,%.5f%s" % (
        len(buildings), count // 3, lon0, lat0,
        ("  zip=" + args.zip_path) if args.zip_path else ""))


if __name__ == "__main__":
    main()
