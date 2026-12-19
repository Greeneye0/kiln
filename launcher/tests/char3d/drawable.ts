// SPDX-License-Identifier: MIT
// A SYNTHETIC character art the look editor can draw end to end (tests/char3d-editor.spec.ts): lane char3d-parts'
// synthetic index (unit/char-index-fixture.ts: the creator's presets, hairstyles, beards and colours by Kiln's own ids,
// made-up body parts and starter clothes) with every model drawn by one of lane char3d-renderer's cube-man models
// (unit/fixtures/char3d/cubeman.ts: geometry, materials, textures, skeleton, poses, the creator's three cameras). Odd
// hairstyles draw the cube-man's hair, even ones its second hair, so a pick changes what is drawn. Every colour gradient
// is the cube-man's hair gradient (a PNG; the view decodes the bytes, whatever the name). No game data.
import { makeCubeman } from "../../unit/fixtures/char3d/cubeman";
import { syntheticIndex } from "../../unit/char-index-fixture";

/** The cube-man model that draws a synthetic model key. */
export function cubeFor(key: string): string {
  if (key.startsWith("m:hair:")) return Number(key.split(":")[2]) % 2 ? "hair" : "hair2";
  if (key.startsWith("m:beard")) return "beard";
  if (key.startsWith("m:head")) return "head";
  if (key === "m:starter:hood") return "hair2";
  if (/arm|hand/.test(key)) return "arm";
  if (/leg|feet|crotch/.test(key)) return "legs";
  return "chest";
}

export type DrawableArt = { index: Record<string, any>; files: Map<string, Uint8Array>; gradient: Uint8Array };

export function drawableArt({ bc = false, legTints = null as number[][] | null } = {}): DrawableArt {
  const cm = makeCubeman({ bc });
  const cube = cm.index as Record<string, any>;
  const index = syntheticIndex() as Record<string, any>;
  for (const key of Object.keys(index.models)) index.models[key] = { ...cube.models[cubeFor(key)], name: key };
  Object.assign(index, { materials: cube.materials, textures: cube.textures, skeletons: cube.skeletons, poses: cube.poses, views: cube.views });
  if (legTints) for (const it of Object.values(index.items) as Record<string, unknown>[]) if (it.name === "Armor_T0_Starter_Legs") it.tints = legTints;
  const files = new Map(cm.files);
  files.set("index.json", new TextEncoder().encode(JSON.stringify(index)));
  return { index, files, gradient: cm.files.get("grad/c-hair.png")! };
}

/** The file of the art at `path` (relative to `character/`): bytes and type, or null (FORMAT.md: a missing file is 404). */
export function artFile(art: DrawableArt, path: string): { body: Buffer; type: string } | null {
  const f = path.startsWith("grad/") ? art.gradient : art.files.get(path);
  if (!f) return null;
  return { body: Buffer.from(f), type: path.endsWith(".json") ? "application/json" : /\.(png|webp)$/.test(path) ? "image/png" : "application/octet-stream" };
}
