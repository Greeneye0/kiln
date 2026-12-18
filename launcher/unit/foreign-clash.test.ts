import { expect, test } from "bun:test";
import type { AcknowledgedClash, ClashMod, ForeignClash, ForeignClashes, Profile, ProfileMod } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { chainMockHandlers } from "../src/api/mockChain";
import { acknowledgedLabel, clashLines, engineManagedLines, hiddenClashCount, hiddenClashesEmpty, legacyHotKeys, normalizeClashPair, partitionClashes, placeWords } from "../src/shell/foreignClash";

const entry: ProfileMod = { id: "x", version: "1.0.0", hash: "kdh1:a", enabled: true };
const sf = (id: string, name = id, on: boolean | null = true, version?: string): ClashMod => ({ kind: "shroudforge", id, name, modules: [`${id}.dll`], on, ...(version !== undefined ? { version } : {}) });
const row = (id: string, name: string, on = true, inProfile = true, version = "1.0.0") => ({ kind: "shroudforge" as const, id, name, version, on, entry: inProfile ? { ...entry, id, version, enabled: on } : null });

// the report that asked for it: Transmogrification Station's jump on ui/NativeTextLine, which Building Tools' menu looks for
const transmog: ForeignClash = {
  key: "shroudforge:building-tools|shroudforge:transmog-station", a: sf("transmog-station"), b: sf("building-tools"), how: "needs",
  places: [
    { how: "needs", rva: "0xb23c60", symbol: "ui/NativeTextLine", scan: "UI_BEGIN_TEXT", feature: "its menu (required)" },
    { how: "function", rva: "0x2dbe24", symbol: null },
  ],
};
const report = (...clashes: ForeignClash[]): ForeignClashes => ({ session: "2026-12-03T00:29:06Z", clashes, curated: [], off: [] });

test("a sigdb symbol in words: its area, else its name, else the same game code", () => {
  expect(placeWords("ui/NativeTextLine")).toBe("the game's menu and on-screen text code (ui/NativeTextLine)");
  expect(placeWords("items/InventoryRemoveItems")).toBe("the game's item and inventory code (items/InventoryRemoveItems)");
  expect(placeWords("labbot/Thing")).toBe("the game function labbot/Thing");
  expect(placeWords("NoArea")).toBe("the game function NoArea");
  expect(placeWords("toString/x")).toBe("the game function toString/x");
  expect(placeWords(null)).toBe("the same game code");
  expect(placeWords("")).toBe("the same game code");
});

test("both mods named as the Mods list shows them, the feature that stays off, and both switches", () => {
  const rows = [row("transmog-station", "Transmogrification Station", true, true, "1.2.0"), row("building-tools", "Building Tools", true, true, "0.35.3")];
  expect(clashLines(report(transmog), rows)).toEqual([{
    key: transmog.key,
    text: "Transmogrification Station changes game code that Building Tools looks for when it starts (the game's menu and on-screen text code (ui/NativeTextLine)). This may stop part of Building Tools from working: its menu (required).",
    off: [{ kind: "shroudforge", id: "transmog-station", name: "Transmogrification Station" }, { kind: "shroudforge", id: "building-tools", name: "Building Tools" }],
    pair: {
      key: "shroudforge:building-tools|shroudforge:transmog-station",
      aId: "shroudforge:building-tools",
      aVersion: "0.35.3",
      bId: "shroudforge:transmog-station",
      bVersion: "1.2.0",
    },
  }]);
});

test("the same bytes, one function, no symbol, no feature", () => {
  const dll = (name: string): ClashMod => ({ kind: null, id: null, name, modules: [name], on: null });
  const bytes: ForeignClash = { key: "dll:a.dll|dll:b.dll", a: dll("a.dll"), b: dll("b.dll"), how: "bytes", places: [{ how: "bytes", rva: "0x5005", symbol: "combat/RegenAdd" }] };
  const fn: ForeignClash = { ...transmog, how: "function", places: [transmog.places[1]] };
  const needs: ForeignClash = { ...transmog, places: [{ how: "needs", rva: "0x1", symbol: null }] };
  expect(clashLines(report(bytes, fn, needs), []).map((l) => [l.text, l.off.length])).toEqual([
    ["a.dll and b.dll both change the same bytes of the game's combat code (combat/RegenAdd): their changes may overwrite each other, though mods that chain their hooks can still work together.", 0],
    ["transmog-station and building-tools both change the same game code. Their changes may affect each other, though they can still work together.", 0],
    ["transmog-station changes game code that building-tools looks for when it starts (the same game code). This may stop part of building-tools from working.", 0],
  ]);
});

test("switched off since that start, or off in the backend's view: the pair is gone; a side the profile lacks has no switch", () => {
  expect(clashLines(report(transmog), [row("transmog-station", "T", false), row("building-tools", "B")])).toEqual([]);
  expect(clashLines(report({ ...transmog, b: sf("building-tools", "building-tools", false) }), [])).toEqual([]);
  const lines = clashLines(report(transmog), [row("transmog-station", "T", true, false), row("building-tools", "B")]);
  expect(lines.map((l) => l.off.map((o) => o.id))).toEqual([["building-tools"]]);
  expect(clashLines(null, [])).toEqual([]);
  expect(clashLines(undefined, [])).toEqual([]);
  expect(clashLines(report(), [])).toEqual([]);
});

test("an unattributed profile side never borrows the current profile's switch", () => {
  const other = { ...transmog, a: sf("transmog-station", "Other copy", null) };
  const lines = clashLines(report(other), [row("transmog-station", "Current copy"), row("building-tools", "Building Tools")]);
  expect(lines[0].off.map((m) => m.id)).toEqual(["building-tools"]);
  expect(lines[0].text).toContain("Other copy");
});

test("acknowledged pair suppresses warning order-independently and re-shows when either version changes or a third clash appears", () => {
  const rows = [
    row("transmog-station", "Transmogrification Station", true, true, "1.2.0"),
    row("building-tools", "Building Tools", true, true, "0.35.3"),
    row("quiver", "Quiver & Spellbook", true, true, "0.9.0"),
  ];
  const ack = normalizeClashPair("shroudforge:transmog-station", "1.2.0", "shroudforge:building-tools", "0.35.3");
  expect(ack).toEqual(normalizeClashPair("shroudforge:building-tools", "0.35.3", "shroudforge:transmog-station", "1.2.0"));

  // Exact match suppresses the pair
  const r: ForeignClashes = { ...report(transmog), acknowledged: [ack] };
  const part = partitionClashes(r, rows);
  expect(part.lines).toEqual([]);
  expect(part.suppressed.map((s) => s.key)).toEqual([transmog.key]);
  expect(clashLines(r, rows)).toEqual([]);

  // Updating either mod's version automatically re-shows the warning
  const rowsUpdatedA = [
    row("transmog-station", "Transmogrification Station", true, true, "1.3.0"),
    row("building-tools", "Building Tools", true, true, "0.35.3"),
  ];
  expect(clashLines(r, rowsUpdatedA).map((l) => l.key)).toEqual([transmog.key]);

  const rowsUpdatedB = [
    row("transmog-station", "Transmogrification Station", true, true, "1.2.0"),
    row("building-tools", "Building Tools", true, true, "0.36.0"),
  ];
  expect(clashLines(r, rowsUpdatedB).map((l) => l.key)).toEqual([transmog.key]);

  // A third mod clashing still shows while the acknowledged pair stays suppressed
  const secondClash: ForeignClash = {
    key: "shroudforge:building-tools|shroudforge:quiver",
    a: sf("quiver", "Quiver & Spellbook", true, "0.9.0"),
    b: sf("building-tools", "Building Tools", true, "0.35.3"),
    how: "function",
    places: [{ how: "function", rva: "0x3000", symbol: null }],
  };
  const both = partitionClashes({ ...report(transmog, secondClash), acknowledged: [ack] }, rows);
  expect(both.lines.map((l) => l.key)).toEqual([secondClash.key]);
  expect(both.suppressed.map((l) => l.key)).toEqual([transmog.key]);
});

test("acknowledgedLabel uses display names from rows or clashes and falls back to stripped ids", () => {
  const rows = [row("building-tools", "Building Tools", true, true, "0.35.3")];
  const ack: AcknowledgedClash = {
    key: "dll:foo.dll|shroudforge:building-tools",
    aId: "dll:foo.dll",
    aVersion: "",
    bId: "shroudforge:building-tools",
    bVersion: "0.35.3",
  };
  expect(acknowledgedLabel(ack, rows, [])).toEqual({
    aName: "foo.dll",
    aVersion: "",
    bName: "Building Tools",
    bVersion: "0.35.3",
  });
});

test("mock chain handlers round-trip foreign_clash_ack, unack, and clear", () => {
  const p: Profile = {
    format: 1, id: "p1", name: "P1", created: "", updated: "", generation: 1, notes: "",
    mods: emptyMods(), dropins: [], dataDir: "shared", server: null,
  };
  const handlers = chainMockHandlers({
    profiles: new Map([["p1", p]]),
    library: [],
    reject: (code, message) => { throw new Error(`${code}: ${message}`); },
  });
  const acked = handlers.foreign_clash_ack({
    profileId: "p1", aId: "shroudforge:b", aVersion: "2.0", bId: "eml:a", bVersion: "1.0",
  }) as AcknowledgedClash[];
  expect(acked).toEqual([{
    key: "eml:a|shroudforge:b", aId: "eml:a", aVersion: "1.0", bId: "shroudforge:b", bVersion: "2.0",
  }]);
  expect((handlers.foreign_clashes({ profileId: "p1" }) as ForeignClashes).acknowledged).toEqual(acked);
  expect(handlers.foreign_clash_unack({ profileId: "p1", key: "eml:a|shroudforge:b" })).toEqual([]);
  handlers.foreign_clash_ack({ profileId: "p1", aId: "eml:a", aVersion: "1.0", bId: "shroudforge:b", bVersion: "2.0" });
  handlers.foreign_clash_ack_clear({ profileId: "p1" });
  expect((handlers.foreign_clashes({ profileId: "p1" }) as ForeignClashes).acknowledged).toEqual([]);
});

test("version transitions None/empty <-> version and 3-way pairwise clashes", () => {
  const dllA: ClashMod = { kind: null, id: null, name: "a.dll", modules: ["a.dll"], on: null, version: null };
  const modB = sf("b-mod", "Mod B", true, "1.0.0");
  const modC = sf("c-mod", "Mod C", true, "2.0.0");
  const ab: ForeignClash = {
    key: "dll:a.dll|shroudforge:b-mod",
    a: dllA,
    b: modB,
    how: "bytes",
    places: [{ how: "bytes", rva: "0x1000", symbol: null }],
  };
  const ac: ForeignClash = {
    key: "dll:a.dll|shroudforge:c-mod",
    a: dllA,
    b: modC,
    how: "bytes",
    places: [{ how: "bytes", rva: "0x1010", symbol: null }],
  };
  const bc: ForeignClash = {
    key: "shroudforge:b-mod|shroudforge:c-mod",
    a: modB,
    b: modC,
    how: "function",
    places: [{ how: "function", rva: "0x2000", symbol: null }],
  };

  // Acknowledge dllA (no version) + modB (1.0.0)
  const ackEmpty = normalizeClashPair("DLL:a.dll", undefined, "ShroudForge:b-mod", "1.0.0");
  expect(ackEmpty.aVersion).toBe("");
  expect(ackEmpty.bVersion).toBe("1.0.0");

  // None vs "" matches; only (A, B) is suppressed while (A, C) and (B, C) remain visible
  const threeWay = partitionClashes(
    { ...report(ab, ac, bc), acknowledged: [ackEmpty] },
    [row("b-mod", "Mod B", true, true, "1.0.0"), row("c-mod", "Mod C", true, true, "2.0.0")],
  );
  expect(threeWay.suppressed.map((s) => s.key)).toEqual([ab.key]);
  expect(threeWay.lines.map((l) => l.key)).toEqual([ac.key, bc.key]);

  // Transition None -> Some("0.5.0") on dllA re-shows (A, B)
  const abWithVer: ForeignClash = { ...ab, a: { ...dllA, version: "0.5.0" } };
  expect(clashLines({ ...report(abWithVer), acknowledged: [ackEmpty] }, [row("b-mod", "Mod B", true, true, "1.0.0")]).map((l) => l.key)).toEqual([ab.key]);

  // Transition Some("1.0.0") -> None (or "") on modB re-shows (A, B)
  const abNoBVer: ForeignClash = { ...ab, b: { ...modB, version: null } };
  expect(clashLines({ ...report(abNoBVer), acknowledged: [ackEmpty] }, []).map((l) => l.key)).toEqual([ab.key]);
  const abEmptyBVer: ForeignClash = { ...ab, b: { ...modB, version: "" } };
  expect(clashLines({ ...report(abEmptyBVer), acknowledged: [ackEmpty] }, []).map((l) => l.key)).toEqual([ab.key]);
});

test("mock chain handlers isolate per instance, validate pair sides, and accept reversed unack keys", () => {
  const mk = (id: string) => {
    const p: Profile = {
      format: 1, id, name: id, created: "", updated: "", generation: 1, notes: "",
      mods: emptyMods(), dropins: [], dataDir: "shared", server: null,
    };
    return chainMockHandlers({
      profiles: new Map([[id, p]]),
      library: [],
      reject: (code, message) => { throw new Error(`${code}: ${message}`); },
    });
  };
  const h1 = mk("p1");
  const h2 = mk("p1");
  h1.foreign_clash_ack({ profileId: "p1", aId: "eml:a", aVersion: "1.0", bId: "shroudforge:b", bVersion: "2.0" });
  expect((h2.foreign_clashes({ profileId: "p1" }) as ForeignClashes).acknowledged).toEqual([]);
  expect(() => h1.foreign_clash_ack({ profileId: "p1", aId: "EML:a", aVersion: "1.0", bId: "eml:a", bVersion: "2.0" })).toThrow();
  expect(() => h1.foreign_clash_ack({ profileId: "p1", aId: "", aVersion: "1.0", bId: "eml:b", bVersion: "2.0" })).toThrow();
  // Reversed key unacks the sorted pair
  expect(h1.foreign_clash_unack({ profileId: "p1", key: "shroudforge:b|eml:a" })).toEqual([]);
});

// kiln#343: two Greeneye mods on one game function, no byte in common, both mod.json files "kilnSharedFunctions": "engine"
const ge = (id: string, name: string, on: boolean | null = null, engineManaged = true): ClashMod => ({ kind: "greeneye", id, name, modules: [`${id}.dll`], on, version: "1.4.0", engineManaged });
const left: ForeignClash = {
  key: "greeneye:air-time|greeneye:town-portals", a: ge("air-time", "Air Time"), b: ge("town-portals", "Town Portals"), how: "function",
  places: [{ how: "function", rva: "0x2dbe24", symbol: "ui/PortalList" }],
};
const geRow = (id: string, name: string, on = true) => ({ kind: "greeneye" as const, id, name, version: "1.4.0", on, entry: { ...entry, id, enabled: on } });

test("pairs left to their engine: read-only lines in the warnings' words, never a warning", () => {
  const r: ForeignClashes = { ...report(), engineManaged: [left] };
  expect(engineManagedLines(r, [])).toEqual([{
    key: left.key,
    text: "Air Time and Town Portals both change the game's menu and on-screen text code (ui/PortalList). Their changes may affect each other, though they can still work together.",
  }]);
  // the warnings read report.clashes only
  expect(partitionClashes(r, [])).toEqual({ lines: [], suppressed: [] });
  expect(clashLines(r, [])).toEqual([]);
  const both: ForeignClashes = { ...report(transmog), engineManaged: [left] };
  expect(clashLines(both, []).map((l) => l.key)).toEqual([transmog.key]);
  expect(engineManagedLines(both, []).map((l) => l.key)).toEqual([left.key]);
  // each mod named as the list names it (a side the profile has); a side switched off since that start: gone
  const listed: ForeignClash = { ...left, a: ge("air-time", "air-time", true) };
  expect(engineManagedLines({ ...report(), engineManaged: [listed] }, [geRow("air-time", "Air Time (dev build)")])[0].text)
    .toStartWith("Air Time (dev build) and Town Portals both change");
  expect(engineManagedLines({ ...report(), engineManaged: [listed] }, [geRow("air-time", "Air Time", false)])).toEqual([]);
  expect(engineManagedLines({ ...report(), engineManaged: [{ ...left, b: { ...left.b, on: false } }] }, [])).toEqual([]);
  // none: an older launcher's answer, no answer yet
  expect(engineManagedLines(report(transmog), [])).toEqual([]);
  expect(engineManagedLines(null, [])).toEqual([]);
  expect(engineManagedLines(undefined, [])).toEqual([]);
});

test("the hidden-warnings item counts pairs marked OK and pairs left to their engine; the dialog closes only when both are gone", () => {
  const ack = normalizeClashPair("shroudforge:transmog-station", "1.2.0", "shroudforge:building-tools", "0.35.3");
  expect(hiddenClashCount({ ...report(transmog), acknowledged: [ack], engineManaged: [left] }, [])).toBe(2);
  expect(hiddenClashCount({ ...report(), engineManaged: [left] }, [])).toBe(1);
  expect(hiddenClashCount({ ...report(), engineManaged: [{ ...left, a: { ...left.a, on: false } }] }, [])).toBe(0);
  expect(hiddenClashCount({ ...report(), acknowledged: [ack] }, [])).toBe(1);
  expect(hiddenClashCount(null, [])).toBe(0);
  const lines = engineManagedLines({ ...report(), engineManaged: [left] }, []);
  expect(hiddenClashesEmpty([], [])).toBe(true);
  expect(hiddenClashesEmpty([], lines)).toBe(false);
  expect(hiddenClashesEmpty([ack], [])).toBe(false);
});

const shadow = (id: string, pid = "46808") => `dll:greeneye/${id}/.hot/${id}.${pid}.1.dll`;
const oldPair = normalizeClashPair(shadow("town-portals"), "", shadow("air-time"), "");

test("cleanup offers only redundant Greeneye shadow copies, preserving other player choices", () => {
  const a = shadow("air-time"), b = shadow("town-portals");
  const keep = [
    // version-pinned (another start's copies: one record per key, as foreign_clash_ack writes; the same key pinned
    // beside oldPair is the next test's)
    normalizeClashPair(shadow("air-time", "7"), "1.0", shadow("town-portals", "7"), ""),
    normalizeClashPair(a, "", "greeneye:town-portals", ""),
    normalizeClashPair("greeneye:air-time", "", "greeneye:town-portals", ""),
    normalizeClashPair(a, "", shadow("other"), ""),
    normalizeClashPair(a, "", shadow("town-portals", "3"), ""),
    normalizeClashPair(a, "", b.replace(".hot/town-portals", ".hot/helper"), ""),
    normalizeClashPair(a, "", b.replace(".1.dll", ".0.dll"), ""),
    normalizeClashPair(a, "", b.replace(".1.dll", ".4294967296.dll"), ""),
    normalizeClashPair(a, "", b.replace("greeneye/", "other/"), ""),
  ];
  const r = { ...report(), acknowledged: [...keep, oldPair], engineManaged: [left] };
  expect(legacyHotKeys(r)).toEqual([oldPair.key]);
  expect(r.acknowledged).toEqual([...keep, oldPair]);
  expect(legacyHotKeys({ ...r, acknowledged: keep })).toEqual([]);
});

test("cleanup requires current ownership and never removes a dismissal matching a warning", () => {
  const r = { ...report(), acknowledged: [oldPair], engineManaged: [left] };
  expect(legacyHotKeys(undefined)).toEqual([]);
  expect(legacyHotKeys({ ...r, session: null })).toEqual([]);
  expect(legacyHotKeys({ ...r, engineManaged: [] })).toEqual([]);
  expect(legacyHotKeys({ ...r, clashes: [{ ...left, key: oldPair.key }] })).toEqual([]);
  expect(legacyHotKeys({ ...r, engineManaged: [{ ...left, a: { ...left.a, modules: ["different.dll"] } }] })).toEqual([]);
});

test("cleanup follows the dialog's engine list and the backend's removal by key (kiln#346 review)", () => {
  const r: ForeignClashes = { ...report(), acknowledged: [oldPair], engineManaged: [left] };
  // a side switched off since that start: the dialog no longer lists the pair, so nothing is offered
  const listed: ForeignClashes = { ...r, engineManaged: [{ ...left, a: ge("air-time", "Air Time", true) }] };
  expect(legacyHotKeys(listed, [geRow("air-time", "Air Time", false)])).toEqual([]);
  expect(legacyHotKeys(listed, [geRow("air-time", "Air Time")])).toEqual([oldPair.key]);
  expect(legacyHotKeys({ ...r, engineManaged: [{ ...left, b: { ...left.b, on: false } }] })).toEqual([]);
  // one key once, and never a key that also has a version-pinned record (unack removes every record of a key)
  expect(legacyHotKeys({ ...r, acknowledged: [oldPair, oldPair] })).toEqual([oldPair.key]);
  const pinned = { ...oldPair, aVersion: "1.0" };
  expect(legacyHotKeys({ ...r, acknowledged: [oldPair, pinned] })).toEqual([]);
  expect(legacyHotKeys({ ...r, acknowledged: [pinned, oldPair] })).toEqual([]);
});

test("cleanup reads mod ids as Kiln does: dots in an id, any case in the manifest", () => {
  // manifest::id_rule allows dots: hot.cpp names the copy <stem>.<pid>.<n>.dll, so the stem keeps them
  const dotted: ForeignClash = { ...left, key: "greeneye:air-time|greeneye:town.portals", b: ge("town.portals", "Town Portals") };
  const pair = normalizeClashPair(shadow("air-time"), "", shadow("town.portals"), "");
  expect(pair.bId).toBe("dll:greeneye/town.portals/.hot/town.portals.46808.1.dll");
  expect(legacyHotKeys({ ...report(), acknowledged: [pair], engineManaged: [dotted] })).toEqual([pair.key]);
  // a stem that only starts with the folder's id is another DLL
  const other = normalizeClashPair(shadow("air-time"), "", "dll:greeneye/town.portals/.hot/town.portals.x.46808.1.dll", "");
  expect(legacyHotKeys({ ...report(), acknowledged: [other], engineManaged: [dotted] })).toEqual([]);
  // an id that is no mod id (leading dot) never matches
  const dot = normalizeClashPair(shadow("air-time"), "", shadow(".town"), "");
  expect(legacyHotKeys({ ...report(), acknowledged: [dot], engineManaged: [{ ...left, key: "greeneye:.town|greeneye:air-time", b: ge(".town", "T") }] })).toEqual([]);
  // the mod's own manifest may spell its id and DLL in capitals; keys are lower case
  const caps: ForeignClash = { ...left, a: { ...ge("Air-Time", "Air Time"), modules: ["AIR-TIME.DLL"] } };
  expect(legacyHotKeys({ ...report(), acknowledged: [oldPair], engineManaged: [caps] })).toEqual([oldPair.key]);
});
