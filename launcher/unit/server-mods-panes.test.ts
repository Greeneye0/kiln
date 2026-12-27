// The server Mods page's two panes (owner 12-06, 0.2.0-dev.32.25; src/pages/servers/serverModsModel.ts): what the
// Library pane says of each entry against the server's mods, where a server mod is, what the backend's consent_required
// asks, and what "Match a profile" starts ticked (a mod that changes skill costs never comes off, and a mod that changes
// characters when players join never goes on, until the player ticks it).
import { expect, test } from "bun:test";
import type { LibraryEntry, LibraryVersion, MatchPlan, MatchRemoval, ServerAddItem, ServerMod } from "../src/api/commands";

const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};
const P = await import("../src/pages/servers/serverModsModel");

const ver = (version: string, side: LibraryVersion["side"] = "both", extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version, hash: `kdh1:${version}`, folder: version, imported: "2026-12-06T00:00:00Z", side, clients: null, size: 1, source: null, manifestId: null, manifest: null, ...extra,
});
const entry = (id: string, name: string, versions: LibraryVersion[], kind: LibraryEntry["kind"] = "kiln"): LibraryEntry => ({ kind, id, name, versions });
const mod = (id: string, extra: Partial<ServerMod> = {}): ServerMod => ({
  id, version: "1.0.0", folder: id, enabled: true, source: { kind: "kiln", id, version: "1.0.0", hash: "kdh1:1.0.0" }, clients: null, state: null, kind: "kiln", ...extra,
});
const item = (id: string, extra: Partial<ServerAddItem> = {}): ServerAddItem => ({
  entry: { kind: "kiln", id, version: "1.0.0", hash: "kdh1:1.0.0" }, name: id, action: "new", to: `kiln/mods/${id}`, side: "server", clients: null, ...extra,
});
const removal = (id: string, extra: Partial<MatchRemoval> = {}): MatchRemoval => ({ kind: "kiln", folder: id, id, byHand: false, serverOnly: false, offInProfile: false, ...extra });

test("each Library entry says what it is to the server: to add, there, there at an older or another version, or not needed", () => {
  const lib = [
    entry("weather", "Weather", [ver("2.0.0"), ver("1.0.0")]),
    entry("sail", "Old Sail", [ver("1.0.0")]),
    entry("rune", "Rune", [ver("1.0.0-beta.2")]),
    entry("stacks", "Big Stacks", [ver("1.0.0", "server")]),
    entry("hotbars", "Hotbars", [ver("1.0.0", "client")]),
    entry("lamp", "Lamp", [ver("1.0.0")], "native"),
    entry("plug", "Plug", [ver("1.0.0")], "plugin"),
    entry("xhlmod", "XHL Comp", [ver("1.0.0")], "xhl"),
    entry("emfmod", "EMF mod", [ver("1.0.0")], "emf"),
    entry("emfhud", "EMF HUD", [ver("1.0.0", "client")], "emf"),
    entry("ml", "Loader pkg", [ver("1.0.0")], "dllmod"),
  ];
  const server = [mod("weather"), mod("stacks"), mod("lamp", { kind: "native", source: null, version: "0.9.0" }),
    mod("sail", { version: "1.5.0", source: { kind: "kiln", id: "sail", version: "1.5.0", hash: "kdh1:other" } }), mod("rune", { source: null })];
  const rows = P.libraryRows(lib, server);
  const state = Object.fromEntries(rows.map((r) => [r.entry.id, r.state]));
  // Weather 1.0.0 is there, the Library's newest is 2.0.0: newer, Update; Big Stacks is there; the native Lamp 0.9.0 is
  // behind the Library's 1.0.0 (0.2.0-dev.33.2: a real newer-than, not "different"). Old Sail 1.5.0 on the server is
  // ahead of the Library's 1.0.0 and Rune 1.0.0 ahead of its pre-release: another version, no Update. EMF goes on
  // servers (client-only EMF stays notNeeded); plugin and XHL stay in libraryRefused with their reasons.
  expect(state).toEqual({
    weather: "newer", stacks: "same", lamp: "newer", emfmod: "add", sail: "other", rune: "other",
    emfhud: "notNeeded", hotbars: "notNeeded", ml: "notNeeded",
  });
  expect(rows.map((r) => r.entry.id)).not.toContain("plug");
  expect(rows.map((r) => r.entry.id)).not.toContain("xhlmod");
  expect(P.libraryRefused(lib).map((e) => [e.id, e.kind])).toEqual([["plug", "plugin"], ["xhlmod", "xhl"]]);
  expect(P.libraryRefused(lib, "xhl").map((e) => e.id)).toEqual(["xhlmod"]);
  // the ones a server never needs go last
  expect(rows.slice(-3).map((r) => r.state)).toEqual(["notNeeded", "notNeeded", "notNeeded"]);
  // the search matches the name or the id
  expect(P.libraryRows(lib, server, "big").map((r) => r.entry.id)).toEqual(["stacks"]);
  expect(P.libraryRows(lib, server, "LAMP").map((r) => r.entry.id)).toEqual(["lamp"]);
  // 0.2.10 comes after 0.2.9 (by value, as the update check orders versions), not before it as text would put it
  expect(P.libraryRows([entry("t", "T", [ver("0.2.10")])], [mod("t", { version: "0.2.9", source: null })])[0].state).toBe("newer");
  expect(P.libraryRows([entry("t", "T", [ver("0.2.9")])], [mod("t", { version: "0.2.10", source: null })])[0].state).toBe("other");
  // a server copy with no version of its own is read as the Library version it came from (by hash)
  const fromLib = mod("u", { version: null, source: { kind: "kiln", id: "u", version: "", hash: "kdh1:1.0.0" } });
  expect(P.libraryRows([entry("u", "U", [ver("1.1.0"), ver("1.0.0")])], [fromLib])[0].state).toBe("newer");
  // the copy that loads counts: a .kiln a folder of the same id beats is not compared
  const pkg = mod("w", { folder: "w.kiln", version: "3.0.0", folderConflict: true, source: null });
  expect(P.libraryRows([entry("w", "W", [ver("2.0.0")])], [pkg, mod("w", { version: "1.0.0", source: null })])[0].state).toBe("newer");
  // (review) versions the update check can't order, and build metadata (which it does not compare): no Update either way
  expect(P.libraryRows([entry("o", "O", [ver("2.0 beta")])], [mod("o", { version: "10.0 beta", source: null })])[0].state).toBe("other");
  expect(P.libraryRows([entry("o", "O", [ver("10.0 beta")])], [mod("o", { version: "2.0 beta", source: null })])[0].state).toBe("other");
  expect(P.libraryRows([entry("o", "O", [ver("1.0.0+beef")])], [mod("o", { version: "1.0.0+abcd", source: null })])[0].state).toBe("other");
  // (review) an engine mod put there by hand has an id made from its name: another mod of that name is not offered as its update
  const hoard = entry("hoarders-helper", "Hoarders Helper", [ver("1.2.0")], "eml");
  expect(P.libraryRows([hoard], [mod("hoarders-helper", { kind: "eml", version: "1.0.0", source: null })])[0].state).toBe("other");
  expect(P.libraryRows([hoard], [mod("hoarders-helper", { kind: "eml", version: "1.0.0", source: { kind: "eml", id: "hoarders-helper", version: "1.0.0", hash: "h" } })])[0].state).toBe("newer");
});

test("an update of a server copy that changes characters when players join asks, also when the new version no longer says so", () => {
  const kf = { changesCharacters: "It merges progression into every character that joins.", changesCharactersIn: { de: "Es führt Fortschritt zusammen." }, changesWorldOnly: false };
  const onServer = [mod("kf", { effects: kf }), mod("plain")];
  const items = [item("kf", { action: "update" }), item("plain", { action: "update" }), item("kf2", { action: "new" }), item("kf3", { action: "update", effects: { changesCharacters: "Own words." } })];
  const out = P.withReplaced(items, [...onServer, mod("kf3", { effects: kf })]);
  expect(out[0].effects).toEqual(kf);
  expect(out[1].effects).toBeUndefined();
  expect(out[2]).toBe(items[2]);
  // the new version's own words stand
  expect(out[3].effects?.changesCharacters).toBe("Own words.");
  // so the add's ask names it, and "Match a profile"-style defaults leave it unticked
  expect(P.addAsk(out).changesCharacters.map((c) => c.id)).toEqual(["kf", "kf3"]);
  expect(P.withReplaced(items, null)).toBe(items);
});

test("where a server mod is: the backend's path, else from its kind and folder; joined as the server folder writes paths", () => {
  expect(P.modPath(mod("a", { path: "kiln/mods/a.kiln" }))).toBe("kiln/mods/a.kiln");
  expect(P.modPath(mod("a"))).toBe("kiln/mods/a");
  expect(P.modPath(mod("a", { folder: "a.kiln", enabled: false }))).toBe("kiln/disabled/kiln/a.kiln");
  expect(P.modPath(mod("lamp", { kind: "native" }))).toBe("kiln/native/lamp");
  expect(P.modPath(mod("chests", { kind: "shroudforge", folder: "ShroudForge/mods/chests" }))).toBe("ShroudForge/mods/chests");
  expect(P.joinPath("C:\\Servers\\Lab\\", "kiln/mods/a")).toBe("C:\\Servers\\Lab\\kiln\\mods\\a");
  expect(P.joinPath("/srv/lab/", "kiln/mods/a")).toBe("/srv/lab/kiln/mods/a");
  expect(P.isPackage("a.KILN")).toBe(true);
  expect(P.isAdmin(mod("kiln-admin"))).toBe(true);
  expect(P.isAdmin(mod("x", { folder: "kiln-admin.kiln" }))).toBe(true);
  expect(P.isAdmin(mod("kiln-admin", { kind: "native" }))).toBe(false);
});

test("a folder and a .kiln of one id: the package is the one Kiln does not load, beside the folder that wins", () => {
  const folder = mod("isle");
  const pkg = mod("isle", { folder: "isle.kiln", folderConflict: true });
  expect(P.packageConflicts([folder, pkg, mod("other")])).toEqual([{ pkg, folder }]);
  expect(P.packageConflicts([folder])).toEqual([]);
});

test("the backend's consent_required detail is the ask; other errors are not", () => {
  const e = { code: "consent_required", message: "Confirm first.", detail: {
    byHand: ["by-hand"], skillCosts: [{ id: "faa", name: "Free Airborne Architect", where: ["content/skills.json"] }],
  } };
  expect(P.askOf(e)).toEqual({ byHand: ["by-hand"], skillCosts: [{ id: "faa", name: "Free Airborne Architect", where: ["content/skills.json"] }], changesCharacters: [] });
  expect(P.askOf({ code: "consent_required", detail: { required: ["x"] } })).toBeNull();
  expect(P.askOf({ code: "game_running", detail: { byHand: ["x"] } })).toBeNull();
  expect(P.askOf(new Error("x"))).toBeNull();
  expect(P.askEmpty(P.askOf(e))).toBe(false);
  expect(P.askEmpty({ byHand: [], skillCosts: [], changesCharacters: [] })).toBe(true);
});

test("a removal asks for the mods that change skill costs and the ones put there by hand; an add for the ones that change characters", () => {
  const faa = mod("free-airborne-architect", { name: "Free Airborne Architect", effects: { skillCosts: ["content/skills.json"] } });
  const hand = mod("by-hand", { source: null });
  expect(P.removalAsk([faa, hand, mod("plain")])).toEqual({
    byHand: ["by-hand"], skillCosts: [{ id: "free-airborne-architect", name: "Free Airborne Architect", where: ["content/skills.json"] }], changesCharacters: [],
  });
  expect(P.askEmpty(P.removalAsk([mod("plain")]))).toBe(true);
  const kf = item("kiln-kindred-flame", { name: "Kindred Flame", effects: { changesCharacters: "Merges progression." } });
  const same = item("kiln-kindred-flame", { action: "same", effects: { changesCharacters: "Merges progression." } });
  expect(P.addAsk([kf, item("plain"), item("old", { action: "update", byHand: true })])).toEqual({
    byHand: ["old"], skillCosts: [], changesCharacters: [{ id: "kiln-kindred-flame", name: "Kindred Flame", what: "Merges progression." }],
  });
  // one that is there already changes nothing: no ask
  expect(P.askEmpty(P.addAsk([same]))).toBe(true);
});

// 0.2.0-dev.32.27: a mod's manifest says itself that it changes characters or the world when players join
// ("joinEffects"); the asks show its own words in the language shown, and say the world when it is only the world.
test("a mod's own words for what it does when players join come in the language shown, else in English", async () => {
  const { registerLocale, setLanguage, t } = await import("../src/i18n");
  const english = "Sings a ward onto every joining character.";
  const own = { de: "Singt jedem Charakter einen Schutz zu.", "pt-BR": "Canta uma proteção." };
  // the tags the manifest wrote are compared as the launcher compares them: "pt-BR" is pt-br, "de" answers de-AT too
  expect(P.joinText(english, own, "en")).toBe(english);
  expect(P.joinText(english, own, "de")).toBe(own.de);
  expect(P.joinText(english, own, "de-AT")).toBe(own.de);
  expect(P.joinText(english, own, "pt-br")).toBe(own["pt-BR"]);
  expect(P.joinText(english, own, "fr")).toBe(english);
  expect(P.joinText(english, own, "pt-PT")).toBe(english);
  expect(P.joinText(english, null, "de")).toBe(english);
  expect(P.joinText(english, undefined)).toBe(english);
  // by default the language the launcher shows
  registerLocale("de", {});
  try {
    setLanguage("de");
    expect(P.joinText(english, own)).toBe(own.de);
    setLanguage("en");
    expect(P.joinText(english, own)).toBe(english);
  } finally {
    setLanguage("en");
  }
  // the heading and the line under it say the world for a mod that is only that, characters otherwise
  expect(P.joinTitle(t, "Tide Clock", true)).toBe("Tide Clock changes the world when players join");
  expect(P.joinTitle(t, "Ward Song", false)).toBe("Ward Song changes characters when players join");
  expect(P.joinTitle(t, "Ward Song")).toBe("Ward Song changes characters when players join");
  expect(P.joinHint(t, true)).toContain("to the world");
  expect(P.joinHint(t)).toContain("player's character");
});

test("the asks carry a mod's own words, its other languages and whether it is only the world", () => {
  const fx = { changesCharacters: "Sings a ward.", changesCharactersIn: { de: "Singt einen Schutz." } };
  const ward = item("ward-song", { name: "Ward Song", effects: fx });
  const tide = item("tide-clock", { name: "Tide Clock", effects: { changesCharacters: "Sets the tide.", changesWorldOnly: true } });
  expect(P.addAsk([ward, tide, item("plain")]).changesCharacters).toEqual([
    { id: "ward-song", name: "Ward Song", what: "Sings a ward.", whatIn: { de: "Singt einen Schutz." } },
    { id: "tide-clock", name: "Tide Clock", what: "Sets the tide.", world: true },
  ]);
  // consent_required's detail (kiln_manage::server::effects::ModEffects::ask_item) comes through as it is
  const detail = { byHand: [], skillCosts: [], changesCharacters: [{ id: "tide-clock", name: "Tide Clock", what: "Sets the tide.", whatIn: { de: "Stellt die Gezeiten." }, world: true }] };
  expect(P.askOf({ code: "consent_required", detail })?.changesCharacters).toEqual(detail.changesCharacters);
  // a mod in the Mods list switched on again asks in the same words
  expect(P.joinAsk("tide-clock", "Tide Clock", { changesCharacters: "Sets the tide.", changesWorldOnly: true })).toEqual({ id: "tide-clock", name: "Tide Clock", what: "Sets the tide.", world: true });
  // Match a profile leaves both off until ticked
  expect(P.addDefault(ward) || P.addDefault(tide)).toBe(false);
});

test("Match a profile: the mods that change skill costs stay and the ones that change characters stay off until ticked", () => {
  const kf = item("kiln-kindred-flame", { name: "Kindred Flame", effects: { changesCharacters: "Merges progression." } });
  const weather = item("weather");
  const faa = removal("free-airborne-architect", { effects: { skillCosts: ["content/skills.json"] } });
  const warden = removal("kilnwarden", { serverOnly: true });
  const isle = removal("isle-icons");
  const plan: MatchPlan = { profileId: "p", profile: "P", add: [kf, weather], same: [], remove: [faa, warden, isle], notNeeded: [], refused: [], running: false };
  const ticked = P.matchDefaults(plan);
  expect([...ticked].sort()).toEqual(["add:kiln:weather", "remove:kiln:isle-icons"]);
  expect(P.matchChoice(plan, ticked)).toEqual({ add: [weather.entry], addItems: [weather], remove: [{ kind: "kiln", folder: "isle-icons" }], removals: [isle] });
  // the player ticks them: they go
  const all = new Set([...ticked, P.addKey(kf), P.removalKey(faa)]);
  const c = P.matchChoice(plan, all);
  expect(c.add.map((r) => r.id)).toEqual(["kiln-kindred-flame", "weather"]);
  expect(c.remove.map((r) => r.folder)).toEqual(["free-airborne-architect", "isle-icons"]);
});

test("Update to… offers the Library's versions with the server's own marked", () => {
  const e = entry("weather", "Weather", [ver("2.0.0"), ver("1.0.0")]);
  expect(P.updateChoices(e, mod("weather")).map((c) => [c.version.version, c.current])).toEqual([["2.0.0", false], ["1.0.0", true]]);
  // a copy put there by hand: its version
  expect(P.updateChoices(e, mod("weather", { source: null, version: "2.0.0" })).map((c) => c.current)).toEqual([true, false]);
  expect(P.updateChoices(null, mod("weather"))).toEqual([]);
});

test("the Library pane's side filter: Server + Both keeps what a dedicated server loads, each side keeps its own", () => {
  const lib = [
    entry("stacks", "Big Stacks", [ver("1.0.0", "server")]),
    entry("weather", "Weather", [ver("1.0.0", "both")]),
    entry("hotbars", "Hotbars", [ver("1.0.0", "client")]),
    entry("ml", "Loader pkg", [ver("1.0.0", "client")], "dllmod"),
    // no side on record, a Kiln manifest without `side`: a Kiln mod's default, the server
    entry("bare", "Bare", [ver("1.0.0", null, { manifest: { id: "bare" } })]),
    // nothing says: no record, no manifest
    entry("odd", "Odd", [ver("1.0.0", null)], "eml"),
  ];
  const rows = P.libraryRows(lib, []);
  const ids = (rs: typeof rows) => rs.map((r) => r.entry.id).sort();
  expect(Object.fromEntries(rows.map((r) => [r.entry.id, P.librarySide(r)]))).toEqual({ stacks: "server", weather: "both", hotbars: "client", ml: "client", bare: "server", odd: "unknown" });
  expect(ids(P.librarySideRows(rows, "hosted"))).toEqual(["bare", "stacks", "weather"]);
  expect(ids(P.librarySideRows(rows, "server"))).toEqual(["bare", "stacks"]);
  expect(ids(P.librarySideRows(rows, "both"))).toEqual(["weather"]);
  expect(ids(P.librarySideRows(rows, "client"))).toEqual(["hotbars", "ml"]);
  expect(ids(P.librarySideRows(rows, "unknown"))).toEqual(["odd"]);
  expect(P.librarySideRows(rows, "")).toHaveLength(6);
  // the chips: the sides every row has; the counts of what the search leaves
  const shown = P.libraryRows(lib, [], "e");
  const { present, counts } = P.librarySides(rows, shown);
  expect(present).toEqual(["server", "both", "client", "unknown"]);
  expect(counts).toEqual({ server: 1, both: 1, client: 1, unknown: 0 });
  expect(ids(shown)).toEqual(["bare", "ml", "weather"]);
});

test("the Library pane reads the side of the copy it would add: the server's copy of a download packed for both", () => {
  // Town Portals 2.0.3: one version, a client/ copy and a server/ copy, each with its own side
  const lib = [entry("portals", "Town Portals", [
    ver("2.0.3", "client", { hash: "kdh1:c", source: { type: "file", from: "tp.zip", packagedFor: "client" } }),
    ver("2.0.3", "server", { hash: "kdh1:s", source: { type: "file", from: "tp.zip", packagedFor: "server" } }),
  ])];
  const [row] = P.libraryRows(lib, []);
  expect(row.version?.hash).toBe("kdh1:s");
  expect(P.librarySide(row)).toBe("server");
});

test("(0.2.0-dev.33.2) one Mods change at a time per server: a second one meanwhile is told to wait; the lock goes on every way out", async () => {
  P.useModsActing.setState({ ids: {} });
  let release!: () => void;
  const first = P.oneAtATime("lab", () => new Promise<string>((r) => { release = () => r("done"); }), () => { throw new Error("not busy"); });
  expect(P.useModsActing.getState().ids).toEqual({ lab: true });
  // the same server: nothing runs, the page says to wait
  let waited = 0, ran = false;
  expect(await P.oneAtATime("lab", async () => { ran = true; }, () => { waited++; })).toBeUndefined();
  expect([waited, ran]).toEqual([1, false]);
  // another server is not held up
  expect(await P.oneAtATime("gtx", async () => 7, () => { waited++; })).toBe(7);
  expect(waited).toBe(1);
  release();
  expect(await first).toBe("done");
  expect(P.useModsActing.getState().ids).toEqual({});
  // a change that fails lets go too
  await expect(P.oneAtATime("lab", async () => { throw new Error("refused"); }, () => {})).rejects.toThrow("refused");
  expect(P.useModsActing.getState().ids).toEqual({});
  expect(await P.oneAtATime("lab", async () => false, () => {})).toBe(false);
});
