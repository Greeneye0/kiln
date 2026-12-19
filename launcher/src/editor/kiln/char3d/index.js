// SPDX-License-Identifier: MIT
// The character view's entry: a LookViewport.jsx renderer whose three.js part (CharacterView.js, ~170 KB gzipped with
// three) loads on the first mount, so the launcher and the editor's other pages never download it.
//
//   registerCharacterView(options?) -> unregister()     the newest registered renderer wins (LookViewport.jsx)
//   characterViewRenderer(options?) -> {name, mount}     the renderer object itself
// options: CharacterView.js's (art, resolve, look, tintPacking, debug, centre, maxPixelRatio, maxPixels). The default art
// is the launcher's character Game art (kiln-asset protocol, `character/`, FORMAT.md of lane char3d-art), its index
// fetched here; the editor passes the one it loaded already: registerCharacterView({ art: artSource({ index: () =>
// lookData().index?.raw }) }) (look-parts.js, lane char3d-parts).
import { registerLookRenderer } from '../LookViewport.jsx';
import { ASSET_BASE } from '../../src/platform.js';

export const CHARACTER_VIEW = 'character-3d';

/** The character art's address: the editor art's with `editor/` swapped for `character/` (FORMAT.md section 1; lane
 *  char3d-parts look-parts.js lookBases does the same), so dev serves `/assets-local/character/`. */
export const ART_BASE = String(ASSET_BASE).replace(/editor\/?$/, 'character/');

/**
 * Where the character art is read from. `index`: a function giving the loaded index (lane char3d-parts' look-parts.js
 * `() => lookData().index?.raw`, so the index is fetched once for the editor), or a file name under `base` to fetch.
 * Every file the index names is relative to `base`, or to the look's own prefix (scene.model.urls.art) when it has one.
 */
export function artSource({ base = ART_BASE, index = 'index.json', fetchBytes } = {}) {
  const get = fetchBytes ?? (async (url) => {
    const r = await fetch(url);
    if (!r.ok) throw new Error(`character art: ${url} answered ${r.status}`);
    return r.arrayBuffer();
  });
  let idx = null;
  return {
    base,
    index() {
      if (typeof index === 'function') return index();
      idx ??= Promise.resolve(get(base + index)).then((b) => {
        try { return JSON.parse(new TextDecoder().decode(b)); } catch (e) { throw new Error(`character art: ${base + index} is not an index (${e.message})`); }
      });
      idx.catch(() => { idx = null; });  // a failed read is tried again by the next view
      return idx;
    },
    bytes: (path, at) => get((at ?? base) + path),
  };
}

/** The renderer object for registerLookRenderer. A failure to load three.js or to start WebGL2 brings the stand-in back
 *  (ctx.fail), with the reason in the console. */
export function characterViewRenderer(options = {}) {
  const opts = { ...options, art: options.art ?? artSource() };
  return {
    name: CHARACTER_VIEW,
    mount(host, scene, ctx) {
      if (typeof WebGL2RenderingContext === 'undefined') throw new Error("can't draw here: this window has no WebGL2");
      let inst = null, dead = false;
      const last = {};  // the latest call of each kind while three.js loads
      const call = (k, ...a) => {
        if (inst) inst[k]?.(...a);
        else last[k] = a;
      };
      import('./CharacterView.js').then((m) => {
        if (dead) return;
        try {
          inst = m.mountCharacterView(host, scene, ctx, opts);
          if (!last.update) last.update = [scene];
          for (const k of ['resize', 'active', 'update']) if (last[k]) inst[k](...last[k]);
        } catch (e) {
          inst = null;
          ctx.fail(e);
        }
      }, (e) => { if (!dead) ctx.fail(e); });
      return {
        update: (s) => call('update', s),
        resize: (w, h, dpr) => call('resize', w, h, dpr),
        active: (on) => call('active', on),
        dispose() { dead = true; const i = inst; inst = null; i?.dispose(); },
        /** The view's test and diagnostics hooks once it has loaded (CharacterView.js `debug`). */
        get debug() { return inst?.debug ?? null; },
      };
    },
  };
}

/** Registers the character view as the look editor's renderer. */
export const registerCharacterView = (options) => registerLookRenderer(characterViewRenderer(options));
