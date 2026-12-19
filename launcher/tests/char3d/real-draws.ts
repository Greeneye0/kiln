// PC only, for tests/char3d-real.spec.ts: every creator preset's look -> its scene.model, from the launcher's own resolver
// (src/editor/kiln/look-parts.js) over a real character index. Game data stays on the PC: the index and the output are
// paths there, never in the repo. Run from the launcher folder:
//   bun tests/char3d/real-draws.ts <character-assets/index.json> <out draws.json>
import { readFileSync, writeFileSync } from "node:fs";
// @ts-ignore: browser modules
import { readIndex, resolveModel } from "../../src/editor/kiln/look-parts.js";
// @ts-ignore
import { lookCatalog, lookFromPreset } from "../../src/editor/kiln/looks.js";

const [indexPath, outPath] = process.argv.slice(2);
if (!indexPath || !outPath) throw new Error("usage: bun tests/char3d/real-draws.ts <index.json> <out.json>");
const raw = JSON.parse(readFileSync(indexPath, "utf8"));
const index = readIndex(raw);
const catalog = lookCatalog(null);
const out = [];
for (const c of catalog.creatorPresets) {
  // the look a creator preset makes (CharacterLook.FromPreset: the preset's own picks, new proportions on)
  const look = lookFromPreset(c.id, catalog);
  const model = resolveModel({ look }, index);
  out.push({ n: c.n, id: (c.id >>> 0).toString(16).padStart(8, "0"), gender: model?.gender, parts: model?.parts.length, fallbacks: model?.fallbacks, model });
}
writeFileSync(outPath, JSON.stringify(out));
console.log(`draws: ${out.length} presets, ${out.filter((d) => d.model).length} resolved, fallbacks ${out.reduce((s, d) => s + (d.fallbacks?.length ?? 0), 0)}`);
