#!/usr/bin/env bash
# Generate responsive AVIF + WebP variants for the site's images.
#
#   tools/optimize-images.sh            encode anything missing or older than its source
#   tools/optimize-images.sh -f         re-encode everything
#   tools/optimize-images.sh hero-map   only the named image(s)
#   tools/optimize-images.sh --og       also rebuild assets/og-image.jpg
#
# Sources stay in assets/<name>.{jpg,png} (they are the <img src> fallbacks).
# Variants go to assets/img/<name>-<w>.{avif,webp}. Widths larger than the
# source are skipped (never upscale). Requires macOS sips plus cwebp and
# avifenc (brew install webp libavif).
#
# Quality can be overridden per run, e.g. UI_AVIF_Q=58 tools/optimize-images.sh -f
#
# New image: add a line to IMAGES below, run the script, then copy a <picture>
# block from a page that shows an image in the same slot (same sizes attr).
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SRC="$ROOT/assets"
OUT="$ROOT/assets/img"
CWEBP="${CWEBP:-/opt/homebrew/bin/cwebp}"
AVIFENC="${AVIFENC:-/opt/homebrew/bin/avifenc}"

# Photo / satellite imagery.
PHOTO_AVIF_Q="${PHOTO_AVIF_Q:-55}"
PHOTO_WEBP_Q="${PHOTO_WEBP_Q:-78}"
# Admin-console screenshots with small text on dark backgrounds.
UI_AVIF_Q="${UI_AVIF_Q:-62}"
UI_WEBP_Q="${UI_WEBP_Q:-86}"
AVIF_SPEED="${AVIF_SPEED:-4}"

# name          class  widths
IMAGES="
hero-map        photo  800 1200 1800
terrain-3d      photo  800 1280 1920
buildings-3d    photo  800 1280 1920
operator        photo  480 800 1200
overlays        photo  480 800 1200
dashboard       ui     480 800 1200
network         ui     480 800 1200
security        ui     480 800 1200
geofences       ui     480 800 1200
offline         ui     480 800 1200
elevation       ui     480 800 1200
certificates    ui     480 800 1200
logs            ui     480 800 1200
casevac         ui     480 800 1200
users           ui     480 800 1200
mediamtx        ui     480 800 1200
gateways        ui     480 800 1200
"

FORCE=0
OG=0
ONLY=()
for arg in "$@"; do
  case "$arg" in
    -f|--force) FORCE=1 ;;
    --og) OG=1 ;;
    -h|--help) sed -n '2,17p' "$0"; exit 0 ;;
    *) ONLY+=("$arg") ;;
  esac
done

for bin in "$CWEBP" "$AVIFENC" sips; do
  command -v "$bin" >/dev/null || { echo "missing: $bin" >&2; exit 1; }
done

mkdir -p "$OUT"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

width_of() { sips -g pixelWidth "$1" | awk '/pixelWidth/{print $2}'; }

# needs <out> <src>: true when out is missing, stale, or -f was given
needs() { [ "$FORCE" = 1 ] || [ ! -s "$1" ] || [ "$2" -nt "$1" ]; }

encode() {
  local name="$1" class="$2"; shift 2
  local src
  src="$(ls "$SRC/$name".jpg "$SRC/$name".png 2>/dev/null | head -1 || true)"
  [ -n "$src" ] || { echo "skip $name: no source in assets/" >&2; return; }
  local srcw; srcw="$(width_of "$src")"

  # UI: full-res chroma (4:4:4) keeps coloured badges and small text crisp
  # for about the same bytes; sharp_yuv does the same job for WebP.
  local aq wq yuv webp_extra=()
  if [ "$class" = ui ]; then
    aq="$UI_AVIF_Q"; wq="$UI_WEBP_Q"; yuv=444; webp_extra=(-sharp_yuv)
  else
    aq="$PHOTO_AVIF_Q"; wq="$PHOTO_WEBP_Q"; yuv=420
  fi

  for w in "$@"; do
    if [ "$w" -gt "$srcw" ]; then
      echo "skip $name-$w: source is only ${srcw}px wide"
      continue
    fi
    local avif="$OUT/$name-$w.avif" webp="$OUT/$name-$w.webp"
    needs "$avif" "$src" || needs "$webp" "$src" || continue

    # Lossless intermediate so JPEG sources are not re-compressed twice.
    local tmp="$TMP/$name-$w.png"
    if [ "$w" -eq "$srcw" ]; then
      sips -s format png "$src" --out "$tmp" >/dev/null
    else
      sips -s format png --resampleWidth "$w" "$src" --out "$tmp" >/dev/null
    fi

    if needs "$avif" "$src"; then
      "$AVIFENC" -q "$aq" -s "$AVIF_SPEED" -j all -d 8 -y "$yuv" \
        --ignore-icc --ignore-exif --ignore-xmp "$tmp" "$avif" >/dev/null
    fi
    if needs "$webp" "$src"; then
      "$CWEBP" -quiet -q "$wq" -m 6 -metadata none "${webp_extra[@]}" "$tmp" -o "$webp"
    fi
    printf '%-24s avif %7s  webp %7s\n' "$name-$w" \
      "$(stat -f%z "$avif")" "$(stat -f%z "$webp")"
  done
}

while read -r name class widths; do
  [ -n "${name:-}" ] || continue
  if [ "${#ONLY[@]}" -gt 0 ]; then
    match=0
    for o in "${ONLY[@]}"; do [ "$o" = "$name" ] && match=1; done
    [ "$match" = 1 ] || continue
  fi
  # shellcheck disable=SC2086
  encode "$name" "$class" $widths
done <<< "$IMAGES"

# Social card: 1200x630 crop of the map area of hero-map.jpg (no right panel).
# Crop box is in source pixels: OG_X/OG_Y offset, OG_W wide, height = OG_W*630/1200.
if [ "$OG" = 1 ]; then
  OG_X="${OG_X:-0}"; OG_Y="${OG_Y:-0}"; OG_W="${OG_W:-1424}"; OG_Q="${OG_Q:-70}"
  OG_H=$(( OG_W * 630 / 1200 ))
  for bin in jpegtran cjpeg; do
    command -v "$bin" >/dev/null || { echo "missing: $bin (brew install jpeg-turbo)" >&2; exit 1; }
  done
  # sips only crops around the centre (it ignores --cropOffset), so crop with
  # jpegtran (lossless), resize with sips, encode with cjpeg. Keep OG_X/OG_Y
  # multiples of 16 so the lossless crop lands exactly.
  jpegtran -copy none -crop "${OG_W}x${OG_H}+${OG_X}+${OG_Y}" "$SRC/hero-map.jpg" > "$TMP/og-crop.jpg"
  sips -s format tga -z 630 1200 "$TMP/og-crop.jpg" --out "$TMP/og.tga" >/dev/null
  cjpeg -quality "$OG_Q" -optimize -progressive "$TMP/og.tga" > "$SRC/og-image.jpg"
  echo "og-image.jpg $(sips -g pixelWidth -g pixelHeight "$SRC/og-image.jpg" | awk '/pixel/{printf $2" "}') $(stat -f%z "$SRC/og-image.jpg") bytes"
fi
