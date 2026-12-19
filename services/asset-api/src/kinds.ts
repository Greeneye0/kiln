// SPDX-License-Identifier: MIT
// The asset kinds the API serves, in one place. A kind says how its assets are named (the id), which builds it is
// published for, which formats and sizes it has and which other paths name the same asset. A new kind (map tiles,
// fonts, block textures...) is one entry here plus its packs in the bucket (tools/gameart-cdn): no new route, no new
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
  /** what one id looks like (an item's debug name, a creature template's name) */
  id: RegExp;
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
}

/** Game ids: letters, digits and `_ . -`, no `..`, at most 160 characters (the item picker's own rule). */
const GAME_ID = /^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,159}$/;
/** Keen's data build (`1287369`). */
const DATA_BUILD = /^[0-9]{1,12}$/;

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
      asset: `/v1/${name}/<build>/<id>.<format>`,
      ...(k.sizes.length > 1 ? { variant: `/v1/${name}/<build>/<id>@<size>.<format>` } : {}),
      latest: `/v1/${name}/latest/...`,
    },
    ...(k.credits ? { credits: k.credits } : {}),
  };
}
