#!/bin/sh
# Watch /mapdata/jobs for build requests and run Planetiler for each.
# Job file  (jobs/<id>.json):   { "id", "name", "area", "bounds", "minzoom", "maxzoom" }
#   area   = a Geofabrik region name (e.g. "monaco", "netherlands") — Planetiler
#            downloads the OSM extract; OR
#   bounds = "minLon,minLat,maxLon,maxLat" used with the planet source (clipped).
# Output:   packages/<name>.mbtiles  (vector tiles — ONLY the OpenMapTiles
#           `building` layer, via --only_layers=building: footprints +
#           render_height for client-side 3D extrusion. These packages exist
#           solely to drive the web map's 3D Buildings overlay, so dropping the
#           other ~15 layers shrinks each tile ~10× and makes them load fast —
#           especially on a cold page refresh.)
# Status:   jobs/<id>.status  = {"state":"queued|running|done|failed","at":ISO,"detail":...}
#           While a build runs the status is refreshed every few seconds with the
#           working-set size + the last Planetiler log line, so the UI can show
#           the build is alive and making progress ("show live progress … so we
#           know its alive"). Builds also resume automatically after a restart.
set -eu

MAPDATA="${MAPDATA:-/mapdata}"
JOBS="$MAPDATA/jobs"
OUT="$MAPDATA/packages"
WORK="$MAPDATA/work"
SRC="$MAPDATA/sources"   # Planetiler downloads (extracts, natural-earth, water) — cached across builds
mkdir -p "$JOBS" "$OUT" "$WORK" "$SRC"

echo "map-builder: watching $JOBS (Planetiler $(java -jar /planetiler.jar --version 2>/dev/null | head -1 || echo '?'))"

# Write <id>.status atomically (tmp + mv) so the api never reads a half-written
# file. $3 is a plain string; jq encodes it safely (log lines have quotes etc.).
status() {  # state  id  [detail]
  jq -cn --arg s "$1" --arg at "$(date -u +%FT%TZ)" --arg d "${3:-}" \
    '{state:$s, at:$at, detail:(if $d=="" then null else $d end)}' > "$JOBS/$2.status.tmp" \
    && mv "$JOBS/$2.status.tmp" "$JOBS/$2.status"
}

# Resume builds interrupted by a restart. A job mid-flight was renamed to
# <id>.json.processing and left stuck "running" forever; put it back in the
# queue so the build restarts. Planetiler --force overwrites a partial output,
# and the Geofabrik extract cached in $SRC means no re-download.
for p in "$JOBS"/*.json.processing; do
  [ -e "$p" ] || continue
  base="${p%.processing}"
  rid=$(jq -r '.id // empty' "$p" 2>/dev/null || echo '')
  mv "$p" "$base" 2>/dev/null || true
  [ -n "$rid" ] && { status queued "$rid" "resuming after server restart"; rm -rf "$WORK/$rid" 2>/dev/null || true; }
  echo "map-builder: requeued interrupted job $(basename "$base")"
done

# Run the build in the background and heartbeat the status until it exits.
run_with_heartbeat() {  # id log  -- cmd...
  _id="$1"; _log="$2"; shift 2
  "$@" > "$_log" 2>&1 &
  _pid=$!
  while kill -0 "$_pid" 2>/dev/null; do
    _sz=$(du -sh "$WORK/$_id" 2>/dev/null | cut -f1)
    _last=$(grep -aEv '^[[:space:]]*$' "$_log" 2>/dev/null | tail -n1 | tr -d '\r' | cut -c1-140)
    status running "$_id" "building · ${_sz:-0} · ${_last}"
    sleep 5
  done
  wait "$_pid"
}

while true; do
  for job in "$JOBS"/*.json; do
    [ -e "$job" ] || continue
    id=$(jq -r '.id' "$job")
    name=$(jq -r '.name // .id' "$job")
    area=$(jq -r '.area // empty' "$job")
    bounds=$(jq -r '.bounds // empty' "$job")
    minz=$(jq -r '.minzoom // 0' "$job")
    maxz=$(jq -r '.maxzoom // 14' "$job")
    # layers: "building" (default) = 3D-buildings overlay only (small, for the web
    # map's 3D Buildings layer); "all" = full OpenMapTiles map that paints the
    # globe standalone in ATAK (bigger/slower, like a Map Room map).
    layers=$(jq -r '.layers // "building"' "$job")
    if [ "$layers" = "building" ]; then only_layers="--only_layers=building"; else only_layers=""; fi
    log="$JOBS/$id.log"

    status running "$id" "starting"
    mv "$job" "$job.processing" 2>/dev/null || true

    # Planetiler infers the archive format from the --output extension, so the
    # staging file must end in .mbtiles — build into the work dir, then move the
    # finished archive into packages so the api never serves a partial.
    mkdir -p "$WORK/$id"
    tmpout="$WORK/$id/out.mbtiles"

    set +e
    # Flags verified against the pinned jar: --area downloads a Geofabrik
    # extract; --bounds clips (needs a source area — planet when only a box).
    if [ -n "$area" ]; then
      run_with_heartbeat "$id" "$log" \
        java "-Xmx${MAPBUILDER_XMX:-2g}" -jar /planetiler.jar \
        --area="$area" --download \
        ${only_layers} \
        --minzoom="$minz" --maxzoom="$maxz" \
        ${bounds:+--bounds="$bounds"} \
        --output="$tmpout" \
        --download_dir="$SRC" --tmpdir="$WORK/$id/pt" --force
      rc=$?
    elif [ -n "$bounds" ]; then
      run_with_heartbeat "$id" "$log" \
        java "-Xmx${MAPBUILDER_XMX:-2g}" -jar /planetiler.jar \
        --area=planet --download --bounds="$bounds" \
        ${only_layers} \
        --minzoom="$minz" --maxzoom="$maxz" \
        --output="$tmpout" \
        --download_dir="$SRC" --tmpdir="$WORK/$id/pt" --force
      rc=$?
    else
      echo "job $id has neither area nor bounds" > "$log"; rc=2
    fi
    set -e

    if [ "$rc" = 0 ] && [ -f "$tmpout" ]; then
      mv "$tmpout" "$OUT/$name.mbtiles"
      sz=$(du -sh "$OUT/$name.mbtiles" 2>/dev/null | cut -f1)
      status done "$id" "$name.mbtiles · ${sz:-?}"
    else
      rm -f "$OUT/$name.mbtiles.tmp"
      status failed "$id" "see $id.log"
    fi
    rm -f "$job.processing"
    rm -rf "$WORK/$id"
  done
  sleep 3
done
