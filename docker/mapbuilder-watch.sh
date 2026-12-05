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
AGENT="$MAPDATA/agent.status"   # build-agent liveness heartbeat (so the admin can show last contact)
OUT3D="$MAPDATA/packages3d"     # 3D-buildings data packages (format:3dbuildings)
mkdir -p "$JOBS" "$OUT" "$WORK" "$SRC" "$OUT3D"

echo "map-builder: watching $JOBS (Planetiler $(java -jar /planetiler.jar --version 2>/dev/null | head -1 || echo '?'))"

# Write <id>.status atomically (tmp + mv) so the api never reads a half-written
# file. $3 is a plain string; jq encodes it safely (log lines have quotes etc.).
status() {  # state  id  [detail]
  jq -cn --arg s "$1" --arg at "$(date -u +%FT%TZ)" --arg d "${3:-}" \
    '{state:$s, at:$at, detail:(if $d=="" then null else $d end)}' > "$JOBS/$2.status.tmp" \
    && mv "$JOBS/$2.status.tmp" "$JOBS/$2.status"
}

# Build-agent liveness: refresh agent.status every tick (idle OR building) with a
# UTC timestamp, so the admin can show "last contact Ns ago" and whether the
# sidecar is alive even when no build is running.
heartbeat() {  # [current-build-id]
  jq -cn --arg at "$(date -u +%FT%TZ)" --arg b "${1:-}" \
    '{at:$at, building:(if $b=="" then null else $b end)}' > "$AGENT.tmp" 2>/dev/null \
    && mv "$AGENT.tmp" "$AGENT" 2>/dev/null || true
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
# Polls <id>.cancel each tick — the api drops that marker on DELETE /jobs/{id}
# so a build removed from the admin UI while it's running actually stops,
# instead of finishing anyway and recreating its status/package.
run_with_heartbeat() {  # id log  -- cmd...
  _id="$1"; _log="$2"; shift 2
  "$@" > "$_log" 2>&1 &
  _pid=$!
  while kill -0 "$_pid" 2>/dev/null; do
    if [ -e "$JOBS/$_id.cancel" ]; then
      kill "$_pid" 2>/dev/null || true
      sleep 1
      kill -9 "$_pid" 2>/dev/null || true
      break
    fi
    heartbeat "$_id"
    _sz=$(du -sh "$WORK/$_id" 2>/dev/null | cut -f1)
    _last=$(grep -aEv '^[[:space:]]*$' "$_log" 2>/dev/null | tail -n1 | tr -d '\r' | cut -c1-140)
    # Planetiler logs progress as "<phase>: [ NN% …]" (features, write, …) and
    # downloads as "… NN%". Surface the newest percent as real progress
    # (e.g. "write · 42%") instead of just a byte count.
    _prog=$(grep -aoE '[A-Za-z_]+: *\[ *[0-9]+%' "$_log" 2>/dev/null | tail -n1 | sed -E 's/: *\[ */ · /')
    if [ -n "$_prog" ]; then
      status running "$_id" "$_prog · ${_sz:-0}"
    else
      status running "$_id" "building · ${_sz:-0} · ${_last}"
    fi
    sleep 5
  done
  wait "$_pid" 2>/dev/null || true
}

while true; do
  heartbeat ""   # liveness while idle (during a build, run_with_heartbeat refreshes it)

  # Drop stray cancel markers: the api writes <id>.cancel on every delete, even
  # for a build that already finished (nothing running to stop), so sweep the
  # ones with no matching job/processing file left to apply to.
  for c in "$JOBS"/*.cancel; do
    [ -e "$c" ] || continue
    base="${c%.cancel}"
    [ -e "$base.json" ] || [ -e "$base.json.processing" ] || rm -f "$c"
  done

  for job in "$JOBS"/*.json; do
    [ -e "$job" ] || continue
    id=$(jq -r '.id' "$job")
    name=$(jq -r '.name // .id' "$job")
    area=$(jq -r '.area // empty' "$job")
    bounds=$(jq -r '.bounds // empty' "$job")
    minz=$(jq -r '.minzoom // 0' "$job")
    maxz=$(jq -r '.maxzoom // 14' "$job")
    # format (main): "vector" (default) builds OpenMapTiles MBTiles; "3dbuildings"
    # also extrudes an OSM→3D-Tiles data package.
    format=$(jq -r '.format // "vector"' "$job")
    # ATAK base-layer mode to stamp into the finished vector mbtiles (auto|overlay|base).
    overlay_mode=$(jq -r '.overlayMode // "auto"' "$job")
    # layers (vector builds): "building" (default) = 3D-buildings overlay only
    # (small, for the web 3D Buildings layer); "all" = full OpenMapTiles map that
    # paints the globe standalone in ATAK (bigger/slower, like a Map Room map).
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

    # 3D-buildings package: extrude OSM footprints into a 3D Tiles tileset + a
    # footprint overlay, bundled as a TAK data package (zip). Needs the raw OSM
    # extract, so it runs the buildings build too — the MBTiles it produces also
    # feeds the web map's 3D Buildings overlay (a free by-product).
    if [ "$format" = "3dbuildings" ]; then
      set +e
      if [ -z "$area" ]; then
        echo "3dbuildings needs a Geofabrik region (area), not just a bounds box" > "$log"; rc=2
      else
        run_with_heartbeat "$id" "$log" \
          java "-Xmx${MAPBUILDER_XMX:-2g}" -jar /planetiler.jar \
          --area="$area" --download --only_layers=building \
          --minzoom="$minz" --maxzoom="$maxz" \
          ${bounds:+--bounds="$bounds"} \
          --output="$tmpout" --download_dir="$SRC" --tmpdir="$WORK/$id/pt" --force
        rc=$?
        if [ -e "$JOBS/$id.cancel" ]; then rc=99; fi
        if [ "$rc" = 0 ]; then
          extract=$(find "$SRC" -iname '*.osm.pbf' 2>/dev/null | grep -i "$area" | head -n1)
          [ -z "$extract" ] && extract=$(find "$SRC" -iname '*.osm.pbf' 2>/dev/null | head -n1)
          if [ -n "$extract" ]; then
            # A bounds box also clips the raw extract before extrusion — the
            # regional .osm.pbf can be huge, and without this the 3D Tiles
            # output always covered the WHOLE region regardless of the box
            # (buildings3d.py itself has no bbox option, it extrudes everything
            # it's handed).
            if [ -n "$bounds" ] && command -v osmium >/dev/null 2>&1; then
              status running "$id" "clipping extract to the box"
              if osmium extract -b "$bounds" -o "$WORK/$id/clip.osm.pbf" --overwrite "$extract" >> "$log" 2>&1; then
                extract="$WORK/$id/clip.osm.pbf"
              else
                echo "bbox clip failed, extruding the whole region instead" >> "$log"
              fi
            fi
            status running "$id" "extruding buildings to 3D Tiles"
            mkdir -p "$OUT3D" "$WORK/$id/3d"
            "${PY3D:-python3}" /buildings3d.py "$extract" "$WORK/$id/3d" \
              --name "$name" --zip "$WORK/$id/3d/$name.zip" >> "$log" 2>&1
            rc=$?
            if [ "$rc" = 0 ] && [ -f "$WORK/$id/3d/$name.zip" ]; then
              mv "$WORK/$id/3d/$name.zip" "$OUT3D/$name.zip"
              [ -f "$tmpout" ] && mv "$tmpout" "$OUT/$name.mbtiles"
            fi
          else
            echo "no OSM extract found under $SRC for area '$area'" >> "$log"; rc=3
          fi
        fi
      fi
      set -e
      if [ -e "$JOBS/$id.cancel" ]; then
        rm -f "$OUT3D/$name.zip" "$JOBS/$id.cancel" "$job.processing" "$log"
        echo "map-builder: cancelled job $id"
      elif [ "$rc" = 0 ] && [ -f "$OUT3D/$name.zip" ]; then
        sz=$(du -sh "$OUT3D/$name.zip" 2>/dev/null | cut -f1)
        status done "$id" "$name.zip · ${sz:-?}"
      else
        status failed "$id" "see $id.log"
      fi
      rm -f "$job.processing"
      rm -rf "$WORK/$id"
      continue
    fi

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
      if [ -e "$JOBS/$id.cancel" ]; then rc=99; fi
    elif [ -n "$bounds" ]; then
      # A bounds box with NO source region used to default to --area=planet,
      # which downloads the ENTIRE ~90GB planet just to clip out a few km² — a
      # disk footgun that can fill the volume. Clipping always needs a source:
      # the region path (area + bounds) downloads the regional extract and clips
      # to the box; the explicit Whole World option (area="planet") builds the
      # full planet on purpose (for streaming to devices). A bare box is refused.
      echo "This build has a bounds box but no source region to clip from." > "$log"
      echo "Pick a region (e.g. germany) and draw/keep the box to clip it, or choose the Whole World option to build the full planet on purpose." >> "$log"
      rc=2
    else
      echo "job $id has neither area nor bounds" > "$log"; rc=2
    fi
    set -e

    if [ "$rc" = 0 ] && [ -f "$tmpout" ]; then
      mv "$tmpout" "$OUT/$name.mbtiles"
      # ATAK decides overlay-vs-base for a bundled/offline mbtiles from the STANDARD
      # metadata `type` (overlay|baselayer). A building-only tileset has NO base, so it
      # must be `overlay` or ATAK paints the globe grey (and it never draws over
      # imagery). Resolve from the chosen base-layer mode, else the layer content; also
      # record the explicit per-set override for the online StreamingTiles descriptor.
      case "$overlay_mode" in
        overlay) mb_type=overlay ;;
        base) mb_type=baselayer ;;
        *) if [ "$layers" = "building" ]; then mb_type=overlay; else mb_type=baselayer; fi ;;
      esac
      python3 - "$OUT/$name.mbtiles" "$mb_type" "$overlay_mode" >> "$log" 2>&1 <<'PY' || true
import sqlite3, sys
db, mb_type, mode = sys.argv[1], sys.argv[2], sys.argv[3]
con = sqlite3.connect(db)
def put(k, v):
    con.execute("DELETE FROM metadata WHERE name=?", (k,))
    con.execute("INSERT INTO metadata(name, value) VALUES(?, ?)", (k, v))
put("type", mb_type)                 # standard key ATAK's offline mbtiles reader uses
if mode in ("overlay", "base"):
    put("fttak_overlay", mode)       # explicit per-set override for the stream descriptor
con.commit(); con.close()
PY
      sz=$(du -sh "$OUT/$name.mbtiles" 2>/dev/null | cut -f1)
      status done "$id" "$name.mbtiles · ${sz:-?}"
    elif [ -e "$JOBS/$id.cancel" ]; then
      rm -f "$OUT/$name.mbtiles.tmp" "$JOBS/$id.cancel" "$log"
      echo "map-builder: cancelled job $id"
    else
      rm -f "$OUT/$name.mbtiles.tmp"
      status failed "$id" "see $id.log"
    fi
    rm -f "$job.processing"
    rm -rf "$WORK/$id"
  done
  sleep 3
done
