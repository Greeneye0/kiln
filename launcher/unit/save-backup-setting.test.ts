// Settings > Game & Kiln > Games > "Back up saves before Play when mods change" (0.2.0-dev.33.2, AFKpioneer on Nexus 301:
// his own backup tool, no extra writing). On by default; off: every start of the launcher passes `skipBackup` (launch step
// 3 of docs/kiln/launcher/contracts.md), whatever the mode, in the prepare and in its confirm. Manual backups stay as they
// are. The setting is stored as `backUpSaves` (src-tauri/src/commands/app.rs) and every locale has its three texts.
import { beforeEach, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import type { AppInfo, LaunchMode, LaunchRequest, LaunchResult, LauncherSettings, Preflight } from "../src/api/commands";
import { mockInvoke } from "../src/api/mock";
import type { SettingsCtx } from "../src/pages/settings/model";
import { buildIndex } from "../src/pages/settings/searchIndex";
import { launchWithPreflight, useStartWarnings, withSaveBackup, type StartIo } from "../src/shell/sfiWarnings";

// the mock keeps its stopped starts in the browser's storage
const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};

const ctx = { info: { version: "0.2.0-dev" } as AppInfo, schema: null, values: {}, client: true, nexus: false, crucible: false, dist: "direct", tauri: false, festive: false } as unknown as SettingsCtx;
const MODES: LaunchMode[] = ["profile", "vanilla", "no-mods", "once"];
const result = (gameId: string, mode: LaunchMode = "profile"): LaunchResult => ({ gameId, mode, nonce: null, backup: null, uri: "", started: "" });

beforeEach(() => useStartWarnings.setState({ asks: [], hosts: 0 }));

test("the switch maps to skipBackup: off asks for no copy, on leaves the request as the caller made it", () => {
  for (const mode of MODES) {
    const req: LaunchRequest = { mode, profileId: mode === "once" ? "p1" : null };
    const off = withSaveBackup(req, false);
    expect(off).toEqual({ ...req, skipBackup: true });
    // a copy: the caller's request is not changed
    expect(req.skipBackup).toBeUndefined();
    expect(withSaveBackup(req, true)).toBe(req);
    expect(withSaveBackup(req, true).skipBackup).toBeUndefined();
  }
  // a caller's own skipBackup is never taken back by the switch
  const own: LaunchRequest = { mode: "profile", skipBackup: true };
  expect(withSaveBackup(own, true)).toBe(own);
  expect(withSaveBackup(own, false).skipBackup).toBe(true);
});

/** A fake backend that writes down each request launch_play and launch_confirm got. */
function backend(backUpSaves: StartIo["backUpSaves"], preflight?: Preflight) {
  const seen: { call: string; skipBackup: boolean | undefined }[] = [];
  const io: StartIo = {
    backUpSaves,
    play: async (g, r) => {
      seen.push({ call: "play", skipBackup: r.skipBackup });
      if (preflight) throw { code: "consent_required", message: "warnings", detail: { preflight } };
      return result(g, r.mode);
    },
    confirm: async (g, _token, r) => { seen.push({ call: "confirm", skipBackup: r.skipBackup }); return result(g, r.mode); },
    cancel: async () => true,
  };
  return { io, seen };
}
const noAsk = async () => true;
const noBuild = async () => true;

test("switch off: every mode's start passes skipBackup to launch_play", async () => {
  for (const mode of MODES) {
    const b = backend(async () => false);
    const req: LaunchRequest = { mode, profileId: mode === "once" ? "p1" : null };
    await launchWithPreflight("a", req, noAsk, b.io, noBuild);
    expect(b.seen, mode).toEqual([{ call: "play", skipBackup: true }]);
    expect(req.skipBackup, "the caller's request is not changed").toBeUndefined();
  }
});

test("switch off: the confirm of a start with warnings carries the same skipBackup as its prepare", async () => {
  const pf: Preflight = { gameId: "a", request: { mode: "profile" }, token: "t1", expires: "", warnings: [], warningsSha256: "0", reinspectsEveryPlay: false };
  const b = backend(async () => false, pf);
  await launchWithPreflight("a", { mode: "profile" }, noAsk, b.io, noBuild);
  expect(b.seen).toEqual([{ call: "play", skipBackup: true }, { call: "confirm", skipBackup: true }]);
});

test("switch on, none given, or unreadable: no skipBackup, the copy Play has always made", async () => {
  for (const backUp of [async () => true, undefined, async (): Promise<boolean> => { throw new Error("settings unreadable"); }]) {
    const b = backend(backUp);
    await launchWithPreflight("a", { mode: "vanilla" }, noAsk, b.io, noBuild);
    expect(b.seen).toEqual([{ call: "play", skipBackup: undefined }]);
  }
  const on = backend(async () => true);
  await launchWithPreflight("a", { mode: "profile", skipBackup: true }, noAsk, on.io, noBuild);
  expect(on.seen).toEqual([{ call: "play", skipBackup: true }]);
});

test("the settings the page reads: on by default, a save keeps it off and on again, the number of copies is its own", async () => {
  const cur = await mockInvoke<LauncherSettings>("app_settings_get", {});
  expect(cur.backUpSaves).toBe(true);
  const set = (backUpSaves: boolean) => mockInvoke<LauncherSettings>("app_settings_set", { settings: { ...cur, backUpSaves } });
  expect((await set(false)).backUpSaves).toBe(false);
  expect((await mockInvoke<LauncherSettings>("app_settings_get", {})).backUpSaves).toBe(false);
  expect((await mockInvoke<LauncherSettings>("app_settings_get", {})).savesKeep).toBe(10);
  expect((await set(true)).backUpSaves).toBe(true);
});

test("end to end in the mock backend: with the switch off a start copies no saves, on it copies, a manual backup is never skipped", async () => {
  const { mockStopGame } = await import("../src/api/mock");
  const count = async () => (await mockInvoke<unknown[]>("saves_backups", { gameId: "client-steam" })).length;
  const cur = await mockInvoke<LauncherSettings>("app_settings_get", {});
  const play = async (backUpSaves: boolean) => {
    await mockInvoke("app_settings_set", { settings: { ...cur, backUpSaves } });
    // the start as the page makes it: launchWithPreflight reads the setting through the real commands
    const r = await launchWithPreflight("client-steam", { mode: "vanilla" }, async () => true, undefined, async () => true, async () => true);
    mockStopGame("client-steam");
    await mockInvoke("launch_end", { gameId: "client-steam" }).catch(() => null);
    return r;
  };
  const before = await count();
  expect((await play(false)).backup).toBeNull();
  expect(await count()).toBe(before);
  const on = await play(true);
  expect(on.backup).toMatchObject({ reason: "launch", withoutMods: "vanilla" });
  expect(await count()).toBe(before + 1);
  // the Saves page's own backup is not Play's: the switch does not touch it
  await mockInvoke("app_settings_set", { settings: { ...cur, backUpSaves: false } });
  expect(await mockInvoke("saves_backup", { gameId: "client-steam", note: "mine" })).toMatchObject({ reason: "manual" });
  expect(await count()).toBe(before + 2);
});

test("the row is in Game & Kiln's games group, before the number of copies, and found by its words", () => {
  const items = buildIndex(ctx);
  const row = items.find((i) => i.id === "backUpSaves");
  expect(row).toMatchObject({ section: "game", group: "games", label: "Back up saves before Play when mods change",
    hint: "Off: Play makes no copy of your saves." });
  expect(row!.more).toContain("keep a backup of your own");
  expect(row!.words).toEqual(expect.arrayContaining(["backup", "saves", "skipBackup"]));
  const games = items.filter((i) => i.group === "games").map((i) => i.id);
  expect(games.indexOf("backUpSaves")).toBeGreaterThan(games.indexOf("defaultGame"));
  expect(games.indexOf("backUpSaves")).toBe(games.indexOf("savesKeep") - 1);
});

test("Game & Kiln draws it as a switch that is on unless the setting says false", () => {
  const src = readFileSync(join(import.meta.dirname, "..", "src", "pages", "settings", "sections", "GameKiln.tsx"), "utf8");
  expect(src).toContain(`"defaultGame", "backUpSaves", "savesKeep"`);
  expect(src).toMatch(/<SettingRow id="backUpSaves"[\s\S]*?<Toggle id="st-back-up-saves" checked=\{v\.backUpSaves !== false\} onChange=\{\(on\) => set\(\{ backUpSaves: on \}\)\}/);
});

test("the three texts are in every launcher locale", () => {
  const dir = join(import.meta.dirname, "..", "src", "i18n");
  const files = readdirSync(dir).filter((f) => f.endsWith(".json"));
  expect(files.sort()).toEqual(["de.json", "en.json", "es.json", "fr.json", "it.json", "ja.json", "ko.json", "pl.json", "pt-BR.json", "ru.json", "zh-CN.json"]);
  for (const f of files) {
    const s = (JSON.parse(readFileSync(join(dir, f), "utf8")) as { settings: { launcher: Record<string, string>; rows: Record<string, string> } }).settings;
    for (const text of [s.launcher.backUpSaves, s.rows.backUpSaves, s.rows.backUpSavesMore]) {
      expect(typeof text, f).toBe("string");
      expect(text.trim().length, f).toBeGreaterThan(5);
    }
    if (f !== "en.json") {
      const en = (JSON.parse(readFileSync(join(dir, "en.json"), "utf8")) as { settings: { launcher: Record<string, string>; rows: Record<string, string> } }).settings;
      expect(s.launcher.backUpSaves, f).not.toBe(en.launcher.backUpSaves);
      expect(s.rows.backUpSaves, f).not.toBe(en.rows.backUpSaves);
      expect(s.rows.backUpSavesMore, f).not.toBe(en.rows.backUpSavesMore);
    }
  }
});
