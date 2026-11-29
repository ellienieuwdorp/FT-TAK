#!/bin/sh
# Watch /mapdata/jobs for build requests and run Planetiler for each.
# Job file  (jobs/<id>.json):   { "id", "name", "area", "bounds", "minzoom", "maxzoom" }
#   area   = a Geofabrik region name (e.g. "monaco", "netherlands") — Planetiler
#            downloads the OSM extract; OR
#   bounds = "minLon,minLat,maxLon,maxLat" used with the planet source (clipped).
# Output:   packages/<name>.mbtiles  (vector tiles, OpenMapTiles schema → has
#           building footprints + render_height for client-side 3D extrusion).
# Status:   jobs/<id>.status  = {"state":"queued|running|done|failed","at":...,"detail":...}
set -eu

MAPDATA="${MAPDATA:-/mapdata}"
JOBS="$MAPDATA/jobs"
OUT="$MAPDATA/packages"
WORK="$MAPDATA/work"
mkdir -p "$JOBS" "$OUT" "$WORK"

echo "map-builder: watching $JOBS (Planetiler $(java -jar /planetiler.jar --version 2>/dev/null | head -1 || echo '?'))"

status() { printf '{"state":"%s","at":"%s","detail":%s}\n' "$1" "$(date -u +%FT%TZ)" "${3:-null}" > "$JOBS/$2.status"; }

while true; do
  for job in "$JOBS"/*.json; do
    [ -e "$job" ] || continue
    id=$(jq -r '.id' "$job")
    name=$(jq -r '.name // .id' "$job")
    area=$(jq -r '.area // empty' "$job")
    bounds=$(jq -r '.bounds // empty' "$job")
    minz=$(jq -r '.minzoom // 0' "$job")
    maxz=$(jq -r '.maxzoom // 14' "$job")
    log="$JOBS/$id.log"

    status running "$id" "\"generating\""
    mv "$job" "$job.processing" 2>/dev/null || true

    set +e
    # Planetiler flags (verified against the pinned jar): --area downloads a
    # Geofabrik extract; --bounds clips (needs a source area — planet when only
    # a box is given); output path is --output (format inferred from .mbtiles).
    if [ -n "$area" ]; then
      java "-Xmx${MAPBUILDER_XMX:-2g}" -jar /planetiler.jar \
        --area="$area" --download \
        --minzoom="$minz" --maxzoom="$maxz" \
        ${bounds:+--bounds="$bounds"} \
        --output="$OUT/$name.mbtiles.tmp" \
        --tmpdir="$WORK/$id" --force > "$log" 2>&1
      rc=$?
    elif [ -n "$bounds" ]; then
      java "-Xmx${MAPBUILDER_XMX:-2g}" -jar /planetiler.jar \
        --area=planet --download --bounds="$bounds" \
        --minzoom="$minz" --maxzoom="$maxz" \
        --output="$OUT/$name.mbtiles.tmp" \
        --tmpdir="$WORK/$id" --force > "$log" 2>&1
      rc=$?
    else
      echo "job $id has neither area nor bounds" > "$log"; rc=2
    fi
    set -e

    if [ "$rc" = 0 ] && [ -f "$OUT/$name.mbtiles.tmp" ]; then
      mv "$OUT/$name.mbtiles.tmp" "$OUT/$name.mbtiles"
      status done "$id" "\"$name.mbtiles\""
    else
      rm -f "$OUT/$name.mbtiles.tmp"
      status failed "$id" "\"see $id.log\""
    fi
    rm -f "$job.processing"
    rm -rf "$WORK/$id"
  done
  sleep 3
done
