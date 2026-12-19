// kiln#317 follow-up (Greeneye, 33.12): a Kiln settings companion found in the game folder (FoundMod.settingsFor)
// folds into its gameplay mod's row, as a Library pair does, only when the pair is unambiguous: exactly one gameplay
// mod for `<engine>/<id>` (in the game folder or the loaded profile) and exactly one settings companion for it. Found
// rows stay read-only (the Game folder mark, no switch, nothing imported or written into the profile); a companion
// alone keeps its own row and note; nothing is paired by name; Kiln-managed pairs and found duplicates keep their
// precedence.
import { expect, test } from "bun:test";
import type { FoundMod, LibraryEntry, LibraryVersion, ModKind, Profile, ProfileMod } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { t } from "../src/i18n";
import { buildRows, bulkPlan, companionIssueNote, countLine, displayRows, duplicateDetails, filterRows, foundNote, restoreOptOuts, restorePlan, type ModInputs, type ModRow } from "../src/shell/mods";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const ver = (id: string, extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version: "1.0.0", hash: hash(`${id}@1.0.0`), folder: `library/${id}/1.0.0`, imported: "2026-12-17T00:00:00Z",
  side: "client", clients: "none", size: 256, source: null, manifestId: null, manifest: null, ...extra,
});
const lib = (kind: ModKind, id: string, name: string, extra: Partial<LibraryVersion> = {}): LibraryEntry => ({ kind, id, name, versions: [ver(id, extra)] });
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(`${id}@1.0.0`), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p1", name: "Main", created: "2026-12-17T00:00:00Z", updated: "2026-12-17T00:00:00Z", generation: 1, notes: "",
  mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({
  library: [], profile: profile({}), preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x,
});

const LOADS = "Kiln's plugin reads this folder.";
/** Greeneye's Air Time, as its zip puts it in the game folder. */
const airTime = (path = "greeneye/air-time", extra: Partial<FoundMod> = {}): FoundMod => ({
  kind: "greeneye", name: "Air Time", id: "air-time", version: "1.2.0", path, state: "loads", via: "kiln", reason: LOADS, ...extra,
});
/** Its Kiln settings companion ("Air Time Settings"), declaring `settingsFor: greeneye/air-time`. */
const airTimeSettings = (path = "kiln/mods/air-time-settings", extra: Partial<FoundMod> = {}): FoundMod => ({
  kind: "kiln", name: "Air Time Settings", id: "air-time-settings", version: "1.0.0", path, state: "loads", via: "kiln", reason: LOADS,
  settingsFor: { engine: "greeneye", id: "air-time" }, ...extra,
});
const byKey = (rows: readonly ModRow[], key: string) => {
  const r = rows.find((x) => x.key === key);
  if (!r) throw new Error(`no row ${key}: ${rows.map((x) => x.key).join(", ")}`);
  return r;
};
const keys = (rows: readonly ModRow[]) => rows.map((r) => r.key);

test("Air Time + Air Time Settings in the game folder: one row, the companion inside it, both still game-folder rows", () => {
  const rows = buildRows(inputs({ found: [airTime(), airTimeSettings()] }));
  const shown = displayRows(rows);
  expect(keys(shown)).toEqual(["found:greeneye/air-time"]);
  const game = byKey(rows, "found:greeneye/air-time");
  const comp = byKey(rows, "found:kiln/mods/air-time-settings");
  expect(game.pairedCompanion).toBe(comp);
  expect(comp.pairedInto).toBe(game.key);
  // read-only and unmanaged: still the game folder's rows (the Game folder mark, no switch), nothing in the profile
  expect(game.found?.path).toBe("greeneye/air-time");
  expect(comp.found?.path).toBe("kiln/mods/air-time-settings");
  expect([game.on, game.entry, game.lib, comp.on, comp.entry, comp.lib]).toEqual([false, null, null, false, null, null]);
  expect(game.companionOptedOut).toBe(false);
  expect(game.note).toEqual(foundNote(airTime()));
  // both load: the row's own note says it once
  expect(companionIssueNote(game, comp)).toBeNull();
  // the count counts the pair once; a search for the companion finds the row
  expect(countLine(rows).on).toBe(1);
  expect(keys(filterRows(shown, "settings", ""))).toEqual(["found:greeneye/air-time"]);
});

test("a found companion that does not load says so on its gameplay row", () => {
  const off = airTimeSettings(undefined, { state: "off", via: undefined, reason: "Kiln drop-ins are off in this profile.", fix: "dropins" });
  const rows = buildRows(inputs({ found: [airTime(), off] }));
  const game = byKey(rows, "found:greeneye/air-time");
  const note = companionIssueNote(game, game.pairedCompanion!);
  expect(note).toEqual({ text: t("companions.pairedNote", { note: t("shell.mods.foundOff") }), tone: "warn", title: off.reason, link: undefined });
});

test("two Air Time copies (ambiguous): no pair, every copy and the companion stay their own rows", () => {
  const rows = buildRows(inputs({ found: [airTime(), airTime("mods/air-time"), airTimeSettings()] }));
  const shown = displayRows(rows);
  expect(shown.filter((r) => r.id === "air-time")).toHaveLength(2);
  expect(keys(shown)).toContain("found:kiln/mods/air-time-settings");
  expect(rows.some((r) => r.pairedCompanion || r.pairedInto)).toBe(false);
  // two companion copies for one Air Time: ambiguous too
  const twice = buildRows(inputs({ found: [airTime(), airTimeSettings(), airTimeSettings("kiln/mods/air-time-settings-copy")] }));
  expect(displayRows(twice)).toHaveLength(3);
  expect(twice.some((r) => r.pairedCompanion || r.pairedInto)).toBe(false);
});

test("a companion alone stays its own row with its game-folder note; a gameplay mod alone is a normal row", () => {
  const alone = buildRows(inputs({ found: [airTimeSettings()] }));
  expect(keys(displayRows(alone))).toEqual(["found:kiln/mods/air-time-settings"]);
  const comp = alone[0];
  expect(comp.pairedInto).toBeUndefined();
  expect(comp.note).toEqual(foundNote(airTimeSettings()));
  expect(comp.name).toBe("Air Time Settings");
  expect(comp.settingsFor).toBeUndefined();
  const game = buildRows(inputs({ found: [airTime()] }));
  expect(keys(displayRows(game))).toEqual(["found:greeneye/air-time"]);
  expect(game[0].pairedCompanion).toBeUndefined();
});

test("never paired by name: a look-alike Kiln mod without settingsFor, or one naming another id, stays its own row", () => {
  const lookAlike = airTimeSettings(undefined, { settingsFor: undefined });
  const other = airTimeSettings("kiln/mods/continue-settings", { id: "continue-settings", name: "Air Time Settings 2", settingsFor: { engine: "greeneye", id: "continue" } });
  const rows = buildRows(inputs({ found: [airTime(), lookAlike, other] }));
  expect(displayRows(rows)).toHaveLength(3);
  expect(rows.some((r) => r.pairedCompanion || r.pairedInto)).toBe(false);
  // the declared engine must match too: a Kiln mod named air-time is not Greeneye's
  const kilnAirTime: FoundMod = { ...airTime("kiln/mods/air-time"), kind: "kiln" };
  const wrongEngine = buildRows(inputs({ found: [kilnAirTime, airTimeSettings()] }));
  expect(wrongEngine.some((r) => r.pairedCompanion || r.pairedInto)).toBe(false);
});

test("a found companion pairs with the profile's gameplay entry; switching that row writes nothing for the game-folder copy", () => {
  const p = profile({ greeneye: [pm("air-time")] });
  const rows = buildRows(inputs({ library: [lib("greeneye", "air-time", "Air Time")], profile: p, found: [airTimeSettings()] }));
  const shown = displayRows(rows);
  expect(keys(shown)).toEqual(["greeneye/air-time"]);
  const game = byKey(rows, "greeneye/air-time");
  const comp = game.pairedCompanion!;
  expect(comp.key).toBe("found:kiln/mods/air-time-settings");
  expect(comp.found).not.toBeNull();
  expect(game.companionOptedOut).toBe(false);
  // the companion's own state stays visible on the row: it is in the game folder
  expect(companionIssueNote(game, comp)?.text).toBe(t("companions.pairedNote", { note: t("shell.mods.foundLoads") }));
  // switching the gameplay mod off or on changes its own entry only: no opt-out or entry for the found copy
  const off = bulkPlan([game], false, p);
  expect(off.change.map((c) => `${c.kind}/${c.after.id}:${c.after.enabled}`)).toEqual(["greeneye/air-time:false"]);
  expect(off.optOuts ?? []).toEqual([]);
  const onRows = buildRows(inputs({ library: [lib("greeneye", "air-time", "Air Time")], profile: profile({ greeneye: [pm("air-time", false)] }), found: [airTimeSettings()] }));
  const on = bulkPlan([byKey(onRows, "greeneye/air-time")], true, profile({ greeneye: [pm("air-time", false)] }));
  expect(on.change.map((c) => `${c.kind}/${c.after.id}:${c.after.enabled}`)).toEqual(["greeneye/air-time:true"]);
  expect(on.optOuts ?? []).toEqual([]);
  // a Library entry the profile does not list is no gameplay candidate: the companion stays its own row
  const libraryOnly = buildRows(inputs({ library: [lib("greeneye", "air-time", "Air Time")], found: [airTimeSettings()] }));
  expect(displayRows(libraryOnly)).toHaveLength(2);
});

test("restoring a mod set never writes an opt-out key for a found companion; a Library companion's opt-out still follows the set", () => {
  // the profile's Air Time (off now) with its settings found in the game folder; the set had Air Time on
  const p = profile({ greeneye: [pm("air-time", false)] });
  const rows = buildRows(inputs({ library: [lib("greeneye", "air-time", "Air Time")], profile: p, found: [airTimeSettings()] }));
  const game = byKey(rows, "greeneye/air-time");
  expect(game.pairedCompanion?.found).toBeTruthy();
  const set = { on: ["greeneye/air-time"] };
  expect(restorePlan(p, { ...set, at: "2026-12-17T00:00:00Z", action: "off" }).change.map((c) => `${c.kind}/${c.after.id}:${c.after.enabled}`))
    .toEqual(["greeneye/air-time:true"]);
  const outs = restoreOptOuts(displayRows(rows), p, set);
  expect(outs).toEqual([]);
  expect(outs.some((o) => o.key.startsWith("found:"))).toBe(false);

  // the same restore with the companion in the Library (listed, off; the set had it off): it is opted out, by its key
  const library = [
    lib("greeneye", "air-time", "Air Time"),
    lib("kiln", "air-time-settings", "Air Time Settings", { settingsFor: { engine: "greeneye", id: "air-time" } }),
  ];
  const lp = profile({ greeneye: [pm("air-time", false)], kiln: [pm("air-time-settings", false)] });
  const lrows = buildRows(inputs({ library, profile: lp }));
  expect(byKey(lrows, "greeneye/air-time").pairedCompanion?.key).toBe("kiln/air-time-settings");
  expect(restoreOptOuts(displayRows(lrows), lp, set)).toEqual([{ key: "kiln/air-time-settings", before: false, after: true }]);
});

test("Kiln-managed pair + found duplicate: the Library pair and the profile's precedence stay as they were", () => {
  const library = [
    lib("greeneye", "air-time", "Air Time"),
    lib("kiln", "air-time-settings", "Air Time Settings", { settingsFor: { engine: "greeneye", id: "air-time" } }),
  ];
  const p = profile({ greeneye: [pm("air-time")], kiln: [pm("air-time-settings")] });
  const managed = buildRows(inputs({ library, profile: p }));
  const managedGame = byKey(managed, "greeneye/air-time");
  expect(managedGame.pairedCompanion?.key).toBe("kiln/air-time-settings");

  // the same mods copied into the game folder too: found copies of listed mods ("inProfile") are never candidates
  const dupGame = airTime(undefined, { state: "inProfile", via: undefined, reason: "This profile has this mod too. The profile's copy loads.", profileMod: "air-time" });
  const dupComp = airTimeSettings(undefined, { state: "inProfile", via: undefined, reason: "This profile has this mod too. The profile's copy loads.", profileMod: "air-time-settings" });
  const rows = buildRows(inputs({ library, profile: p, found: [dupGame, dupComp] }));
  const game = byKey(rows, "greeneye/air-time");
  expect(game.pairedCompanion?.key).toBe("kiln/air-time-settings");
  expect(byKey(rows, "kiln/air-time-settings").pairedInto).toBe("greeneye/air-time");
  for (const key of ["found:greeneye/air-time", "found:kiln/mods/air-time-settings"]) {
    const r = byKey(rows, key);
    expect([r.pairedCompanion, r.pairedInto]).toEqual([undefined, undefined]);
    expect(r.note?.text).toBe(t("shell.mods.foundInProfile"));
  }
  expect(keys(displayRows(rows))).toEqual(["greeneye/air-time"]);
  const [owner] = displayRows(rows);
  expect(owner.duplicates).toEqual([dupGame]);
  expect(duplicateDetails(owner)?.removable).toBe(true);
  expect(duplicateDetails({ ...owner, on: false })?.status).toBe(t("shell.mods.profileInactive"));
  expect(duplicateDetails({ ...owner, lib: null })?.removable).toBe(false);
  const conflict = { ...library[0], versions: [ver("air-time"), ver("other")] };
  expect(duplicateDetails({ ...owner, lib: conflict })?.removable).toBe(false);
  expect(owner.pairedCompanion?.duplicates).toEqual([dupComp]);
  const stamp = { pid: 42, written: "2026-12-19T10:00:00Z", bootId: "current" };
  const launch = { stale: false, boot: stamp, native: null, mods: { ...stamp, mods: [
    { id: "air-time-settings", version: "1.0.0", source: "profile", state: "loaded" },
    { id: "air-time-settings", version: "1.0.0", source: "dropin", state: "skipped" },
  ] } } as ModInputs["launch"];
  const live = (stale: boolean) => displayRows(buildRows(inputs({ library, profile: p, found: [dupGame, dupComp],
    launch: { ...launch!, stale } })))[0].pairedCompanion?.liveCopy;
  expect(live(false)).toBe("profile");
  expect(live(true)).toBeUndefined();
  expect(displayRows(rows.filter((r) => r.found))).toHaveLength(2);
  const second = { ...dupGame, path: "greeneye/another" };
  const copies = buildRows(inputs({ library, profile: p, found: [dupGame, second] }));
  expect(displayRows(copies)).toHaveLength(1);
  expect(displayRows(copies)[0].duplicates).toEqual([dupGame, second]);
  const unmatched = buildRows(inputs({ library, profile: p, found: [{ ...dupGame, profileMod: "other" }] }));
  expect(displayRows(unmatched)).toHaveLength(2);

  // a found companion beside a Library companion for the same mod: two candidates, so the found one is not paired and
  // the Library pair is untouched
  const extra = buildRows(inputs({ library, profile: p, found: [airTimeSettings("kiln/mods/air-time-settings-copy", { id: "air-time-settings-copy" })] }));
  expect(byKey(extra, "greeneye/air-time").pairedCompanion?.key).toBe("kiln/air-time-settings");
  expect(byKey(extra, "found:kiln/mods/air-time-settings-copy").pairedInto).toBeUndefined();
  // a found gameplay copy beside the profile's own (not recognized as the same mod): two gameplay candidates, no pair
  const both = buildRows(inputs({ library: [library[0]], profile: profile({ greeneye: [pm("air-time")] }), found: [airTime("mods/air-time"), airTimeSettings()] }));
  expect(both.some((r) => r.pairedCompanion || r.pairedInto)).toBe(false);
});
