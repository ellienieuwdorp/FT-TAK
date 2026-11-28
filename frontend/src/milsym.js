// MIL-STD-2525 symbology for CoT atoms, built on milsymbol.
//
// CoT atom types are "a-<affiliation>-<dimension>-<function...>":
//   affiliation  f/h/n/u/s/a/j/k/p  →  2525 standard identity F/H/N/U/S/A/J/K/P
//   dimension    G/A/S/U            →  battle dimension ground/air/sea/subsurface
//   function     dash-delimited tail, mapped best-effort to a 2525C function ID
//                (unknown tails fall back to the bare dimension frame).
//
// The produced 15-char letter SIDC is "S<identity><dimension>P<function>-----"
// (coding scheme Warfighting, status Present). milsymbol renders the standard
// affiliation frame colours from the SIDC alone, so no per-symbol styling is
// needed. Icons are rasterised once per SIDC and cached as data URLs sized to
// ~32 px frame height for use inside the map's marker elements.

import ms from 'milsymbol';

/** CoT affiliation char → 2525 standard identity char. */
const IDENTITY = {
  f: 'F', // friend
  h: 'H', // hostile
  n: 'N', // neutral
  u: 'U', // unknown
  s: 'S', // suspect
  a: 'A', // assumed friend
  j: 'J', // joker
  k: 'K', // faker
  p: 'P', // pending
};

/** CoT dimension char → 2525 battle dimension char. */
const DIMENSION = {
  G: 'G', // ground
  A: 'A', // air
  S: 'S', // sea surface
  U: 'U', // subsurface
};

// Best-effort function-tail → 2525C function ID, matched longest-prefix-first
// against the dash-joined tail after "a-<aff>-<dim>-". Anything unmatched
// falls back to the bare battle-dimension frame ("------").
const FUNCTIONS = [
  ['U-C-I', 'UCI---'], // infantry
  ['U-C-R', 'UCR---'], // reconnaissance / cavalry
  ['U-C-F', 'UCF---'], // field artillery
  ['U-C-A', 'UCA---'], // armour
  ['U-C-E', 'UCE---'], // engineer
  ['U-C-D', 'UCD---'], // air defence
  ['U-C-V', 'UCV---'], // aviation
  ['U-C', 'UC----'], // combat unit
  ['U-S', 'US----'], // combat service support
  ['U-U', 'UU----'], // combat support
  ['U', 'U-----'], // unit, unspecified
  ['E-V', 'EV----'], // ground vehicle
  ['E-W', 'EW----'], // weapon
  ['E-S', 'ES----'], // sensor / special equipment
  ['E-X', 'EX----'], // other equipment
  ['E', 'E-----'], // equipment, unspecified
  ['I', 'I-----'], // installation
];

/**
 * Convert a CoT atom type (e.g. "a-f-G-U-C-I") into a 2525C letter SIDC.
 * Returns null for non-atom types (callers keep their non-2525 rendering).
 */
export function cotTypeToSidc(type) {
  if (typeof type !== 'string') return null;
  const parts = type.split('-');
  if (parts[0] !== 'a' || parts.length < 2) return null;
  const identity = IDENTITY[parts[1]?.toLowerCase()];
  if (!identity) return null;
  const dimension = DIMENSION[parts[2]?.toUpperCase()] ?? 'G';

  let func = '------';
  const tail = parts.slice(3).join('-').toUpperCase();
  if (tail) {
    for (const [prefix, id] of FUNCTIONS) {
      if (tail === prefix || tail.startsWith(`${prefix}-`)) {
        func = id;
        break;
      }
    }
  }
  return `S${identity}${dimension}P${func}-----`;
}

/** SIDC for a roster member (EUDs report as ground combat units). */
export function memberSidc(affiliation) {
  const identity = IDENTITY[String(affiliation ?? 'Friendly')[0].toLowerCase()] ?? 'F';
  return `S${identity}GPUC---------`;
}

// Rasterised symbol cache: SIDC (which encodes affiliation) → icon descriptor.
// size: 24 yields frames in the ~26-38 px range (≈32 px typical) while
// preserving 2525's relative frame proportions (rectangle vs diamond etc.).
const ICON_SIZE = 24;
const iconCache = new Map();

/**
 * Rasterise a SIDC to a data-URL icon, cached per SIDC.
 * Returns { url, width, height } in display pixels, or null if the symbol
 * could not be drawn (no canvas, malformed SIDC).
 */
export function sidcIcon(sidc) {
  if (!sidc) return null;
  const cached = iconCache.get(sidc);
  if (cached !== undefined) return cached;

  let icon = null;
  try {
    // Draw at 2x for crisp rendering on hidpi, display at native 1x size.
    const symbol = new ms.Symbol(sidc, { size: ICON_SIZE });
    const canvas = symbol.asCanvas(2);
    if (canvas && canvas.width > 0 && canvas.height > 0) {
      icon = {
        url: canvas.toDataURL(),
        width: Math.round(canvas.width / 2),
        height: Math.round(canvas.height / 2),
      };
    }
  } catch {
    icon = null;
  }
  iconCache.set(sidc, icon);
  return icon;
}
