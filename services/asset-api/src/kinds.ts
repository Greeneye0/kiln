// SPDX-License-Identifier: MIT
// The asset kinds the API serves, in one place. A kind says how its assets are named (the id), which builds it is
// published for, which formats and sizes it has and which other paths name the same asset. A new kind (block
// textures...) is one entry here plus its packs in the bucket (tools/gameart-cdn): no new route, no new
// service. The Worker reads nothing else to know what exists.

export interface KindAlias {
  /** a path under `/v1/<kind>/<build>/` */
  pattern: RegExp;
  /** the match group holding the id */
  idGroup: number;
  /** the format the alias serves (an extension of `formats`) */
  ext: string;
}

/** Where a kind's assets come from, when it is someone else's work under a licence that asks for its notice with every
 *  copy (the index and `/v1/<kind>` carry it). */
export interface KindCredit {
  source: string;
  url: string;
  licence: string;
  /** the licence's text in full, as the source ships it */
  notice: string;
}

export interface KindSpec {
  title: string;
  /** what one id looks like (an item's debug name, a creature template's name; for a `paths` kind a path such as
   *  `gpu/d/3_4`, which the id's pattern spells out segment by segment) */
  id: RegExp;
  /** ids are paths with `/` in them, laid out as the folder the client already reads (map-art: the launcher's own
   *  `map/` art), so a host's local root and the API's are interchangeable. Only the id pattern says which paths exist:
   *  every segment is spelled out there (no `.` or `..` segment, no empty one, no `%`: routes.ts refuses those first). */
  paths?: boolean;
  /** the one format an id has, where the id says it (map-art: `gpu/base` is .bin, `game/...` .json, the rest .webp): any
   *  other is a 404 that never reaches the bucket */
  formatOf?: (id: string) => string;
  /** what one build looks like (Keen's data build: the first part of the .kfc version string) */
  build: RegExp;
  /** extension -> content type */
  formats: Record<string, string>;
  /** sizes in px, the full size first: `<id>.<ext>` is the full size, `<id>@<size>.<ext>` a smaller variant; empty
   *  for a kind that is not pictures */
  sizes: number[];
  /** paths other clients already use for the same asset (the Kiln admin pages' `icons/<debug>_icon.webp`) */
  aliases?: KindAlias[];
  /** a manifest larger than this is refused (a bucket mistake must not take an isolate's memory) */
  maxManifestBytes: number;
  credits?: KindCredit[];
  /** what the kind never serves, in words (the index and `/v1/<kind>` say it) */
  never?: string;
}

/** Game ids: letters, digits and `_ . -`, no `..`, at most 160 characters (the item picker's own rule). */
const GAME_ID = /^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,159}$/;
/** Keen's data build (`1287369`). */
const DATA_BUILD = /^[0-9]{1,12}$/;

/** The admin map's art as the launcher makes it from the game (crates/kiln-manage/src/gameart/map.rs, its `map/`
 *  folder), path by path: the relief (`gpu/base.bin`, `gpu/d/<x>_<y>.webp` detail heights, `gpu/f/<x>_<y>.webp` Shroud
 *  zones), the tiles (`tiles/<zoom>/<x>_<y>.webp`), the marker icons (`i/g-<name>.webp`) and the markers with their texts
 *  (`game/markers.json`, `game/lang/<code>.json`). Never the fonts (`fonts/`: Keen's licensed fonts; the pages use their
 *  own) and never the finder's `data/` or its `i/{i,j,p,x}-*` icons (map-finder, map-finder-icons). The same pattern
 *  is tools/gameart-cdn's MAP_ART_PATH (test_map_art.py compares them). */
const MAP_ART_PATH = /^(?:gpu\/base|gpu\/[df]\/[0-9]{1,2}_[0-9]{1,2}|tiles\/[0-9]\/[0-9]{1,3}_[0-9]{1,3}|i\/g-(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,159}|game\/markers|game\/lang\/[a-z]{2,3}-[A-Za-z0-9]{2,4})$/;

/** The map-finder kinds are made from the Enshrouded Interactive Map's data (MIT): its notice goes with them. The same
 *  text as licenses/Enshrouded-Interactive-Map-LICENSE.txt (test/api.test.ts compares them). */
const INTERACTIVE_MAP: KindCredit = {
  source: "Enshrouded Interactive Map, by Nicolas Ferreira",
  url: "https://github.com/nicolasferreiraxn/Enshrouded-Interactive-Map",
  licence: "MIT",
  notice: `MIT License

Copyright (c) 2026 Nicolas Ferreira

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
`,
};

export const KINDS: Readonly<Record<string, KindSpec>> = {
  items: {
    title: "Item icons, by the item's debug name",
    id: GAME_ID,
    build: DATA_BUILD,
    formats: { webp: "image/webp" },
    sizes: [96, 48],
    // @kiln/admin-ui (launcher/src/admin/pick/icons.tsx) asks `<itemIconsRoot>icons/<debug>_icon.webp`
    aliases: [{ pattern: /^icons\/(.+)_icon\.webp$/, idGroup: 1, ext: "webp" }],
    maxManifestBytes: 8 << 20,
  },
  creatures: {
    title: "Creature portraits, by the creature template's name",
    id: GAME_ID,
    build: DATA_BUILD,
    formats: { webp: "image/webp" },
    sizes: [256, 128, 64],
    maxManifestBytes: 8 << 20,
  },
  names: {
    title: "The game's names in one language: items (by item number), knowledge, skills and creatures (by template name)",
    // the game's language codes (en-us, de-de, zh-tw...)
    id: /^[a-z]{2}-[a-z]{2}$/,
    build: DATA_BUILD,
    formats: { json: "application/json; charset=utf-8" },
    sizes: [],
    maxManifestBytes: 1 << 20,
  },
  "map-finder": {
    title: "Admin map 'Find & filter' data: creature spawns, gatherables, ore volumes, chest loot and packed positions (from the Enshrouded Interactive Map's data, MIT, Nicolas Ferreira)",
    id: /^[a-z][a-z0-9-]{0,31}$/,
    build: DATA_BUILD,
    formats: {
      json: "application/json; charset=utf-8",
      bin: "application/octet-stream",
    },
    sizes: [],
    maxManifestBytes: 1 << 20,
    credits: [INTERACTIVE_MAP],
  },
  "map-finder-icons": {
    title: "Admin map 'Find & filter' icons, by the icon name map-finder's find.json gives (e.g. p-chest-gold, i-copper-ore; from the Enshrouded Interactive Map's data, MIT, Nicolas Ferreira)",
    id: GAME_ID,
    build: DATA_BUILD,
    formats: { webp: "image/webp" },
    // one URL per picture: the admin map asks `<AdminHost.mapFinderIconsRoot><name>.webp` (launcher/src/admin/map/finder.ts)
    sizes: [],
    maxManifestBytes: 8 << 20,
    credits: [INTERACTIVE_MAP],
  },
  "map-art": {
    title: "The admin map's art made from the game, per game build, laid out as the launcher's own map art: relief (gpu/), tiles (tiles/), marker icons (i/g-*), markers and place names in every game language (game/)",
    id: MAP_ART_PATH,
    paths: true,
    // the same rule as tools/gameart-cdn's map_art_format
    formatOf: (id) => (id === "gpu/base" ? "bin" : id.startsWith("game/") ? "json" : "webp"),
    build: DATA_BUILD,
    formats: {
      webp: "image/webp",
      // gpu/base.bin: gzip of the base heights, which the page unpacks itself (never Content-Encoding)
      bin: "application/octet-stream",
      json: "application/json; charset=utf-8",
    },
    // one URL per file: the admin map asks `<AdminHost.mapArtRoot><path>` (launcher/src/admin/map/artSource.ts)
    sizes: [],
    maxManifestBytes: 1 << 20,
    never: "the game's fonts (the pages use their own) and the finder's data and icons (map-finder, map-finder-icons)",
  },
};

/** A kind's public description (the index and `/v1/<kind>`). */
export function describeKind(name: string, k: KindSpec) {
  return {
    kind: name,
    title: k.title,
    formats: Object.keys(k.formats),
    sizes: k.sizes,
    paths: {
      builds: `/v1/${name}`,
      manifest: `/v1/${name}/<build>/manifest.json`,
      asset: k.paths ? `/v1/${name}/<build>/<path>.<format>` : `/v1/${name}/<build>/<id>.<format>`,
      ...(k.sizes.length > 1 ? { variant: `/v1/${name}/<build>/<id>@<size>.<format>` } : {}),
      latest: `/v1/${name}/latest/...`,
    },
    ...(k.credits ? { credits: k.credits } : {}),
    ...(k.never ? { never: k.never } : {}),
  };
}
