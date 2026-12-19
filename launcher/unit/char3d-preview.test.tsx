// The look editor's 3D character in the launcher (dev33 char3d lane 5): when it may draw and what the stand-in says
// (src/editor/kiln/char3d/preview-state.js), the camera each tab picks (looks.js viewOf, as Appearance.jsx's pickTab
// asks it), the software-GL timing rule (glprobe.js slowBc), the character kind of the automatic Game art
// (components/GameArt.tsx artWork) and its row in Settings > Advanced > Game art. No game data.
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { renderToStaticMarkup } from "react-dom/server";
import type { AppInfo, AssetsStatus } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { ART_KINDS, ASSETS_KEY, artWork } from "../src/components/GameArt";
import en from "../src/i18n/en.json";
import type { SettingsCtx } from "../src/pages/settings/model";
import { SettingsViewProvider, type SettingsView } from "../src/pages/settings/parts";
import { ArtGroup } from "../src/pages/settings/sections/Advanced";
// @ts-ignore: browser module
import { FAIL_LINES, PREVIEW_LINES, failAction, failLine, modFallback, previewState } from "../src/editor/kiln/char3d/preview-state.js";
// @ts-ignore: browser module
import { settleTiming, slowBc } from "../src/editor/kiln/char3d/glprobe.js";
// @ts-ignore: browser module
import { viewOf } from "../src/editor/kiln/looks.js";

type Art = NonNullable<AssetsStatus["character"]>;
const ready: Art = { present: true, bytes: 275_000_000, source: "game", build: "1326332", gameBuild: "1326332", current: true, canExtract: true, task: null };
const missing: Art = { present: false, bytes: 0, canExtract: true, current: null, gameBuild: "1326332", task: null };
const noClient: Art = { present: false, bytes: 0, canExtract: false, task: null };
const outdated: Art = { ...ready, build: "1317040", current: false };
const base = { platform: "linux", gameActive: false, noWebgl: false, software: false, art: ready, task: null, failed: false };
const st = (over: Record<string, unknown>) => previewState({ ...base, ...over });

const has = (key: string) => key.split(".").reduce<unknown>((o, k) => (o as Record<string, unknown> | undefined)?.[k], en) !== undefined;

test("every state: whether the 3D view may draw, its sentence and its button", () => {
  expect(st({})).toEqual({ state: "ready", draw: true, line: null, action: null, progress: null });
  expect(st({ art: missing })).toMatchObject({ state: "missing", draw: false, action: "prepare" });
  expect(st({ art: missing, failed: true })).toMatchObject({ state: "failed", draw: false, action: "retry" });
  expect(st({ art: missing, task: { progress: 0.25 } })).toMatchObject({ state: "extracting", draw: false, action: "cancel", progress: 0.25 });
  // art already there keeps drawing while it is made again
  expect(st({ art: outdated, task: { progress: 2 } })).toMatchObject({ state: "updating", draw: true, action: "cancel", progress: 1 });
  // made again although current (Make it now over art that can't be read): said so, not "for the new game version"
  expect(st({ art: ready, task: { progress: 0.5 } })).toMatchObject({ state: "remaking", draw: true, action: "cancel", line: "editor.look.preview.remaking" });
  expect(st({ art: missing, task: { progress: null } })).toMatchObject({ state: "extracting", progress: null });
  expect(st({ art: outdated })).toMatchObject({ state: "outdated", draw: true, action: "update" });
  expect(st({ art: outdated, failed: true })).toMatchObject({ state: "outdated", draw: true, action: "retry" });
  expect(st({ art: noClient })).toMatchObject({ state: "no-client", draw: false, action: "games" });
  expect(st({ art: noClient, platform: "macos" })).toMatchObject({ state: "mac", draw: false, action: null });
  // outdated art with no client to make it again from: drawn, nothing to say
  expect(st({ art: { ...outdated, canExtract: false } })).toMatchObject({ state: "ready", draw: true });
  expect(st({ noWebgl: true })).toMatchObject({ state: "no-webgl", draw: false, action: null });
  expect(st({ noWebgl: true, software: true })).toMatchObject({ state: "software", draw: false, action: "render" });
  expect(st({ art: undefined })).toMatchObject({ state: "unknown", draw: false, line: null });
  // the status could not be read (not still loading): said, with a button that reads it again
  expect(st({ art: undefined, statusFailed: true })).toEqual({ state: "no-status", draw: false, line: "editor.look.preview.noStatus", action: "refresh", progress: null });
  expect(st({ statusFailed: true })).toMatchObject({ state: "ready" });
  expect(previewState({})).toMatchObject({ state: "unknown", draw: false });
});

test("the game running wins over everything (no WebGL context while a client game starts or runs), then no WebGL, then the art", () => {
  for (const over of [{}, { art: missing }, { noWebgl: true }, { art: missing, task: { progress: 0.5 } }, { art: noClient, platform: "macos" }])
    expect(st({ ...over, gameActive: true })).toMatchObject({ state: "game", draw: false, action: null });
  expect(st({ noWebgl: true, art: missing })).toMatchObject({ state: "no-webgl" });
});

test("every sentence and button label is in en.json", () => {
  for (const key of [...Object.values(PREVIEW_LINES), ...Object.values(FAIL_LINES)] as string[]) expect(has(key)).toBe(true);
  for (const a of ["prepare", "update", "retry", "cancel", "games", "render", "again", "refresh"]) expect(has(`editor.look.preview.actions.${a}`)).toBe(true);
  for (const k of ["modPart", "restoring"]) expect(has(`editor.look.preview.${k}`)).toBe(true);
  for (const k of ["characterFailed", "gameRunning"]) expect(has(`gameArt.${k}`)).toBe(true);
});

test("a failure of the view says why, by its code", () => {
  expect(failLine(Object.assign(new Error("x"), { code: "context-lost" }))).toBe("editor.look.preview.contextLost");
  expect(failLine(Object.assign(new Error("x"), { code: "no-webgl" }))).toBe("editor.look.preview.noWebgl");
  expect(failLine(Object.assign(new Error("x"), { code: "no-art" }))).toBe("editor.look.preview.missing");
  expect(failLine(Object.assign(new Error("x"), { code: "undrawable" }))).toBe("editor.look.preview.undrawable");
  expect(failLine(new Error("no code"))).toBe("editor.look.preview.loadFailed");
  expect(failLine(undefined)).toBe("editor.look.preview.loadFailed");
  // its button: the art's files unreadable -> make the art again (mounting again would read the same); else mount again
  expect(failAction(Object.assign(new Error("x"), { code: "no-art" }))).toBe("prepare");
  for (const code of ["context-lost", "no-webgl", "undrawable", "load", undefined]) expect(failAction(Object.assign(new Error("x"), { code }))).toBe("again");
  expect(failAction(undefined)).toBe("again");
});

test("a mod look the view can't draw is said: from the resolved look's fallbacks or the view's reports", () => {
  expect(modFallback(null, [])).toBe(false);
  expect(modFallback({ fallbacks: [{ what: "preset", why: "default" }] }, [])).toBe(false);
  expect(modFallback({ fallbacks: [{ what: "hair", why: "mod-undrawable", detail: "Long Braid" }] }, [])).toBe(true);
  expect(modFallback({ fallbacks: [] }, [{ slot: "hair", part: "mod model looks/x.glb", why: "refused", drawn: "model m:hair:2" }])).toBe(true);
  expect(modFallback({ fallbacks: [] }, [{ slot: "chest", part: "model m:chest:1", why: "its model is not in the character art", drawn: null }])).toBe(false);
});

test("the camera each tab picks: hair and beard (and their colours) the head, eyes and eyebrows the eyes, the rest the body", () => {
  // Appearance.jsx pickTab: setView(viewOf(next === 'body' ? 'preset' : next))
  const pick = (tab: string) => viewOf(tab === "body" ? "preset" : tab);
  const want: Record<string, string> = { hair: "head", hairColor: "head", beard: "head", beardColor: "head", eyes: "eyes", eyeBrows: "eyes" };
  // Appearance.jsx TABS (its own imports are the whole editor's: not loaded here)
  const tabs = ["body", "skin", "hair", "hairColor", "beard", "beardColor", "eyes", "eyeBrows", "voice", "shape", "parts", "mods"];
  expect(readFileSync(new URL("../src/editor/kiln/Appearance.jsx", import.meta.url), "utf8").match(/^ {2}\{ id: '(\w+)'/gm)?.map((l) => l.replace(/^ {2}\{ id: '|'$/g, ""))).toEqual(tabs);
  for (const tab of tabs) expect([tab, pick(tab)]).toEqual([tab, want[tab] ?? "body"]);
});

test("software GL: BC textures far slower than plain RGBA8 to sample (llvmpipe decodes every texel) pick the 8-bit pictures", () => {
  expect(slowBc(40, 3)).toBe(true);     // llvmpipe-like
  expect(slowBc(13, 1)).toBe(true);
  expect(slowBc(2, 1.5)).toBe(false);   // a GPU: both quick
  expect(slowBc(14, 6)).toBe(false);    // slow machine, but BC isn't the reason
  expect(slowBc(10, 0.1)).toBe(false);  // under the floor: never software for a fast draw
  expect(slowBc(null, 1)).toBe(false);
});

test("software GL: one slow reading (a hitch) on a real GPU is read again and never decides; llvmpipe stays slow every time", () => {
  const from = (list: ({ bcMs: number; rgbaMs: number } | null)[]) => { let i = 0; const f = () => list[i++] ?? null; return Object.assign(f, { calls: () => i }); };
  // a GPU: one quick reading, no more
  const gpu = from([{ bcMs: 0.6, rgbaMs: 0.5 }]);
  expect(settleTiming(gpu)).toEqual({ bcMs: 0.6, rgbaMs: 0.5 });
  expect(gpu.calls()).toBe(1);
  // a GPU whose first BC reading caught a hitch: read again, the quick one kept, not software
  const hitch = from([{ bcMs: 40, rgbaMs: 0.5 }, { bcMs: 0.7, rgbaMs: 0.6 }]);
  const h = settleTiming(hitch)!;
  expect(h).toEqual({ bcMs: 0.7, rgbaMs: 0.5 });
  expect(slowBc(h.bcMs, h.rgbaMs)).toBe(false);
  expect(hitch.calls()).toBe(2);
  // llvmpipe: slow at every reading (three in all), software
  const soft = from([{ bcMs: 44, rgbaMs: 1 }, { bcMs: 41, rgbaMs: 1.2 }, { bcMs: 47, rgbaMs: 0.9 }, { bcMs: 1, rgbaMs: 1 }]);
  const s3 = settleTiming(soft)!;
  expect(s3).toEqual({ bcMs: 41, rgbaMs: 0.9 });
  expect(slowBc(s3.bcMs, s3.rgbaMs)).toBe(true);
  expect(soft.calls()).toBe(3);
  // no reading (a GL error): no answer; a later reading failing keeps the first
  expect(settleTiming(from([null]))).toBeNull();
  expect(settleTiming(from([{ bcMs: 44, rgbaMs: 1 }, null]))).toEqual({ bcMs: 44, rgbaMs: 1 });
});

test("the automatic Game art makes the character art when it is missing or from another game build, after the editor's and the map's", () => {
  const status = (character?: Art): AssetsStatus => ({ root: "/d", editor: { present: true, bytes: 1, canExtract: true, current: true }, admin: { map: true, catalog: true, bytes: 1, canExtract: true, current: true }, character });
  expect(ART_KINDS).toEqual(["editor", "admin", "character"]);
  expect(artWork(status(missing), "character")).toBe("character|1326332|");
  expect(artWork(status(outdated), "character")).toBe("character|1326332|1317040");
  expect(artWork(status(ready), "character")).toBeNull();
  expect(artWork(status({ ...missing, task: "t1" }), "character")).toBeNull();
  expect(artWork(status(noClient), "character")).toBeNull();
  expect(artWork(status(undefined), "character")).toBeNull();
});

function renderArt(status: AssetsStatus, platform: AppInfo["platform"] = "linux"): string {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  qc.setQueryData(ASSETS_KEY, status);
  qc.setQueryData(qk.appInfo, { version: "0.2.0-dev", platform, mock: false } as AppInfo);
  const ctx = { info: { version: "0.2.0-dev", mock: false } as AppInfo, schema: null, values: {}, client: true, nexus: false, crucible: false, dist: "direct", tauri: true, festive: false } as unknown as SettingsCtx;
  const view: SettingsView = { ctx, hits: null, words: [], items: new Map(), jump: () => {} };
  return renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <SettingsViewProvider value={view}><ArtGroup /></SettingsViewProvider>
    </QueryClientProvider>,
  );
}

test("Settings > Advanced > Game art lists the 3D character's art: its state, build, counts, size and what could not be read", () => {
  const root = { root: "/d", editor: { present: true, bytes: 1 }, admin: { map: false, catalog: false, bytes: 0 } };
  const html = renderArt({ ...root, character: { ...ready, counts: { models: 1243, textures: 2617 }, problems: ["a", "b"] } });
  expect(html).toContain("3D character");
  expect(html).toContain("From your game, build 1326332");
  expect(html).toContain("1,243 models");
  expect(html).toContain("2,617 textures");
  expect(html).toContain("2 parts could not be read");
  expect(renderArt({ ...root, character: outdated })).toMatch(/3D character<\/span><span[^>]*>Updating</);
  expect(renderArt({ ...root, character: noClient })).toContain("No Enshrouded client found");
  // an older backend without the kind: no row
  expect(renderArt(root)).not.toContain("3D character");
});
