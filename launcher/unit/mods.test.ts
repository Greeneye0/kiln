// The main list's rows and count (src/shell/mods.ts): every kind counts, the profile decides on and off, a game-folder
// mod is a row without a switch, and the sentence names only the exceptions a player must know.
import { expect, test } from "bun:test";
import type { BootState, FoundMod, LibraryEntry, ModKind, Profile, ProfileMod, ResolvePreview } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { bulkPlan, buildRows, countLine, filterRows, kindsOf, rowSide, sideCounts, sideMatches, sideNow, sidesOf, versionSide, type ModInputs } from "../src/shell/mods";
import { bootLine } from "../src/deck/status";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const lib = (kind: ModKind, id: string, name = id, versions = ["1.0.0"]): LibraryEntry => ({
  kind, id, name, versions: versions.map((v) => ({ version: v, hash: hash(id + v), folder: `library/${kind}/${id}/${v}`, imported: "2026-11-01T00:00:00Z", side: "both", clients: "mod",
    size: 1000, source: null, manifestId: null, manifest: null })),
});
const pm = (id: string, enabled = true, version = "1.0.0"): ProfileMod => ({ id, version, hash: hash(id + version), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p", name: "P", created: "", updated: "", generation: 1, notes: "", mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});
const found = (name: string, state: FoundMod["state"], kind: ModKind | null = "eml"): FoundMod => ({ kind, name, id: name, version: null, path: `mods/${name}`, state, reason: `${name} is ${state}` });
const inputs = (x: Partial<ModInputs>): ModInputs => ({ library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x });

test("every kind counts: a player with eight mods of other loaders and one Kiln mod reads nine", () => {
  const kinds: ModKind[] = ["eml", "shroudforge", "set", "flame", "greeneye", "enshwick", "shroudlink", "emf"];
  const library = [lib("kiln", "one-kiln-mod"), ...kinds.map((k) => lib(k, `${k}-mod`))];
  const p = profile(Object.fromEntries([["kiln", [pm("one-kiln-mod")]], ...kinds.map((k) => [k, [pm(`${k}-mod`)]])]));
  const rows = buildRows(inputs({ library, profile: p }));
  expect(rows).toHaveLength(9);
  expect(countLine(rows).text).toBe("9 mods on.");
  expect(kindsOf(rows)).toEqual(["kiln", "emf", "eml", "shroudforge", "set", "greeneye", "flame", "enshwick", "shroudlink"]);
});

test("in the Library but not in the profile is off; in the profile, disabled, is off and keeps its entry", () => {
  const rows = buildRows(inputs({ library: [lib("eml", "a"), lib("eml", "b"), lib("kiln", "c")], profile: profile({ eml: [pm("a", false)] }) }));
  expect(rows.map((r) => [r.id, r.on, !!r.entry])).toEqual([["a", false, true], ["b", false, false], ["c", false, false]]);
  expect(countLine(rows).text).toBe("0 mods on, 3 off.");
});

test("a profile entry the Library lacks is a row that says so, and will not run", () => {
  const rows = buildRows(inputs({ library: [], profile: profile({ shroudforge: [pm("gone")] }) }));
  expect(rows[0]).toMatchObject({ id: "gone", on: true, lib: null, note: { text: "Not in the library" } });
  expect(countLine(rows).text).toBe("1 mod on. gone will not run: it is not in the library any more.");
});

test("game-folder mods: rows without a switch; loading ones count on, not-loading ones off, copies and non-mods not at all", () => {
  const rows = buildRows(inputs({ library: [lib("kiln", "k")], profile: profile({ kiln: [pm("k")] }),
    found: [found("Loads", "loads"), found("Off", "off"), found("Copy", "inProfile"), found("Screens", "cannotRun", null)] }));
  expect(rows.map((r) => r.name)).toEqual(["k", "Copy", "Loads", "Off", "Screens"]); // the Library's first, then the folder's
  expect(rows.filter((r) => r.found).every((r) => !r.on && !r.entry)).toBe(true);
  expect(countLine(rows)).toMatchObject({ on: 2, off: 1, text: "2 mods on, 1 off." });
});

test("the sentence names the world mods, the ones off in this game and the ones that will not run, with the reason", () => {
  const preview: ResolvePreview = {
    side: "client", native: [], warnings: [], withWorld: ["stacks"],
    kiln: { order: ["items"], rejected: [
      { id: "stacks", dir: "stacks", state: "skipped", reason: "Starts with your own world" },
      { id: "hotbars", dir: "hotbars", state: "failed", reason: "missing dependency ui-lib ^1.0" },
      { id: "fog", dir: "fog", state: "skipped", reason: "Off in this game: its kiln.json turns off mods that start with your world" },
    ] },
  };
  const library = ["items", "stacks", "hotbars", "fog"].map((id) => lib("kiln", id, id[0].toUpperCase() + id.slice(1)));
  const rows = buildRows(inputs({ library, preview, profile: profile({ kiln: library.map((l) => pm(l.id)) }) }));
  expect(countLine(rows).text).toBe("4 mods on. Stacks starts with your world. Fog stays off in this game. Hotbars will not run: it needs ui-lib ^1.0.");
  expect(rows.find((r) => r.id === "hotbars")!.note).toMatchObject({ text: "Needs ui-lib ^1.0", tone: "warn" });
  expect(rows.find((r) => r.id === "stacks")!.note).toMatchObject({ text: "Starts with your world" });
});

test("Ember mods do not run yet; an XHL companion needs XHL-Core only when the game has none", () => {
  const library = [lib("ember", "chests", "Private Chests"), lib("xhl", "vein", "Vein Mining")];
  const p = profile({ ember: [pm("chests")], xhl: [pm("vein")] });
  expect(countLine(buildRows(inputs({ library, profile: p, xhlHost: false }))).text)
    .toBe("2 mods on. Private Chests does not run yet: Ember has published no mod ABI yet. Vein Mining will not run: it runs only with XHL-Core, installed separately.");
  expect(countLine(buildRows(inputs({ library, profile: p, xhlHost: true }))).text).toBe("2 mods on. Private Chests does not run yet: Ember has published no mod ABI yet.");
});

// GitHub #41: AutolootCoop's powrprof.dll package, which Kiln places in the game folder at activation, ran but its row
// said "Will not run" (the preview's entry is on, with a reason that says how it runs)
const gameFolder = () => {
  const library = [lib("native", "autolootcoop", "AutolootCoop"), lib("native", "broken", "Broken")];
  const preview: ResolvePreview = {
    side: "client", kiln: { order: [], rejected: [] }, warnings: [], withWorld: [], native: [
      { id: "autolootcoop", version: "1.0.0", phase: "early", enabled: true, reason: "placed in the game folder at activation: the game loads powrprof.dll itself, not Kiln" },
      { id: "broken", version: "1.0.0", phase: "early", enabled: false, reason: "not placed in the game folder: a.dll and A.dll would both be a.dll in the game folder" },
    ],
  };
  return { preview, rows: buildRows(inputs({ library, preview, profile: profile({ native: [pm("autolootcoop"), pm("broken")] }) })) };
};

test("a package Kiln places in the game folder runs, the game loads it; a native mod that cannot load still will not run", () => {
  const { rows } = gameFolder();
  const loot = rows.find((r) => r.id === "autolootcoop")!;
  expect(loot.wontRun).toBeNull();
  expect(loot.note).toMatchObject({ text: "Runs from the game folder", tone: "info" });
  expect(loot.note!.title).toBe("Placed in the game folder at activation: the game loads powrprof.dll itself, not Kiln.");
  expect(rows.find((r) => r.id === "broken")!.note).toMatchObject({ text: "Will not run", tone: "warn" });
  expect(countLine(rows).text).toBe("2 mods on. Broken will not run: not placed in the game folder: a.dll and A.dll would both be a.dll in the game folder.");
});

test("the load order lists a package Kiln places in the game folder with the game folder's mods, not as not loading", async () => {
  const { steps } = await import("../src/pages/mods/LoadOrder");
  const { preview, rows } = gameFolder();
  const s = steps(rows, preview, "client");
  expect(s.notLoading.map((r) => r.id)).toEqual(["broken"]);
  expect(s.steps.find((x) => x.id === "folder")?.rows.map((x) => [x.row.id, x.note])).toEqual([["autolootcoop", "Placed by Kiln"]]);
  expect(s.steps.flatMap((x) => x.rows).filter((x) => x.row.id === "autolootcoop")).toHaveLength(1);
});

test("a failure of the last start is the row's note, when the same run wrote it", () => {
  const boot = { pid: 7, written: "2026-11-11T10:00:00Z" } as BootState["boot"];
  const launch = { boot, stale: false, native: null, mods: { format: 1, pid: 7, written: "2026-11-11T10:00:01Z", generation: 1, mods: [{ id: "k", state: "failed", reason: "threw in OnLoad" }] } } as BootState;
  const rows = buildRows(inputs({ library: [lib("kiln", "k")], profile: profile({ kiln: [pm("k")] }), launch }));
  expect(rows[0].note).toMatchObject({ text: "Failed at the last start", tone: "err", title: "threw in OnLoad" });
  const other = { ...launch, mods: { ...launch.mods!, pid: 8 } };
  expect(buildRows(inputs({ library: [lib("kiln", "k")], profile: profile({ kiln: [pm("k")] }), launch: other }))[0].note).toBeNull();
});

test("an off mod whose placed copy the last activation left in the game folder says so", () => {
  const rows = buildRows(inputs({ library: [lib("eml", "loot-x")], profile: profile({ eml: [pm("loot-x", false)] }),
    retained: [{ path: "/games/Enshrouded/mods/loot-x", reason: "its files changed since Kiln placed them", mayRun: true }] }));
  expect(rows[0].note).toMatchObject({ text: "Left in the game folder", title: "its files changed since Kiln placed them" });
});

test("the filter matches words in the name or id, and one kind", () => {
  const rows = buildRows(inputs({ library: [lib("kiln", "big-stacks", "Big Stacks"), lib("shroudforge", "better-chests", "Better Chests"), lib("shroudlink", "chestsort", "chestsort.dll")] }));
  expect(filterRows(rows, "chest", "").map((r) => r.id)).toEqual(["better-chests", "chestsort"]);
  expect(filterRows(rows, "", "kiln").map((r) => r.id)).toEqual(["big-stacks"]);
  expect(filterRows(rows, "STACK", "shroudforge")).toEqual([]);
});

/** A Library entry whose one version has this side on record (null: none) and this manifest. */
const sided = (kind: ModKind, id: string, side: "server" | "client" | "both" | null, manifest: Record<string, unknown> | null = null, name = id): LibraryEntry => {
  const e = lib(kind, id, name);
  return { ...e, versions: [{ ...e.versions[0], side, manifest: manifest as LibraryEntry["versions"][number]["manifest"] }] };
};

test("the side filter keeps the mods that run on the server, on both, or on the client, and nothing else", () => {
  const rows = buildRows(inputs({ library: [
    sided("kiln", "big-stacks", "server", null, "Big Stacks"), sided("kiln", "new-items", "both", null, "New Items"), sided("kiln", "night-sky", "client", null, "Night Sky"),
    sided("shroudforge", "better-chests", "both", null, "Better Chests"), sided("eml", "loot-x", "client", null, "Loot X"),
  ] }));
  expect(filterRows(rows, "", "", "server").map((r) => r.id)).toEqual(["big-stacks"]);
  expect(filterRows(rows, "", "", "both").map((r) => r.id)).toEqual(["better-chests", "new-items"]);
  expect(filterRows(rows, "", "", "client").map((r) => r.id)).toEqual(["loot-x", "night-sky"]);
  expect(filterRows(rows, "", "", "unknown")).toEqual([]);
  // "" is every side: the old three-argument calls (the Deck's list) see no change
  expect(filterRows(rows, "", "")).toHaveLength(5);
  expect(filterRows(rows, "", "", "")).toHaveLength(5);
});

test("the side filter works with the name and the kind", () => {
  const rows = buildRows(inputs({ library: [
    sided("kiln", "chest-lock", "server", null, "Chest Lock"), sided("shroudforge", "better-chests", "both", null, "Better Chests"), sided("shroudlink", "chestsort", "server", null, "chestsort.dll"),
    sided("kiln", "night-sky", "client", null, "Night Sky"),
  ] }));
  expect(filterRows(rows, "chest", "", "server").map((r) => r.id)).toEqual(["chest-lock", "chestsort"]);
  expect(filterRows(rows, "chest", "kiln", "server").map((r) => r.id)).toEqual(["chest-lock"]);
  expect(filterRows(rows, "chest", "kiln", "both")).toEqual([]);
  expect(filterRows(rows, "", "kiln", "client").map((r) => r.id)).toEqual(["night-sky"]);
});

test("a mod whose side nothing says is unknown: a game-folder mod, a profile entry without files, a version with no side on record", () => {
  const rows = buildRows(inputs({
    library: [sided("kiln", "known", "server"), sided("eml", "blank", null), sided("eml", "odd", null, { side: "everywhere" })],
    profile: profile({ shroudforge: [pm("gone")] }),
    found: [found("Loads", "loads")],
  }));
  const side = (id: string) => rowSide(rows.find((r) => r.id === id)!);
  expect([side("known"), side("blank"), side("odd"), side("gone"), side("Loads")]).toEqual(["server", "unknown", "unknown", "unknown", "unknown"]);
  // unknown stays in the list under "every side", and only the unknown filter names them
  expect(filterRows(rows, "", "")).toHaveLength(5);
  expect(filterRows(rows, "", "", "unknown").map((r) => r.id).sort()).toEqual(["Loads", "blank", "gone", "odd"]);
  expect(filterRows(rows, "", "", "server").map((r) => r.id)).toEqual(["known"]);
});

test("a version with no side on record takes the manifest's own side", () => {
  const rows = buildRows(inputs({ library: [sided("kiln", "from-manifest", null, { side: "client" }), sided("kiln", "wins", "server", { side: "client" })] }));
  expect(rows.map((r) => [r.id, rowSide(r)])).toEqual([["from-manifest", "client"], ["wins", "server"]]);
});

test("a manifest without `side` means its kind's default: server for a Kiln mod, client for a native one; other kinds say nothing", () => {
  // a record written before the Library kept sides, or one whose manifest it could not read then
  const rows = buildRows(inputs({ library: [
    sided("kiln", "k", null, { id: "k" }), sided("native", "n", null, { id: "n" }), sided("eml", "e", null, { id: "e" }),
    sided("kiln", "k-null", null, { id: "k-null", side: null }), sided("kiln", "k-bad", null, { id: "k-bad", side: "everywhere" }),
    sided("kiln", "k-none", null, null),
  ] }));
  const side = (id: string) => rowSide(rows.find((r) => r.id === id)!);
  expect(["k", "n", "e", "k-null", "k-bad", "k-none"].map(side)).toEqual(["server", "client", "unknown", "server", "unknown", "unknown"]);
  expect(versionSide("kiln", null)).toBe("unknown");
  expect(versionSide(null, { ...lib("kiln", "x", "X").versions[0], side: null, manifest: { id: "x" } })).toBe("unknown");
});

test("a side choice: one side keeps that side; hosted keeps the server's and both; a choice nothing has any more is every side", () => {
  expect((["server", "both", "client", "unknown"] as const).filter((s) => sideMatches(s, "hosted"))).toEqual(["server", "both"]);
  expect((["server", "both", "client", "unknown"] as const).filter((s) => sideMatches(s, "both"))).toEqual(["both"]);
  expect((["server", "both", "client", "unknown"] as const).filter((s) => sideMatches(s, ""))).toHaveLength(4);
  expect(sideNow("server", ["server", "client"])).toBe("server");
  expect(sideNow("unknown", ["server", "client"])).toBe("");
  // one side only: there are no chips, so no choice
  expect(sideNow("client", ["client"])).toBe("");
  expect(sideNow("hosted", ["both", "client"])).toBe("hosted");
  expect(sideNow("hosted", ["client", "unknown"])).toBe("");
  // filterRows takes hosted too
  const rows = buildRows(inputs({ library: [sided("kiln", "s", "server"), sided("kiln", "b", "both"), sided("kiln", "c", "client")] }));
  expect(filterRows(rows, "", "", "hosted").map((r) => r.id)).toEqual(["b", "s"]);
});

test("the side is the one of the version the row uses: the profile's own, else the newest", () => {
  const old = { ...lib("kiln", "m", "M").versions[0], version: "1.0.0", hash: hash("m1"), side: "client" as const };
  const next = { ...old, version: "2.0.0", hash: hash("m2"), side: "server" as const };
  const entry: LibraryEntry = { kind: "kiln", id: "m", name: "M", versions: [next, old] };
  const used = buildRows(inputs({ library: [entry], profile: profile({ kiln: [{ id: "m", version: "1.0.0", hash: old.hash, enabled: true }] }) }));
  const off = buildRows(inputs({ library: [entry] }));
  expect([rowSide(used[0]), rowSide(off[0])]).toEqual(["client", "server"]);
});

test("the chips: only the sides the list has, in the order server, both, client, unknown, with the numbers they show", () => {
  const rows = buildRows(inputs({
    library: [sided("kiln", "a", "client"), sided("kiln", "b", "client"), sided("kiln", "c", "both"), sided("kiln", "d", "server")],
    found: [found("Loads", "loads")],
  }));
  expect(sidesOf(rows)).toEqual(["server", "both", "client", "unknown"]);
  expect(sideCounts(rows)).toEqual({ server: 1, both: 1, client: 2, unknown: 1 });
  // one side only: the filter has nothing to choose from (the list shows no chips)
  expect(sidesOf(buildRows(inputs({ library: [sided("kiln", "a", "client"), sided("eml", "b", "client")] })))).toEqual(["client"]);
  expect(sidesOf([])).toEqual([]);
});

test("All on and All off act on the rows the side filter shows, and on no others", () => {
  const rows = buildRows(inputs({
    library: [sided("kiln", "srv", "server"), sided("kiln", "both", "both"), sided("kiln", "cli", "client")],
    profile: profile({ kiln: [pm("srv", false), pm("both", false), pm("cli", false)] }),
  }));
  expect(bulkPlan(filterRows(rows, "", "", "server"), true).change.map((c) => c.after.id)).toEqual(["srv"]);
  expect(bulkPlan(filterRows(rows, "", "", "client"), true).change.map((c) => c.after.id)).toEqual(["cli"]);
});

test("the Deck's last boot line counts no partial kind of mods", () => {
  const boot = { pid: 1, written: "2026-11-11T10:00:00Z", chain: [], plugins: [], profile: { mode: "active" } } as unknown as BootState["boot"];
  expect(bootLine({ boot, mods: null, native: null, stale: false }).text).toBe("Booted, no errors");
  expect(bootLine({ boot, mods: null, native: null, stale: false, log: { errors: 2, first: [] } }).text).toBe("Booted, 2 errors");
});

test("a mod changed in its Library folder says so, on or off, with the version the row uses to take over", () => {
  const changed = lib("eml", "hook", "钩爪拉力2倍", ["2.0.0", "1.0.0"]);
  changed.versions[1] = { ...changed.versions[1], changed: true };
  // the profile uses 1.0.0, the changed one
  const rows = buildRows(inputs({ library: [changed, lib("eml", "other")], profile: profile({ eml: [pm("hook", true, "1.0.0")] }) }));
  expect(rows.find((r) => r.id === "hook")).toMatchObject({ on: true, note: { text: "Changed on disk", tone: "warn" },
    changed: { kind: "eml", id: "hook", version: "1.0.0", hash: hash("hook1.0.0") } });
  expect(rows.find((r) => r.id === "other")).toMatchObject({ changed: null });
  // not in the profile: the newest version is the one the row shows, unchanged here
  expect(buildRows(inputs({ library: [changed] }))[0]).toMatchObject({ changed: null, note: null });
});

test("an EML mod whose package carried a modified EML loader says it only partly runs, with what does not", () => {
  const part = "part of this mod is in dbghelp.dll, a modified EML loader with code of its own (a weapon holster hotkey)";
  const holster = lib("eml", "holster-toggle", "Holster Toggle");
  holster.versions[0].loaderPart = part;
  const rows = buildRows(inputs({ library: [holster, lib("eml", "stacks")], profile: profile({ eml: [pm("holster-toggle"), pm("stacks")] }) }));
  const row = rows.find((r) => r.id === "holster-toggle")!;
  expect(row.note).toEqual({ text: "Only partly runs", tone: "warn", title: `${part[0].toUpperCase()}${part.slice(1)}.` });
  expect(row.wontRun).toBeNull(); // its EML part runs: it counts on, and the sentence does not call it a mod that will not run
  expect(rows.find((r) => r.id === "stacks")!.note).toBeNull();
  expect(countLine(rows).text).toBe("2 mods on.");
  // switched off, nothing to say
  const off = buildRows(inputs({ library: [holster], profile: profile({ eml: [pm("holster-toggle", false)] }) }));
  expect(off[0].note).toBeNull();
});

test("an add-on says which mod it is for, and that it does nothing while that mod is off", () => {
  const wmm = lib("greeneye", "unlock-map-markers", "The Worst Map Mod");
  const hd = lib("greeneye", "unlock-map-markers-addon-1a2b3c", "HD Map and Mini Map - The Worst Addon", ["0.0.0"]);
  hd.versions[0].addonFor = { id: "unlock-map-markers", name: "The Worst Map Mod", folder: "greeneye/unlock-map-markers" };
  const both = buildRows(inputs({ library: [wmm, hd], profile: profile({ greeneye: [pm("unlock-map-markers"), pm(hd.id, true, "0.0.0")] }) }));
  const row = both.find((r) => r.id === hd.id)!;
  expect(row).toMatchObject({ on: true, wontRun: null, note: { text: "Add-on for The Worst Map Mod", tone: "info" } });
  expect(row.note!.title).toContain("greeneye/unlock-map-markers");
  expect(both.find((r) => r.id === "unlock-map-markers")!.note).toBeNull();
  expect(countLine(both).text).toBe("2 mods on.");
  // the mod switched off: the add-on would go nowhere
  const alone = buildRows(inputs({ library: [wmm, hd], profile: profile({ greeneye: [pm("unlock-map-markers", false), pm(hd.id, true, "0.0.0")] }) }));
  expect(alone.find((r) => r.id === hd.id)).toMatchObject({ note: { text: "Needs The Worst Map Mod", tone: "warn" },
    wontRun: "it is an add-on for The Worst Map Mod, which is not on in this profile" });
  // off itself: still says what it is
  const off = buildRows(inputs({ library: [wmm, hd], profile: profile({ greeneye: [pm("unlock-map-markers")] }) }));
  expect(off.find((r) => r.id === hd.id)).toMatchObject({ on: false, note: { text: "Add-on for The Worst Map Mod" } });
  // under another note it still does not count as running while its mod is off
  hd.versions[0].loaderPart = "only its data";
  const noted = buildRows(inputs({ library: [wmm, hd], profile: profile({ greeneye: [pm("unlock-map-markers", false), pm(hd.id, true, "0.0.0")] }) }));
  expect(noted.find((r) => r.id === hd.id)).toMatchObject({ note: { text: "Only partly runs" },
    wontRun: "it is an add-on for The Worst Map Mod, which is not on in this profile" });
});

import ordered from "../../schema/fixtures/libraries/state/ordered.json";
import optional from "../../schema/fixtures/libraries/state/optional.json";

test("a library report is only shown for the same boot, side, profile, version, and source", () => {
  const id = "a".repeat(32);
  const mods = { ...ordered, bootId: id, profile: { id: "p", generation: 1 } };
  const boot = { pid: 42, written: ordered.written, side: "server", bootId: id, profile: mods.profile };
  const current = (state: unknown = mods, start: unknown = boot) => buildRows(inputs({
    library: [lib("kiln", "market", "Market", ["2.3.1"])],
    profile: profile({ kiln: [pm("market", true, "2.3.1")] }),
    launch: { boot: start, stale: true, mods: state, native: null } as BootState,
  }))[0];
  const report = current().lastLibrary!;
  expect(report.side).toBe("server");
  expect(report.members[0].order.map(o => o.owner)).toEqual(["loyalty", "guild"]);
  expect(current().note).toBeNull();
  const provider = mods.mods[0];
  for (const state of [
    { ...mods, bootId: "b".repeat(32) }, { ...mods, pid: 43 }, { ...mods, side: "client" },
    { ...mods, profile: { id: "unrelated" } }, { ...mods, profile: { id: "p", generation: 2 } },
    { ...mods, mods: [{ ...provider, source: "dropin" }] },
    { ...mods, mods: [{ ...provider, version: "2.4.0" }] },
    { ...mods, mods: [{ ...provider, library: { ...provider.library, owner: "not-market" } }] },
    { ...mods, mods: [{ ...provider, library: { ...provider.library, format: 99 } }] },
    { ...mods, mods: [provider, provider] },
  ]) expect(current(state).lastLibrary).toBeUndefined();
  expect(current(mods, { ...boot, clr: { started: false } }).lastLibrary).toBeUndefined();
  expect(current(mods, { ...boot, safeIdle: "bad" }).lastLibrary).toBeUndefined();
});

test("a recorded optional failure explains an integration without marking the base mod off", () => {
  const boot = { pid: 42, written: optional.written, side: "server" };
  const launch = { boot, stale: true, mods: optional, native: null } as unknown as BootState;
  const [row] = buildRows(inputs({ launch, library: [lib("kiln", "ledger")], profile: profile({ kiln: [pm("ledger")] }) }));
  expect(row.lastLibrary?.members[0].summary).toContain("MissingDependency");
  expect(row.note?.title).toContain("Install a compatible provider");
  expect(row.note?.tone).toBe("info");
  expect(row.wontRun).toBeNull();
  expect(countLine([row]).text).toBe("1 mod on.");
});

test("a matching boot cannot lend a report to missing, disabled or duplicate local copies", () => {
  const boot = { pid: 42, written: ordered.written, side: "server" };
  const launch = { boot, stale: true, mods: ordered, native: null } as unknown as BootState;
  const library = [lib("kiln", "market", "Market", ["2.3.1"])];
  const entry = pm("market", true, "2.3.1");
  for (const e of [{ ...entry, hash: hash("absent") }, { ...entry, enabled: false }]) {
    const [row] = buildRows(inputs({ library, profile: profile({ kiln: [e] }), launch }));
    expect(row.lastLibrary).toBeUndefined();
  }
  const dropin = { ...ordered.mods[0], source: "dropin" };
  const f = { ...found("market", "loads", "kiln"), version: "2.3.1" };
  const rows = buildRows(inputs({ launch: { ...launch, mods: { ...ordered, mods: [dropin] } } as unknown as BootState,
    found: [f, { ...f, path: "other/market" }] }));
  expect(rows.length).toBe(2);
  expect(rows.every(row => !row.lastLibrary)).toBe(true);
});
