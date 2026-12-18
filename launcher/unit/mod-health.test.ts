// Mod Health's issues (kiln#344, shell/modHealth.ts): the one list Play counts and Logs' Mod Health view shows.
import { expect, test } from "bun:test";
import { healthIssues, issueLine, lastBootText, lineMessage, type HealthRow } from "../src/shell/modHealth";
import type { BootJson, BootState, LogErrors, LogGroup, StartFailure } from "../src/api/commands";

const boot = { pid: 40116, written: "2026-12-01T20:52:20Z", chain: [], errors: [] } as unknown as BootJson;
const xhl: StartFailure = { id: "xhl-vein-mining", source: "kiln", sourceName: "Kiln",
  reason: "mod xhl-vein-mining: OnLoad failed (InvalidOperationException: The XHL gameplay library failed to start (2). See kiln.log. (in OnLoad))", cause: "error" };
const hollow: StartFailure = { id: "hollow-halls-progression", name: "Hollow Halls Progression", source: "greeneye", sourceName: "Greeneye Loader",
  reason: "did not start: 2 of its 12 signatures were not found in the game's code", cause: "update" };
const worst: StartFailure = { id: "unlock-map-markers", name: "The Worst Map Mod", source: "greeneye", sourceName: "Greeneye Loader", reason: "did not start", cause: "declined" };
const group = (text: string, count = 1, line = 10): LogGroup => ({ key: text.replace(/^\[E [^\]]*\] /, "").replace(/\d+/g, "#"), text, count, line });
const log = (groups: LogGroup[], over: Partial<LogErrors> = {}): LogErrors =>
  ({ errors: groups.reduce((n, g) => n + g.count, 0) + (over.ungrouped ?? 0), first: groups.map((g) => g.text).slice(0, 5), groups, ungrouped: 0, ...over });
const state = (over: Partial<BootState> = {}): BootState => ({ boot, mods: null, native: null, stale: true, failed: [], log: null, ...over });
const NOT_LOADED = "[E 12:01:02.410] [host] mod xhl-vein-mining 1.0.0 not loaded: mod xhl-vein-mining: OnLoad failed (InvalidOperationException: The XHL gameplay library failed to start (2). See kiln.log. (in OnLoad))";
const BRAINS = "[E 12:01:20.749] [kiln] kiln service tick 'kiln creature brains' threw (1x): System.InvalidOperationException: wrong thread";
const rows: HealthRow[] = [
  { key: "kiln/xhl-vein-mining", kind: "kiln", id: "xhl-vein-mining", name: "XHL Vein Mining", on: true, wontRun: null },
  { key: "xhl/xhl-core", kind: "xhl", id: "xhl-core", name: "XHL Core", on: true, wontRun: "needs XHL's own loader" },
  { key: "kiln/night-sky", kind: "kiln", id: "night-sky", name: "Night Sky", on: false, wontRun: "off" },
];

test("a failed mod and the kiln.log line that says it did not load are one issue, not two", () => {
  const st = state({ failed: [xhl], log: log([group(NOT_LOADED)]) });
  const issues = healthIssues(st, rows);
  expect(issues).toHaveLength(1);
  const [i] = issues;
  expect(i.kind).toBe("failed");
  expect(i.title).toBe("XHL Vein Mining");
  expect(i.detail).toBe("Failed while starting (see Logs).");
  expect(i.times).toBe(1);
  expect(i.logKeys).toEqual([group(NOT_LOADED).key]);
  expect(i.modKey).toBe("kiln/xhl-vein-mining");
  expect(i.tone).toBe("err");
  // and the other kinds of line still count, each once
  const more = healthIssues(state({ failed: [xhl], log: log([group(NOT_LOADED), group(BRAINS, 2, 30)]) }), rows);
  expect(more.map((x) => x.kind)).toEqual(["failed", "log"]);
  expect(lastBootText(more, true)).toBe("1 mod failed, 1 error since start");
});

test("a line repeated with a counter is one issue, logged N times", () => {
  const issues = healthIssues(state({ log: log([group(BRAINS, 2, 30)]) }), rows);
  expect(issues).toHaveLength(1);
  expect(issues[0]).toMatchObject({ kind: "log", times: 2, source: "log" });
  expect(issues[0].title).toBe("[kiln] kiln service tick 'kiln creature brains' threw (1x): System.InvalidOperationException: wrong thread");
  expect(issues[0].detail).toBe(BRAINS);
  expect(issueLine(issues[0])).toBe(`${BRAINS} (logged 2 times)`);
  expect(lineMessage("[E] [kiln] boom")).toBe("[kiln] boom");
});

test("boot.json's errors count once: on their own without kiln.log, through their kiln.log line with it", () => {
  const err = "the game image could not be parsed";
  const b = { ...boot, errors: [err] } as BootJson;
  // kiln.log of another start (log null): the boot error is the issue
  const alone = healthIssues(state({ boot: b }), rows);
  expect(alone.map((i) => [i.kind, i.title, i.source])).toEqual([["boot", err, "start"]]);
  expect(lastBootText(alone, false)).toBe("1 error");
  // kiln.log says it too: its line is the issue
  const logged = healthIssues(state({ boot: b, log: log([group(`[E 12:00:01.000] [kiln] ${err}`)]) }), rows);
  expect(logged.map((i) => i.kind)).toEqual(["log"]);
  expect(lastBootText(logged, true)).toBe("1 error since start");
  // kiln.log has other lines only: both
  expect(healthIssues(state({ boot: b, log: log([group(BRAINS)]) }), rows).map((i) => i.kind)).toEqual(["boot", "log"]);
  // a boot error a failed DLL already says is that DLL's
  const plugin: StartFailure = { id: "kiln-emf.dll", source: "plugin", sourceName: "Kiln plugin", reason: "init returned 3", cause: "error" };
  const both = healthIssues(state({ boot: { ...boot, errors: ["plugin kiln-emf.dll: init returned 3"] } as BootJson, failed: [plugin] }), rows);
  expect(both.map((i) => i.kind)).toEqual(["failed"]);
  expect(issueLine(both[0])).toBe("plugin kiln-emf.dll: init returned 3");
  expect(lastBootText(both, false)).toBe("1 error");
});

test("a mods.json of another start is not read: only launch_state's failures count", () => {
  const stale = { format: 1, pid: 99, written: "2026-11-30T10:00:00Z", generation: 1, side: "client",
    mods: [{ id: "old-mod", version: "1.0.0", state: "failed", reason: "boom" }] } as unknown as BootState["mods"];
  expect(healthIssues(state({ mods: stale, failed: [] }), [])).toEqual([]);
  expect(lastBootText([], true)).toBe("no errors");
});

test("the mods that will not run show only when the last start had no issues", () => {
  // no issue at the last start (or no start yet): the list's own word, each with its row
  for (const st of [state(), state({ boot: null }), undefined]) {
    const issues = healthIssues(st, rows);
    expect(issues).toEqual([{ key: "blocked:xhl/xhl-core", kind: "blocked", title: "XHL Core", detail: "needs XHL's own loader", source: "list", times: 0,
      modKey: "xhl/xhl-core", logKeys: [], tone: "warn" }]);
    expect(issueLine(issues[0])).toBe("XHL Core: needs XHL's own loader");
  }
  // the last start's issues come first, as before: the count is theirs
  expect(healthIssues(state({ failed: [xhl] }), rows).map((i) => i.kind)).toEqual(["failed"]);
});

test("a Greeneye mod that did not start, with no kiln.log line about it, is an issue of its own", () => {
  // a line about another thing that "did not start" is not taken for it (a short reason is looked for by name only)
  const other = "[E 12:00:05.000] [kiln] service kiln.client did not start (its init said no); kiln.log says why";
  const issues = healthIssues(state({ failed: [hollow, worst], log: log([group(other)]) }), rows);
  expect(issues.map((i) => [i.kind, i.title, i.times, i.tone])).toEqual([
    ["failed", "Hollow Halls Progression", 0, "warn"],
    ["failed", "The Worst Map Mod", 0, "warn"],
    ["log", "[kiln] service kiln.client did not start (its init said no); kiln.log says why", 1, "err"],
  ]);
  expect(issues[0]).toMatchObject({ source: "start", logKeys: [], modKey: undefined });
  expect(issues[0].detail).toBe("Needs an update from its author for this game build.");
  expect(lastBootText(issues, true)).toBe("2 mods failed, 1 error since start");
  // its own reason in a line: that line is its
  const said = healthIssues(state({ failed: [hollow], log: log([group(`[E 12:00:05.000] [greeneye] hollow-halls-progression ${hollow.reason}`)]) }), rows);
  expect(said.map((i) => [i.kind, i.times])).toEqual([["failed", 1]]);
});

test("error lines past the kinds kiln.log's count keeps are one issue with their count", () => {
  const issues = healthIssues(state({ log: log([group(BRAINS, 3)], { ungrouped: 12 }) }), rows);
  expect(issues.map((i) => [i.kind, i.times])).toEqual([["log", 3], ["more", 12]]);
  expect(issues[1].title).toBe("… 12 more in kiln.log");
  expect(lastBootText(issues, true)).toBe("13 errors since start");
  // an older answer without groups: all its error lines are that one issue
  const old = healthIssues(state({ log: { errors: 4, first: [BRAINS] } }), rows);
  expect(old.map((i) => [i.kind, i.times])).toEqual([["more", 4]]);
});

test("Classic's words name each kind: mods, native mods, then errors", () => {
  const native: StartFailure = { id: "fps-unlock", source: "native", sourceName: "native", reason: "LoadLibrary failed (126)", cause: "error" };
  const chain: StartFailure = { id: "emf-dinput8.dll", source: "chain", sourceName: "chain.ini", reason: "missing", cause: "error" };
  const issues = healthIssues(state({ failed: [xhl, hollow, native, chain], log: log([group(NOT_LOADED), group(BRAINS, 2)]) }), rows);
  expect(issues.map((i) => i.kind)).toEqual(["failed", "failed", "failed", "failed", "log"]);
  expect(lastBootText(issues, true)).toBe("2 mods failed, 1 native mod failed, 2 errors since start");
  expect(issueLine(issues[3])).toBe("emf-dinput8.dll did not load");
  expect(issueLine(issues[0])).toBe(`XHL Vein Mining: ${xhl.reason}`);
  // a chain line's short status ("missing") is not looked for in kiln.log's lines
  expect(issues[3].times).toBe(0);
  // native.json of another start: boot.json's count stands for its native mods
  const counted = healthIssues(state({ boot: { ...boot, native: { loaded: 0, failed: 3, pending: 0 } } as BootJson }), rows);
  expect(counted.map((i) => [i.kind, i.title, i.count])).toEqual([["native", "3 native mods failed", 3]]);
  expect(lastBootText(counted, false)).toBe("3 native mods failed");
  // their names are known (native.json of this start): no count on top
  expect(healthIssues(state({ boot: { ...boot, native: { loaded: 0, failed: 1, pending: 0 } } as BootJson, failed: [native] }), rows).map((i) => i.kind)).toEqual(["failed"]);
});

test("boot.json's own count of failed native mods is those mods, not one more error", () => {
  // native/core boot.cpp writes "N native mod(s) failed (state/native.json)" into boot.json's errors
  const native: StartFailure = { id: "fps-unlock", source: "native", sourceName: "native", reason: "LoadLibrary failed (126)", cause: "error" };
  const line = "[E 12:00:01.000] [kiln] native mod fps-unlock 1.0.0 failed: LoadLibrary failed (126)";
  const errors = ["1 native mod(s) failed (state/native.json)"];
  // native.json of this start: the mod, with its kiln.log line
  const named = healthIssues(state({ boot: { ...boot, errors, native: { loaded: 0, failed: 1, pending: 0 } } as BootJson, failed: [native], log: log([group(line)]) }), rows);
  expect(named.map((i) => [i.kind, i.times])).toEqual([["failed", 1]]);
  expect(lastBootText(named, true)).toBe("1 native mod failed");
  // native.json of another start: boot.json's count stands for them, once
  const counted = healthIssues(state({ boot: { ...boot, errors: ["2 native mod(s) failed (state/native.json)"], native: { loaded: 0, failed: 2, pending: 0 } } as BootJson }), rows);
  expect(counted.map((i) => i.kind)).toEqual(["native"]);
  expect(lastBootText(counted, false)).toBe("2 native mods failed");
  // a boot.json without its native counts (older runtime) and no native failure: the error is all there is
  const alone = healthIssues(state({ boot: { ...boot, errors } as BootJson }), rows);
  expect(alone.map((i) => [i.kind, i.title])).toEqual([["boot", errors[0]]]);
});

test("a DLL's file name and `mod <id>` are found whole only", () => {
  const short: StartFailure = { id: "find", name: "Find", source: "kiln", sourceName: "Kiln", reason: "failed", cause: "error" };
  // "mod find" inside "mod finder" or "mod find-more" is another mod's
  const issues = healthIssues(state({ failed: [short], log: log([group("[E 1] [host] mod finder 1.0 not loaded: x"), group("[E 2] [host] mod find-more not loaded: y"),
    group("[E 3] [host] mod find 2.0 not loaded: z")]) }), rows);
  expect(issues.map((i) => [i.kind, i.times])).toEqual([["failed", 1], ["log", 1], ["log", 1]]);
  const dll: StartFailure = { id: "fpsunlock.dll", source: "plugin", sourceName: "Kiln plugin", reason: "x", cause: "error" };
  const d = healthIssues(state({ failed: [dll], log: log([group("[E 1] [proxy] Z:\\games\\fpsunlock.dll: LoadLibrary failed"), group("[E 2] [proxy] myfpsunlock.dll: gone")]) }), rows);
  expect(d.map((i) => [i.kind, i.times])).toEqual([["failed", 1], ["log", 1]]);
});
