// (0.2.0-dev.33.12, HTR O2) A gameplay mod added together with its settingsFor companion ("The Worst Map Mod" and "The
// Worst Map Mod - Optional Kiln Settings") is one entry in the list since 33.9 (#317), so its toast names it once and
// says "And its Kiln settings." (src/shell/addWords.ts: companionPairs, pairLine, and the titles taking the pairs).
import { expect, test } from "bun:test";
import type { AddReport, AddedMod, LibraryEntry, LibraryVersion, ModKind, ProfileMod } from "../src/api/commands";

const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};
const { addTitle, companionPairs, deckAddTitle, loadPairs, pairLine, withoutCompanions } = await import("../src/shell/addWords");

const mod = (kind: ModKind, id: string, name: string, version: string): AddedMod => ({ kind, id, version, hash: `h-${id}-${version}`, name });
const pm = (m: AddedMod): ProfileMod => ({ id: m.id, version: m.version, hash: m.hash, enabled: true });
type R = Pick<AddReport, "added" | "changes">;
const add = (...xs: [AddedMod, ProfileMod | null][]): R => ({ added: xs.map(([m]) => m), changes: xs.map(([m, before]) => ({ kind: m.kind, before, after: pm(m) })) });
const ver = (m: AddedMod, settingsFor?: { engine: ModKind; id: string }): LibraryVersion =>
  ({ version: m.version, hash: m.hash, folder: "", imported: "", side: null, clients: null, size: 0, source: null, manifestId: null, ...(settingsFor ? { settingsFor } : {}) }) as LibraryVersion;
const entry = (m: AddedMod, ...versions: LibraryVersion[]): LibraryEntry => ({ kind: m.kind, id: m.id, name: m.name, versions });

const map1 = mod("greeneye", "worst-map", "The Worst Map Mod", "1.0.0"), map2 = mod("greeneye", "worst-map", "The Worst Map Mod", "2.0.0");
const mapKiln = mod("kiln", "worst-map-kiln", "The Worst Map Mod - Optional Kiln Settings", "2.0.0");
const qd = mod("greeneye", "quick-deposit", "Quick Deposit", "1.1.0");
const qdKiln = mod("kiln", "quick-deposit-kiln", "Quick Deposit - Optional Kiln Settings", "1.1.0");
const owl = mod("kiln", "night-owl", "Night Owl", "1.3.0");
const lib: LibraryEntry[] = [
  entry(map2, ver(map2), ver(map1)),
  entry(mapKiln, ver(mapKiln, { engine: "greeneye", id: "worst-map" })),
  entry(qd, ver(qd)),
  entry(qdKiln, ver(qdKiln, { engine: "greeneye", id: "quick-deposit" })),
  entry(owl, ver(owl)),
];

test("HTR's toast: an update of a mod and its Kiln settings names the mod once", () => {
  const r = add([map2, pm(map1)], [mapKiln, null]);
  const pairs = companionPairs(r.added, lib);
  expect([...pairs]).toEqual([["kiln/worst-map-kiln", "greeneye/worst-map"]]);
  expect(addTitle(r)).toBe("Added The Worst Map Mod - Optional Kiln Settings, updated The Worst Map Mod");
  expect(addTitle(r, pairs)).toBe("Updated The Worst Map Mod: 1.0.0 → 2.0.0");
  expect(pairLine(r.added, pairs)).toBe("And its Kiln settings.");
  expect(deckAddTitle(r, pairs)).toBe("Updated The Worst Map Mod: 1.0.0 → 2.0.0");
  expect(withoutCompanions(r.added, pairs)).toEqual([map2]);
  // both updated (the screenshot: "Updated Quick Deposit and Quick Deposit - Optional Kiln Settings")
  const both = add([qd, pm({ ...qd, version: "1.0.0", hash: "old" })], [qdKiln, pm({ ...qdKiln, version: "1.0.0", hash: "old-k" })]);
  expect(addTitle(both)).toBe("Updated Quick Deposit and Quick Deposit - Optional Kiln Settings");
  expect(addTitle(both, companionPairs(both.added, lib))).toBe("Updated Quick Deposit: 1.0.0 → 1.1.0");
});

test("two pairs in one add: both named once, 'their' settings", () => {
  const r = add([map2, null], [mapKiln, null], [qd, null], [qdKiln, null]);
  const pairs = companionPairs(r.added, lib);
  expect(pairs.size).toBe(2);
  expect(addTitle(r, pairs)).toBe("Added The Worst Map Mod and Quick Deposit");
  expect(pairLine(r.added, pairs)).toBe("And their Kiln settings.");
  expect(deckAddTitle(r, pairs)).toBe("Added 2 mods");
});

test("a pair with another mod: the settings line says whose", () => {
  const r = add([map2, null], [mapKiln, null], [owl, null]);
  const pairs = companionPairs(r.added, lib);
  expect(addTitle(r, pairs)).toBe("Added The Worst Map Mod and Night Owl");
  expect(pairLine(r.added, pairs)).toBe("And the Kiln settings of The Worst Map Mod.");
});

test("a companion without its gameplay mod in the add is named as itself", () => {
  const r = add([mapKiln, null], [owl, null]);
  const pairs = companionPairs(r.added, lib);
  expect(pairs.size).toBe(0);
  expect(addTitle(r, pairs)).toBe("Added The Worst Map Mod - Optional Kiln Settings and Night Owl");
  expect(pairLine(r.added, pairs)).toBe("");
  // nothing known of the Library: no pairs
  expect(companionPairs(add([map2, null], [mapKiln, null]).added, undefined).size).toBe(0);
});

test("a version not in the Library list yet takes settingsFor from another version of the companion", () => {
  const newer = mod("kiln", "worst-map-kiln", "The Worst Map Mod - Optional Kiln Settings", "2.1.0");
  expect(companionPairs([map2, newer], lib).get("kiln/worst-map-kiln")).toBe("greeneye/worst-map");
});

test("two settings packages naming each other never both vanish", () => {
  const a = mod("kiln", "a-settings", "A settings", "1.0.0"), b = mod("kiln", "b-settings", "B settings", "1.0.0");
  const l = [entry(a, ver(a, { engine: "kiln", id: "b-settings" })), entry(b, ver(b, { engine: "kiln", id: "a-settings" }))];
  const pairs = companionPairs([a, b], l);
  expect(pairs.size).toBe(1);
  expect(withoutCompanions([a, b], pairs).length).toBe(1);
});

test("loadPairs reads the Library only when a pair is possible, and an unreadable Library is no pairs", async () => {
  let reads = 0;
  const load = async () => { reads++; return lib; };
  expect((await loadPairs([map2], load)).size).toBe(0);
  expect((await loadPairs([map2, qd], load)).size).toBe(0); // no Kiln mod among them
  expect(reads).toBe(0);
  expect((await loadPairs([map2, mapKiln], load)).size).toBe(1);
  expect(reads).toBe(1);
  expect((await loadPairs([map2, mapKiln], async () => { throw new Error("ipc"); })).size).toBe(0);
});
