// kiln#352 (Greeneye0): a mod both in the loaded profile and in the game folder. The details say which copy loads only
// where that is true for the engine (the profile's copy for Kiln's own runners, the game-folder copy while the engine's
// own loader is there, the engine's choice for ShroudForge-style engines), and "Remove Library copy" says what stays and
// whether it then loads, and never takes the mod's settings: the game-folder copy keeps using them.
import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient } from "@tanstack/react-query";
import * as api from "../src/api/commands";
import type { FoundMod, LibraryEntry, LibraryVersion, ModKind, OwnLoader, Profile, ProfileMod } from "../src/api/commands";
import { emptyMods, KIND_SHORT } from "../src/api/kinds";
import { t } from "../src/i18n";
import { buildRows, displayRows, duplicateDetails, duplicateRemovalNote, names, nextCopyRule, type ModInputs, type ModRow } from "../src/shell/mods";
import { keepsSettings, removeMod, wholeMod } from "../src/shell/removeMod";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const ver = (id: string): LibraryVersion => ({
  version: "1.0.0", hash: hash(`${id}@1.0.0`), folder: `library/${id}/1.0.0`, imported: "2026-12-19T00:00:00Z",
  side: "client", clients: "none", size: 256, source: null, manifestId: null, manifest: null,
});
const lib = (kind: ModKind, id: string, name: string): LibraryEntry => ({ kind, id, name, versions: [ver(id)] });
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(`${id}@1.0.0`), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>, dropins: ModKind[] = []): Profile => ({
  format: 1, id: "p1", name: "Main", created: "2026-12-19T00:00:00Z", updated: "2026-12-19T00:00:00Z", generation: 1, notes: "",
  mods: { ...emptyMods(), ...mods }, dropins, dropinsEngines: true, dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({
  library: [], profile: profile({}), preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x,
});
/** found_scan's row for a game-folder copy of the profile's `id` ("inProfile"). */
const copy = (kind: ModKind, id: string, path: string): FoundMod => ({
  kind, name: "Map Plus", id, version: "1.0.0", path, state: "inProfile", reason: "This profile has this mod too.", profileMod: id,
});
const loader = (kind: ModKind, name: string, file: string): OwnLoader => ({ engine: kind, name, kinds: [kind], file });
/** The profile's row for Map Plus (`kind`), with its game-folder copies. */
function owner(kind: ModKind, x: { paths?: string[]; dropins?: ModKind[]; loaders?: OwnLoader[]; extra?: Partial<Record<ModKind, ProfileMod[]>>; on?: boolean } = {}) {
  const p = profile({ [kind]: [pm("map-plus", x.on ?? true)], ...x.extra }, x.dropins ?? []);
  const paths = x.paths ?? [`${kind === "kiln" ? "kiln/mods" : kind}/map-plus`];
  const rows = buildRows(inputs({ library: [lib(kind, "map-plus", "Map Plus")], profile: p, loaders: x.loaders, found: paths.map((f) => copy(kind, "map-plus", f)) }));
  const shown = displayRows(rows);
  expect(shown).toHaveLength(1);
  return { row: shown[0], profile: p };
}

afterEach(() => { (api.libraryRemove as unknown as { mockRestore?: () => void }).mockRestore?.(); });

test("who picks the copy: Kiln's runners take the profile's; an engine's own loader takes the game folder's; else the engine", () => {
  for (const kind of ["kiln", "native", "greeneye", "emf", "flame", "shroudtopia", "dllmod", "ember", "eml"] as ModKind[])
    expect(nextCopyRule(kind, [], profile({}))).toEqual({ by: "profile" });
  for (const kind of ["shroudforge", "set", "enshwick", "shroudlink"] as ModKind[])
    expect(nextCopyRule(kind, [], profile({}))).toEqual({ by: "engine" });
  expect(nextCopyRule(null, [], null)).toEqual({ by: "engine" });
  // Greeneye Loader in the game folder: it reads its folder, whatever the profile lists
  const ge = loader("greeneye", "Greeneye Loader", "winmm.dll");
  expect(nextCopyRule("greeneye", [ge], profile({}))).toEqual({ by: "loader", name: "Greeneye Loader", file: "winmm.dll" });
  // another engine's loader changes nothing for this one
  expect(nextCopyRule("emf", [ge], profile({}))).toEqual({ by: "profile" });
  // EML runs under ShroudForge when the profile has a ShroudForge mod on: ShroudForge picks
  expect(nextCopyRule("eml", [], profile({ shroudforge: [pm("sf-mod")] }))).toEqual({ by: "engine" });
  expect(nextCopyRule("eml", [], profile({ shroudforge: [pm("sf-mod", false)] }))).toEqual({ by: "profile" });
});

test("the details say the rule that holds: profile first, the own loader, or the engine; the live record wins", () => {
  const { row } = owner("kiln");
  expect(row.duplicateNext).toEqual({ by: "profile" });
  expect(duplicateDetails(row)?.status).toBe(t("shell.mods.profileWins"));
  expect(duplicateDetails({ ...row, on: false })?.status).toBe(t("shell.mods.profileInactive"));
  const ge = owner("greeneye", { loaders: [loader("greeneye", "Greeneye Loader", "winmm.dll")] }).row;
  expect(duplicateDetails(ge)?.status).toBe(t("shell.mods.ownLoaderRuns", { loader: "Greeneye Loader", file: "winmm.dll" }));
  expect(duplicateDetails(ge)?.status).not.toBe(t("shell.mods.profileWins"));
  const sf = owner("shroudforge").row;
  expect(duplicateDetails(sf)?.status).toBe(t("shell.mods.engineDecides"));
  // what the current run recorded is said as it is, whatever the rule
  expect(duplicateDetails({ ...ge, liveCopy: "profile" })?.status).toBe(t("shell.mods.liveProfile"));
  expect(duplicateDetails({ ...row, liveCopy: "dropin" })?.status).toBe(t("shell.mods.liveFolder"));
  // the words are real texts, not keys
  for (const key of ["ownLoaderRuns", "engineDecides", "removeCopyLoads", "removeCopyDropinsOff"])
    expect(t(`shell.mods.${key}`, { loader: "L", file: "f", kind: "Kiln" })).not.toContain("shell.mods.");
});

test("Remove Library copy says what stays, and whether it loads after", () => {
  // Kiln drop-ins on: kiln/mods/map-plus loads in its place
  const on = owner("kiln", { dropins: ["kiln"] });
  expect(duplicateRemovalNote(on.row, on.profile)).toEqual([
    t("shell.mods.removeCopyKeeps", { paths: "kiln/mods/map-plus", count: 1 }),
    t("shell.mods.removeCopyLoads"),
  ]);
  expect(duplicateRemovalNote(on.row, on.profile)[0]).toContain("kiln/mods/map-plus");
  // drop-ins off: it does not, and the dialog says which switch
  const off = owner("kiln");
  expect(duplicateRemovalNote(off.row, off.profile)).toEqual([
    t("shell.mods.removeCopyKeeps", { paths: "kiln/mods/map-plus", count: 1 }),
    t("shell.mods.removeCopyDropinsOff", { kind: KIND_SHORT.kiln }),
  ]);
  // the engine's own loader reads its folder: it loads
  const ge = owner("greeneye", { loaders: [loader("greeneye", "Greeneye Loader", "winmm.dll")] });
  expect(duplicateRemovalNote(ge.row, ge.profile).at(-1)).toBe(t("shell.mods.removeCopyLoads"));
  // two copies: which one would load is not said
  const two = owner("kiln", { paths: ["kiln/mods/map-plus", "kiln/mods/map-plus-old"], dropins: ["kiln"] });
  const lines = duplicateRemovalNote(two.row, two.profile);
  expect(lines).toHaveLength(1);
  expect(lines[0]).toContain("kiln/mods/map-plus-old");
  expect(lines[0]).toBe(t("shell.mods.removeCopyKeeps", { paths: names(["kiln/mods/map-plus", "kiln/mods/map-plus-old"]), count: 2 }));
  // a ShroudForge mod: the engine decides, so nothing is promised
  const sf = owner("shroudforge", { dropins: ["shroudforge"] });
  expect(duplicateRemovalNote(sf.row, sf.profile)).toHaveLength(1);
  // a row without game-folder copies has no note
  expect(duplicateRemovalNote({ ...on.row, duplicates: undefined } as ModRow, on.profile)).toEqual([]);
});

test("Remove Library copy never takes the mod's settings: the game-folder copy still uses them", async () => {
  const { row } = owner("kiln", { dropins: ["kiln"] });
  const target = { row, version: row.entry!.version, companion: null, copyOnly: true };
  // the only Library version goes, so it is the whole mod as far as the Library knows
  expect(wholeMod(target)).toBe(true);
  expect(keepsSettings(target)).toBe(true);
  expect(keepsSettings({ ...target, copyOnly: undefined })).toBe(false);
  expect(keepsSettings(null)).toBe(false);
  const calls: boolean[] = [];
  spyOn(api, "libraryRemove").mockImplementation(async (_ref, _force, _shown, settings = false) => { calls.push(settings); return null; });
  const qc = new QueryClient();
  // even with "Remove its settings too" ticked (the dialog hides it for this target)
  await removeMod(qc, target, undefined, async () => true, true);
  expect(calls).toEqual([false]);
  // the ordinary Remove still takes them when asked
  calls.length = 0;
  await removeMod(qc, { ...target, copyOnly: undefined }, undefined, async () => true, true);
  expect(calls).toEqual([true]);
  qc.clear();
});
