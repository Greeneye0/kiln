// Update marks on a server's Mods page (0.2.0-dev.33.2, src/pages/servers/serverModUpdates.ts): the version order the
// update check uses, the server's mods mapped onto the check (through their Library entries, once each), what a server
// mod's mark offers (a newer version already in the Library, or one only online), and which servers the launcher can
// update itself.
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

describe("version order (kiln_manage::bundle::compare_versions)", () => {
  test("semantic versions by precedence, numbers by value", () => {
    expect(U.versionOrder("0.2.10", "0.2.9")).toBe(1);
    expect(U.versionOrder("1.0.0", "1.0.0-beta.2")).toBe(1);
    expect(U.versionOrder("1.0.0-beta.10", "1.0.0-beta.2")).toBe(1);
    expect(U.versionOrder("v1.2", "1.2.0")).toBe(0);
    expect(U.versionOrder("1.2.0", "1.10.0")).toBe(-1);
  });
  test("the build's first part breaks a tie; text orders what is not a semantic version", () => {
    expect(U.versionOrder("1.0.0+20261214.abc", "1.0.0+20261201.def")).toBe(1);
    expect(U.versionOrder("1.0.0+20261214", "1.0.0")).toBe(1);
    expect(U.versionOrder("1.0b", "1.0a")).toBe(1);
    expect(U.versionOrder("2024-07", "2024-11")).toBe(-1);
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
    const mods = [mod("lamps", "1.0.0"), mod("lamps", "1.0.0", { folder: "lamps.kiln", folderConflict: true }), mod("lamps", "2.0.0", { kind: "native" }),
      mod("tide", "2.0.0", { kind: null }), mod("by-hand", "0.1.0", { source: null })];
    const { targets, entries, unchecked } = U.checkTargets(mods, lib);
    expect(targets.map((x) => x.entry && `${x.entry.kind}/${x.entry.id}`)).toEqual(["kiln/lamps", "kiln/lamps", "native/lamps", "kiln/tide", null]);
    // a folder and a .kiln of one mod are checked once: the entries the check covers for this server, once each
    expect(entries.map((e) => `${e.kind}/${e.id}`)).toEqual(["kiln/lamps", "native/lamps", "kiln/tide"]);
    expect(unchecked.map((m) => m.id)).toEqual(["by-hand"]);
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
    // a copy the order puts after the Library's: no word on it
    expect(U.serverModUpdate(mod("nx", "Zebra build", { source: null }), e, report(s))).toBeNull();
  });
  test("no Library entry, or no version: no mark", () => {
    expect(U.serverModUpdate(mod("x", "1.0.0"), null, report())).toBeNull();
    expect(U.serverModUpdate(mod("x", null), entry("x", [ver("2.0.0")]), report())).toBeNull();
  });
  test("the mark's Update ref is the Library version's", () => {
    expect(U.updateRef(entry("tide", []), ver("2.1.0"))).toEqual({ kind: "kiln", id: "tide", version: "2.1.0", hash: "kdh1:2.1.0" });
    expect(U.markCount([null, { from: "1", library: null, online: null, to: "2" }, null])).toBe(1);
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
