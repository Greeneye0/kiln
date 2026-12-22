// Kiln Doctor's quick check before Play (src/shell/sfiWarnings.ts, 0.2.0-dev.33): asked for every start
// before the prepare; what it finds is shown (Play anyway goes on, Fix and Cancel drop the start); it never stops a
// start by itself: an error, a slow answer, only notes or no dialog host let the start go on. (0.2.0-dev.33.13) The
// player's Play anyway is remembered per game and finding fingerprint until that finding changes.
import { beforeEach, expect, test } from "bun:test";
import type { DoctorFinding, DoctorQuick, LaunchRequest, LaunchResult } from "../src/api/commands";
import {
  askDoctorQuick, mountStartWarningHost, DOCTOR_QUICK_WAIT_MS, isCanceledStart, launchWithPreflight, quickShown, useStartWarnings, type StartIo,
  forgetChangedPlayAnyway, loadPlayedAnyway, notPlayedAnyway, playAnyway, rememberPlayAnyway, PLAYED_ANYWAY_GAMES, PLAYED_ANYWAY_KEY, PLAYED_ANYWAY_MAX,
  type PlayedStore, type StartAsk,
} from "../src/shell/sfiWarnings";

const finding = (id: string, level: DoctorFinding["level"] = "problem"): DoctorFinding => ({
  id, check: "outside-loader", level, title: id, text: "", args: {},
  fix: { kind: "doctor", action: "set-aside-loader", changes: [], lines: [], undo: true, gameClosed: true, steps: [], token: "x" },
});
const quick = (findings: DoctorFinding[]): DoctorQuick => ({ gameId: "a", at: "", ms: 3, findings, skipped: [], timedOut: false });
const result = (gameId: string): LaunchResult => ({ gameId, mode: "profile", nonce: null, backup: null, uri: "", started: "" });
const PROFILE: LaunchRequest = { mode: "profile", profileId: null };

function io(doctorQuick: StartIo["doctorQuick"]) {
  const calls: string[] = [];
  const out: StartIo = {
    doctorQuick: doctorQuick && (async (g) => { calls.push(`quick ${g}`); return doctorQuick(g); }),
    play: async (g, r) => { calls.push(`play ${g} ${r.mode}`); return result(g); },
    confirm: async () => { throw new Error("no confirm expected"); },
    cancel: async () => true,
  };
  return { io: out, calls };
}
const noSfi = async () => false;
const noBuild = async () => false;

beforeEach(() => useStartWarnings.setState({ asks: [], hosts: 0 }));

test("what the quick check finds is shown before the prepare; Play anyway goes on", async () => {
  const b = io(async () => quick([finding("outside-loader-eml"), finding("note-only", "info")]));
  const shown: string[][] = [];
  const r = await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async (q) => { shown.push(q.findings.map((f) => f.id)); return true; });
  expect(r.gameId).toBe("a");
  expect(shown).toEqual([["outside-loader-eml"]]);
  expect(b.calls).toEqual(["quick a", "play a profile"]);
});

test("Fix or Cancel drops the start before anything is prepared", async () => {
  const b = io(async () => quick([finding("chain-missing", "warning")]));
  const e = await launchWithPreflight("a", { mode: "once", profileId: "p" }, noSfi, b.io, noBuild, async () => false).catch((x) => x);
  expect(isCanceledStart(e)).toBe(true);
  expect(b.calls).toEqual(["quick a"]);
});

test("nothing found, only notes, or an error: no dialog, the start goes on", async () => {
  for (const q of [async () => quick([]), async () => quick([finding("n", "info")]), async () => { throw { code: "internal", message: "x" }; }]) {
    const b = io(q);
    let asked = 0;
    await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async () => { asked++; return false; });
    expect(asked).toBe(0);
    expect(b.calls).toEqual(["quick a", "play a profile"]);
  }
});

test("a quick check slower than the wait is not waited for", async () => {
  const b = io(() => new Promise((r) => setTimeout(() => r(quick([finding("late")])), DOCTOR_QUICK_WAIT_MS + 2000)));
  let asked = 0;
  const t0 = Date.now();
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async () => { asked++; return false; });
  const took = Date.now() - t0;
  expect(asked).toBe(0);
  expect(took).toBeGreaterThanOrEqual(DOCTOR_QUICK_WAIT_MS - 50);
  expect(took).toBeLessThan(DOCTOR_QUICK_WAIT_MS + 1500);
  expect(b.calls).toEqual(["quick a", "play a profile"]);
}, 10_000);

test("starts without mods still check the game's data and ignore mod-only problems", async () => {
  for (const mode of ["vanilla", "no-mods"] as const) {
    const b = io(async () => quick([finding("loader"), { ...finding("data"), check: "game-data" }]));
    const shown: string[] = [];
    await launchWithPreflight("a", { mode }, noSfi, b.io, noBuild, async (q) => { shown.push(...q.findings.map(f => f.id)); return true; });
    expect(shown).toEqual(["data"]);
    expect(b.calls).toEqual(["quick a", `play a ${mode}`]);
  }
});

test("late or wrong-game evidence and synchronous failures never stop Play", async () => {
  const q = quick([finding("x")]);
  for (const check of [async () => ({ ...q, gameId: "b" }), () => { throw Error("offline"); }]) {
    const b = io(check);
    let asked = 0;
    await launchWithPreflight("a", PROFILE, noSfi, { ...b.io, doctorQuick: check }, noBuild, async () => { asked++; return false; });
    expect(asked).toBe(0);
    expect(b.calls).toEqual(["play a profile"]);
  }
  const b = io(async () => q);
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, () => { throw Error("lost host"); });
  expect(b.calls).toEqual(["quick a", "play a profile"]);
});

test("a check that ran out of time shows what it found, and forgets no answer", async () => {
  const mem = memory();
  rememberPlayAnyway("a", [printed("chain-missing", fp("b"))], mem.store);
  const b = io(async () => ({ ...quick([printed("outside-loader-eml", fp("a"))]), timedOut: true, skipped: ["loaders: winmm.dll: out of time"] }));
  b.io.played = mem.store;
  const shown: string[] = [];
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async (q) => { shown.push(...q.findings.map((f) => f.id)); return true; });
  expect(shown).toEqual(["outside-loader-eml"]);
  expect(b.calls).toEqual(["quick a", "play a profile"]);
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("b")]]]);
});

test("losing the last host releases a pending Doctor hint", async () => {
  const unmount = mountStartWarningHost();
  const decision = askDoctorQuick(quick([finding("x")]));
  unmount();
  expect(await decision).toBe(true);
  expect(useStartWarnings.getState().asks).toEqual([]);
});

test("with no dialog host the quick check's findings never stop the start", async () => {
  expect(await askDoctorQuick(quick([finding("x")]))).toBe(true);
  expect(useStartWarnings.getState().asks).toEqual([]);
  expect(quickShown(quick([finding("a"), finding("b", "warning"), finding("c", "info")])).map((f) => f.id)).toEqual(["a", "b"]);
});

// ---------------------------------------------------------------- Play anyway, remembered per fingerprint (0.2.0-dev.33.13)

const fp = (c: string) => c.repeat(64);
const printed = (id: string, print: string, level: DoctorFinding["level"] = "problem"): DoctorFinding => ({ ...finding(id, level), fingerprint: print });
function memory(seed?: string) {
  const m = new Map<string, string>();
  if (seed !== undefined) m.set(PLAYED_ANYWAY_KEY, seed);
  const store: PlayedStore = { getItem: (k) => m.get(k) ?? null, setItem: (k, v) => { m.set(k, v); } };
  return { store, raw: () => m.get(PLAYED_ANYWAY_KEY) };
}

test("Play anyway is remembered per game and fingerprint: the next start goes on, a changed fingerprint asks again", async () => {
  const mem = memory();
  let current = quick([printed("game-data-not-steam", fp("a")), printed("chain-missing", fp("b"), "warning")]);
  const b = io(async () => current);
  b.io.played = mem.store;
  const asked: string[][] = [];
  // the dialog's Play anyway remembers what it showed (the dialog calls playAnyway)
  const dialog = async (q: DoctorQuick) => {
    asked.push(q.findings.map((f) => f.id));
    playAnyway({ kind: "doctor", quick: q, id: 1, answer: () => {} }, mem.store);
    return true;
  };
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, dialog);
  expect(asked).toEqual([["game-data-not-steam", "chain-missing"]]);
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("a"), fp("b")]]]);
  // the same findings: no dialog, the start goes on
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, dialog);
  expect(asked.length).toBe(1);
  expect(b.calls.filter((c) => c.startsWith("play"))).toEqual(["play a profile", "play a profile"]);
  // the data files changed: only that finding asks again, at once
  current = quick([printed("game-data-not-steam", fp("c")), printed("chain-missing", fp("b"), "warning")]);
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, dialog);
  expect(asked[1]).toEqual(["game-data-not-steam"]);
  // the answer for the old state is forgotten: that state coming back later asks again
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("b"), fp("c")]]]);
  current = quick([printed("game-data-not-steam", fp("a"))]);
  let again = 0;
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async () => { again++; return true; });
  expect(again).toBe(1);
  // another game remembers nothing of this one's answers
  const other = io(async () => ({ ...quick([printed("game-data-not-steam", fp("b"))]), gameId: "b" }));
  other.io.played = mem.store;
  let otherAsked = 0;
  await launchWithPreflight("b", PROFILE, noSfi, other.io, noBuild, async () => { otherAsked++; return true; });
  expect(otherAsked).toBe(1);
});

test("Cancel, Fix, a lost host and findings without a fingerprint are never remembered", async () => {
  const mem = memory();
  const b = io(async () => quick([printed("x", fp("a")), finding("old-backend")]));
  b.io.played = mem.store;
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async () => false).catch(() => null);
  expect(mem.raw()).toBeUndefined();
  // no host: the start goes on, but nobody answered
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild);
  expect(mem.raw()).toBeUndefined();
  // a finding without a fingerprint (an older backend) asks every time
  const ask: StartAsk = { kind: "doctor", quick: quick([printed("x", fp("a")), finding("old-backend")]), id: 1, answer: () => {} };
  playAnyway(ask as Extract<StartAsk, { kind: "doctor" }>, mem.store);
  const shown: string[][] = [];
  await launchWithPreflight("a", PROFILE, noSfi, b.io, noBuild, async (q) => { shown.push(q.findings.map((f) => f.id)); return true; });
  expect(shown).toEqual([["old-backend"]]);
});

test("a partial quick check forgets nothing; only a complete one drops answers whose finding is gone", () => {
  const mem = memory();
  rememberPlayAnyway("a", [printed("x", fp("a")), printed("y", fp("b"))], mem.store);
  forgetChangedPlayAnyway({ ...quick([]), timedOut: true }, mem.store);
  forgetChangedPlayAnyway({ ...quick([]), skipped: ["game data: Steam's file list is unavailable."] }, mem.store);
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("a"), fp("b")]]]);
  forgetChangedPlayAnyway(quick([printed("y", fp("b"))]), mem.store);
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("b")]]]);
  forgetChangedPlayAnyway(quick([]), mem.store);
  expect(loadPlayedAnyway(mem.store)).toEqual([]);
  expect(notPlayedAnyway("a", [printed("y", fp("b"))], mem.store).map((f) => f.id)).toEqual(["y"]);
});

test("what is kept is capped and checked: unreadable or foreign data is no answer", () => {
  const many = memory();
  rememberPlayAnyway("a", Array.from({ length: PLAYED_ANYWAY_MAX + 8 }, (_, i) => printed(`f${i}`, i.toString(16).padStart(64, "0"))), many.store);
  const kept = loadPlayedAnyway(many.store)[0][1];
  expect(kept.length).toBe(PLAYED_ANYWAY_MAX);
  expect(kept.at(-1)).toBe((PLAYED_ANYWAY_MAX + 7).toString(16).padStart(64, "0"));
  for (let g = 0; g < PLAYED_ANYWAY_GAMES + 4; g++) rememberPlayAnyway(`game-${g}`, [printed("x", fp("a"))], many.store);
  const games = loadPlayedAnyway(many.store).map(([g]) => g);
  expect(games.length).toBe(PLAYED_ANYWAY_GAMES);
  expect(games.at(-1)).toBe(`game-${PLAYED_ANYWAY_GAMES + 3}`);
  expect(games).not.toContain("a");
  expect(JSON.parse(many.raw()!).length).toBe(PLAYED_ANYWAY_GAMES);
  for (const seed of ["{not json", "{}", "null", JSON.stringify([["a", ["short", 7, fp("A")]], ["", [fp("a")]], ["b", "x"], 5])]) {
    const m = memory(seed);
    expect(loadPlayedAnyway(m.store)).toEqual([]);
    expect(notPlayedAnyway("a", [printed("x", fp("a"))], m.store).length).toBe(1);
  }
  // a store that throws is no store
  const broken: PlayedStore = { getItem: () => { throw new Error("denied"); }, setItem: () => { throw new Error("full"); } };
  rememberPlayAnyway("a", [printed("x", fp("a"))], broken);
  expect(notPlayedAnyway("a", [printed("x", fp("a"))], broken).length).toBe(1);
  expect(notPlayedAnyway("a", [printed("x", fp("a"))], null).length).toBe(1);
});

test("Play anyway in the dialog answers yes after remembering", () => {
  const mem = memory();
  const answered: boolean[] = [];
  playAnyway({ kind: "doctor", quick: quick([printed("x", fp("d"))]), id: 3, answer: (go) => { answered.push(go); } }, mem.store);
  expect(answered).toEqual([true]);
  expect(loadPlayedAnyway(mem.store)).toEqual([["a", [fp("d")]]]);
});
