// Update marks on a server's Mods page (0.2.0-dev.33.2, src/pages/servers/serverModUpdates.ts): "newer" as the update
// check decides an update, the server's mods mapped onto the check (through the Library entry each is the same mod as, by
// id and source, once each), what a server mod's mark offers (a newer version already in the Library, or one only
// online), the facts' "Up to date", and which servers the launcher can update itself.
import { describe, expect, test } from "bun:test";
import type { LibraryEntry, LibraryVersion, ServerMod } from "../src/api/commands";
import type { CheckReport, ModUpdateStatus } from "../src/api/updates";

const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};
const U = await import("../src/pages/servers/serverModUpdates");

const ver = (version: string, extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version, hash: `kdh1:${version}`, folder: version, imported: "2026-12-14T00:00:00Z", side: "server", clients: null, size: 1, source: null, manifestId: null, manifest: null, ...extra,
});
const entry = (id: string, versions: LibraryVersion[], kind: LibraryEntry["kind"] = "kiln"): LibraryEntry => ({ kind, id, name: id.toUpperCase(), versions });
const mod = (id: string, version: string | null, extra: Partial<ServerMod> = {}): ServerMod => ({
  id, version, folder: id, enabled: true, source: version ? { kind: "kiln", id, version, hash: `kdh1:${version}` } : null, clients: null, state: null, kind: "kiln", ...extra,
});
const status = (id: string, patch: Partial<ModUpdateStatus>, kind: LibraryEntry["kind"] = "kiln"): ModUpdateStatus => ({
  libraryRef: { kind, id, version: patch.installedVersion ?? "1.0.0", hash: "kdh1:x" }, name: id,
  source: { provider: "github", destination: `example-org/${id}`, origin: "manifest", authenticated: false },
  installedVersion: "1.0.0", candidateVersion: null, candidateIdentity: null, state: "current", compatibility: "unknown", coverage: "complete",
  checkedAt: "2026-12-14T00:00:00Z", stale: false, reason: null, pageUrl: `https://github.com/example-org/${id}/releases`, ...patch,
});
const report = (...mods: ModUpdateStatus[]): CheckReport => ({ format: 1, checkedAt: "2026-12-14T00:00:00Z", offline: true, mods });

describe("newer, as the update check decides an update (kiln_manage::updates::github_select::compare)", () => {
  test("semantic versions by precedence, numbers by value, a pre-release below its release", () => {
    expect(U.isNewer("0.2.10", "0.2.9")).toBe(true);
    expect(U.isNewer("0.2.9", "0.2.10")).toBe(false);
    expect(U.isNewer("1.0.0", "1.0.0-beta.2")).toBe(true);
    expect(U.isNewer("1.0.0-beta.2", "1.0.0")).toBe(false);
    expect(U.isNewer("1.0.0-beta.10", "1.0.0-beta.2")).toBe(true);
    expect(U.isNewer("v1.2", "1.2.0")).toBe(false);
    expect(U.isNewer("1.10.0", "1.2.0")).toBe(true);
  });
  test("build metadata does not order: the same version, never an update either way", () => {
    expect(U.isNewer("1.0.0+20261214.abc", "1.0.0+20261201.def")).toBe(false);
    expect(U.isNewer("1.0.0+20261201.def", "1.0.0+20261214.abc")).toBe(false);
    expect(U.isNewer("1.0.0+beef", "1.0.0")).toBe(false);
    expect(U.isNewer("1.0.1+a", "1.0.0+z")).toBe(true);
  });
  test("a version that is not a semantic version is never newer, and nothing is newer than it: no mark, never a downgrade", () => {
    // as text "2.0 beta" sorts after "10.0 beta", and "v3 final" after "v10 final"
    expect(U.isNewer("2.0 beta", "10.0 beta")).toBe(false);
    expect(U.isNewer("10.0 beta", "2.0 beta")).toBe(false);
    expect(U.isNewer("v3 final", "v10 final")).toBe(false);
    expect(U.isNewer("1.0b", "1.0a")).toBe(false);
    expect(U.isNewer("2.0.0", "dev")).toBe(false);
    expect(U.isNewer("dev", "1.0.0")).toBe(false);
    // a numeric pre-release part with a leading zero is no semantic version to kiln_manage::semver
    expect(U.isNewer("1.0.0-beta.02", "1.0.0-beta.1")).toBe(false);
  });
  test("a major, minor or patch above a C# int is no semantic version to kiln_manage::semver: never newer either way", () => {
    expect(U.isNewer("2147483647.0.0", "1.0.0")).toBe(true);
    expect(U.isNewer("2147483648.0.0", "1.0.0")).toBe(false);
    expect(U.isNewer("1.0.0", "1.2147483648.0")).toBe(false);
    expect(U.isNewer("v1.0.99999999999", "1.0.0")).toBe(false);
    // a pre-release number has no such limit (compare_numeric)
    expect(U.isNewer("1.0.0-99999999999", "1.0.0-9")).toBe(true);
  });
  test("newer needs both versions", () => {
    expect(U.isNewer("1.1.0", "1.0.0")).toBe(true);
    expect(U.isNewer("1.0.0", "1.0.0")).toBe(false);
    expect(U.isNewer("1.1.0", null)).toBe(false);
    expect(U.isNewer(null, "1.0.0")).toBe(false);
  });
});

describe("the server's mods mapped onto the check", () => {
  const lib = [entry("lamps", [ver("1.2.0")]), entry("lamps", [ver("3.0.0")], "native"), entry("tide", [ver("2.0.0")])];
  test("each server mod goes through its Library entry (same kind and id); one with none is not checked", () => {
    const mods = [mod("lamps", "1.0.0"), mod("lamps", "1.0.0", { folder: "lamps.kiln", folderConflict: true }),
      mod("lamps", "2.0.0", { kind: "native", source: { kind: "native", id: "lamps", version: "2.0.0", hash: "kdh1:2.0.0" } }),
      mod("tide", "2.0.0", { kind: null }), mod("by-hand", "0.1.0", { source: null })];
    const { targets, entries, unchecked } = U.checkTargets(mods, lib);
    expect(targets.map((x) => x.entry && `${x.entry.kind}/${x.entry.id}`)).toEqual(["kiln/lamps", "kiln/lamps", "native/lamps", "kiln/tide", null]);
    // a folder and a .kiln of one mod are checked once: the entries the check covers for this server, once each
    expect(entries.map((e) => `${e.kind}/${e.id}`)).toEqual(["kiln/lamps", "native/lamps", "kiln/tide"]);
    expect(unchecked.map((m) => m.id)).toEqual(["by-hand"]);
  });
  test("the same mod by id and source, never by name: a copy put there by hand counts only when its id is its manifest's own", () => {
    const hoard = entry("hoarders-helper", [ver("1.2.0")], "eml");
    const all = [...lib, hoard, entry("gone-name", [ver("1.0.0")])];
    // a copy the launcher put there: the entry its sync receipt names, whatever id the folder reads as
    expect(U.libraryMatch(all, mod("lamps-folder", "1.0.0", { source: { kind: "kiln", id: "lamps", version: "1.0.0", hash: "kdh1:1.0.0" } })).entry).toBe(lib[0]);
    // a receipt of another kind matches nothing
    expect(U.libraryMatch(all, mod("lamps", "1.0.0", { kind: "native", source: { kind: "kiln", id: "lamps", version: "1.0.0", hash: "kdh1:1.0.0" } })).entry).toBeNull();
    // by hand, a Kiln or native mod whose manifest reads: its manifest id
    expect(U.libraryMatch(all, mod("tide", "1.0.0", { source: null })).entry).toBe(lib[2]);
    expect(U.libraryMatch(all, mod("lamps", "1.0.0", { kind: "native", source: null })).entry).toBe(lib[1]);
    // by hand, an engine mod: its id is made from its folder or name, so another mod of that name could have it
    expect(U.libraryMatch(all, mod("hoarders-helper", "1.0.0", { kind: "eml", source: null }))).toEqual({ entry: null, byHand: true });
    // the launcher put it there: its receipt says which entry
    expect(U.libraryMatch(all, mod("hoarders-helper", "1.0.0", { kind: "eml", source: { kind: "eml", id: "hoarders-helper", version: "1.0.0", hash: "h" } })).entry).toBe(hoard);
    // by hand with no manifest read: named by its folder
    expect(U.libraryMatch(all, mod("gone-name", null, { source: null }))).toEqual({ entry: null, byHand: true });
    // nothing of that id in the Library
    expect(U.libraryMatch(all, mod("by-hand", "0.1.0", { source: null }))).toEqual({ entry: null, byHand: false });
    const { targets } = U.checkTargets([mod("hoarders-helper", "1.0.0", { kind: "eml", source: null })], all);
    expect(targets[0]).toMatchObject({ entry: null, byHand: true });
  });
  test("a server copy's version: its own, else the Library version it came from", () => {
    expect(U.serverVersion(mod("lamps", "1.0.0"), lib[0])).toBe("1.0.0");
    expect(U.serverVersion({ version: null, source: { kind: "kiln", id: "lamps", version: "", hash: "kdh1:1.2.0" } }, lib[0])).toBe("1.2.0");
    expect(U.serverVersion({ version: null, source: { kind: "kiln", id: "lamps", version: "0.9.0", hash: "kdh1:gone" } }, lib[0])).toBe("0.9.0");
    expect(U.serverVersion({ version: null, source: null }, lib[0])).toBeNull();
  });
  test("the copy that counts is the one that loads", () => {
    const pkg = mod("lamps", "9.0.0", { folder: "lamps.kiln", folderConflict: true });
    const off = mod("lamps", "8.0.0", { enabled: false });
    expect(U.servingCopy([pkg, off])).toBe(off);
    expect(U.servingCopy([pkg, off, mod("lamps", "1.0.0")])?.version).toBe("1.0.0");
    expect(U.servingCopy([])).toBeUndefined();
  });
});

describe("a server mod's mark", () => {
  test("the Library has a newer version: Update puts it on (the check said current: it is the one online too)", () => {
    const e = entry("tide", [ver("2.1.0"), ver("2.0.0")]);
    const m = U.serverModUpdate(mod("tide", "2.0.0"), e, report(status("tide", { installedVersion: "2.1.0", candidateVersion: "2.1.0", state: "current" })));
    expect(m).toEqual({ from: "2.0.0", library: e.versions[0], online: null, to: "2.1.0" });
  });
  test("a newer version only online: the main list's notice, with the Library's newer one when it has one", () => {
    const s = status("lamps", { installedVersion: "1.2.0", candidateVersion: "1.3.0", state: "available" });
    const e = entry("lamps", [ver("1.2.0"), ver("1.0.0")]);
    expect(U.serverModUpdate(mod("lamps", "1.2.0"), e, report(s))).toEqual({ from: "1.2.0", library: null, online: s, to: "1.3.0" });
    expect(U.serverModUpdate(mod("lamps", "1.0.0"), e, report(s))).toEqual({ from: "1.0.0", library: e.versions[0], online: s, to: "1.3.0" });
    // a stale answer still marks it (its words say stale), as on the main list
    const stale = { ...s, stale: true, reason: "network" as const };
    expect(U.serverModUpdate(mod("lamps", "1.2.0"), e, report(stale))?.online).toBe(stale);
  });
  test("up to date, or ahead: no mark", () => {
    const e = entry("tide", [ver("2.0.0")]);
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, report(status("tide", { installedVersion: "2.0.0", candidateVersion: "2.0.0", state: "current" })))).toBeNull();
    // the server already has what the check found
    expect(U.serverModUpdate(mod("tide", "2.1.0", { source: null }), e, report(status("tide", { installedVersion: "2.0.0", candidateVersion: "2.1.0", state: "available" })))).toBeNull();
    // no answer yet, no source, or a check that could not tell
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, undefined)).toBeNull();
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, report(status("tide", { state: "unsupported", source: null })))).toBeNull();
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, report(status("tide", { state: "unknown", reason: "network" })))).toBeNull();
  });
  test("a candidate the Library already has is the Library's to offer", () => {
    const e = entry("lamps", [ver("1.3.0"), ver("1.2.0")]);
    // an answer from before the player got 1.3.0 into the Library
    const m = U.serverModUpdate(mod("lamps", "1.2.0"), e, report(status("lamps", { installedVersion: "1.2.0", candidateVersion: "1.3.0", state: "available" })));
    expect(m?.online).toBeNull();
    expect(m?.library?.version).toBe("1.3.0");
  });
  test("a new upload of the version the Library has: the main list's notice (the Library has the number, not the new bytes)", () => {
    const e = entry("lamps", [ver("1.2.0")]);
    const s = status("lamps", { installedVersion: "1.2.0", candidateVersion: "1.2.0", state: "new-upload", libraryRef: { kind: "kiln", id: "lamps", version: "1.2.0", hash: "kdh1:1.2.0" } });
    expect(U.serverModUpdate(mod("lamps", "1.2.0"), e, report(s))).toEqual({ from: "1.2.0", library: null, online: s, to: "1.2.0" });
    // a server copy behind it gets the notice too (as the main list's row behind it does), with the Library's newer one
    const behind = U.serverModUpdate(mod("lamps", "1.1.0"), e, report(s));
    expect(behind?.online).toBe(s);
    expect(behind?.library?.version).toBe("1.2.0");
    // the facts never say "Up to date" for it
    expect(U.upToDate(s, mod("lamps", "1.2.0"), "1.2.0", e)).toBe(false);
    // a later version in the Library than the re-uploaded one: the Library's to offer
    expect(U.serverModUpdate(mod("lamps", "1.2.0"), entry("lamps", [ver("1.3.0"), ver("1.2.0")]), report(s))?.online).toBeNull();
  });
  test("a version made for the game client only is no update for a server", () => {
    const e = entry("tide", [ver("2.1.0", { side: "client" }), ver("2.0.0")]);
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, report())).toBeNull();
    expect(U.serverModUpdate(mod("tide", "2.0.0"), entry("tide", [ver("2.1.0", { side: "both" }), ver("2.0.0")]), report())?.library?.version).toBe("2.1.0");
  });
  test("a version kept for a roll back is not offered; the server's own copy never is", () => {
    const e = entry("tide", [ver("2.0.0"), ver("2.1.0", { kept: { replacedBy: "2.0.0" } as unknown as LibraryVersion["kept"] })]);
    expect(U.serverModUpdate(mod("tide", "2.0.0"), e, report())).toBeNull();
    // a copy with the Library version's hash is that version, whatever its manifest says
    const same = mod("tide", "1.0.0", { source: { kind: "kiln", id: "tide", version: "2.0.0", hash: "kdh1:2.0.0" } });
    expect(U.serverModUpdate(same, entry("tide", [ver("2.0.0")]), report())).toBeNull();
  });
  test("versions that are not semantic versions: a server copy at the Library's checked version takes the check's word", () => {
    const e = entry("nx", [ver("June build")]);
    const s = status("nx", { installedVersion: "June build", candidateVersion: "July build", state: "available", source: { provider: "nexus", destination: "enshrouded/1/2", origin: "receipt", authenticated: true } });
    expect(U.serverModUpdate(mod("nx", "June build"), e, report(s))?.online).toBe(s);
    // any other copy can't be ordered against it: no mark, whichever way text would sort it
    expect(U.serverModUpdate(mod("nx", "Zebra build", { source: null }), e, report(s))).toBeNull();
    expect(U.serverModUpdate(mod("nx", "April build", { source: null }), e, report(s))).toBeNull();
    // ... unless it is the very copy the check looked at
    const sHash = { ...s, libraryRef: { ...s.libraryRef, hash: "kdh1:June build" } };
    expect(U.serverModUpdate(mod("nx", "Main file", { source: { kind: "kiln", id: "nx", version: "June build", hash: "kdh1:June build" } }), e, report(sHash))?.online).toBe(sHash);
  });
  test("an unparsable Library version is never offered over the server's, nor the server's under it", () => {
    expect(U.serverModUpdate(mod("odd", "10.0 beta", { source: null }), entry("odd", [ver("2.0 beta")]), report())).toBeNull();
    expect(U.serverModUpdate(mod("odd", "1.0.0", { source: null }), entry("odd", [ver("dev")]), report())).toBeNull();
    expect(U.serverModUpdate(mod("odd", "1.0.0+20261214", { source: null }), entry("odd", [ver("1.0.0+20261201")]), report())).toBeNull();
    expect(U.serverModUpdate(mod("odd", "1.0.0+20261201", { source: null }), entry("odd", [ver("1.0.0+20261214")]), report())).toBeNull();
  });
  test("Nexus Mods numbers its uploads its own way: the server copy is held against the Library copy the check looked at", () => {
    // the receipt's version ("v2 final") is not the manifest's ("2.0.0"), as the main list's row notice reads it
    const e = entry("nx", [ver("2.0.0")]);
    const s = status("nx", { installedVersion: "v2 final", candidateVersion: "v3 final", state: "available",
      libraryRef: { kind: "kiln", id: "nx", version: "2.0.0", hash: "kdh1:2.0.0" }, source: { provider: "nexus", destination: "enshrouded/1/2", origin: "receipt", authenticated: true } });
    expect(U.serverModUpdate(mod("nx", "2.0.0"), e, report(s))?.online).toBe(s);
    expect(U.serverModUpdate(mod("nx", "1.5.0", { source: null }), e, report(s))?.online).toBe(s);
    // a server copy after the Library's: the check said nothing about it
    expect(U.serverModUpdate(mod("nx", "2.1.0", { source: null }), e, report(s))).toBeNull();
    // a candidate that is not a semantic version, with a newer version in the Library too: both
    const m = U.serverModUpdate(mod("nx", "1.5.0", { source: null }), e, report(s));
    expect(m?.library?.version).toBe("2.0.0");
    expect(m?.to).toBe("v3 final");
  });
  test("no Library entry, or no version: no mark", () => {
    expect(U.serverModUpdate(mod("x", "1.0.0"), null, report())).toBeNull();
    expect(U.serverModUpdate(mod("x", null), entry("x", [ver("2.0.0")]), report())).toBeNull();
  });
  test("the page's count", () => {
    expect(U.markCount([null, { from: "1", library: null, online: null, to: "2" }, null])).toBe(1);
  });
});

describe("the facts' Updates line with no mark: up to date only when the check's answer covers the server's copy", () => {
  const e = entry("tide", [ver("2.0.0")]);
  test("the check found nothing newer than the Library's copy: a server copy at or after it is up to date", () => {
    const s = status("tide", { installedVersion: "2.0.0", candidateVersion: "2.0.0", state: "current" });
    expect(U.upToDate(s, mod("tide", "2.0.0"), "2.0.0", e)).toBe(true);
    expect(U.upToDate(s, mod("tide", "2.1.0", { source: null }), "2.1.0", e)).toBe(true);
    // stale: never up to date
    expect(U.upToDate({ ...s, stale: true }, mod("tide", "2.0.0"), "2.0.0", e)).toBe(false);
    // a copy that can't be ordered against it: unknown, not "up to date"
    expect(U.upToDate(s, mod("tide", "dev", { source: null }), "dev", e)).toBe(false);
  });
  test("a newer version is out: up to date only when the server already has it", () => {
    const s = status("tide", { installedVersion: "2.0.0", candidateVersion: "2.1.0", state: "available" });
    expect(U.upToDate(s, mod("tide", "2.1.0", { source: null }), "2.1.0", e)).toBe(true);
    expect(U.upToDate(s, mod("tide", "2.2.0", { source: null }), "2.2.0", e)).toBe(true);
    const nx = status("tide", { installedVersion: "June build", candidateVersion: "July build", state: "available",
      libraryRef: { kind: "kiln", id: "tide", version: "2.0.0", hash: "kdh1:2.0.0" } });
    // the server's copy is after the Library's, the candidate free text: can't tell
    expect(U.upToDate(nx, mod("tide", "2.1.0", { source: null }), "2.1.0", e)).toBe(false);
  });
  test("could not tell, or no source: never up to date", () => {
    expect(U.upToDate(status("tide", { state: "unknown", reason: "network" }), mod("tide", "2.0.0"), "2.0.0", e)).toBe(false);
    expect(U.upToDate(status("tide", { state: "unsupported", source: null }), mod("tide", "2.0.0"), "2.0.0", e)).toBe(false);
  });
});

test("which servers the launcher updates itself: a folder here or through a shared path, a rented one; not one over SSH", () => {
  expect(U.updateBlock({ kind: "local", runner: "kilnctl" })).toBeNull();
  expect(U.updateBlock({ kind: "local", runner: "windows" })).toBeNull();
  expect(U.updateBlock({ kind: "local", runner: "rented" })).toBeNull();
  expect(U.updateBlock({ kind: "remote", runner: "remote" })).toBe("remote");
  expect(U.updateBlock({ kind: "local", runner: "remote" })).toBe("remote");
  expect(U.updateBlock(undefined)).toBeNull();
});
