// Kiln Doctor's quick check before Play (src/shell/sfiWarnings.ts, 0.2.0-dev.33): asked for every start
// before the prepare; what it finds is shown (Play anyway goes on, Fix and Cancel drop the start); it never stops a
// start by itself: an error, a slow answer, only notes or no dialog host let the start go on.
import { beforeEach, expect, test } from "bun:test";
import type { DoctorFinding, DoctorQuick, LaunchRequest, LaunchResult } from "../src/api/commands";
import { askDoctorQuick, mountStartWarningHost, DOCTOR_QUICK_WAIT_MS, isCanceledStart, launchWithPreflight, quickShown, useStartWarnings, type StartIo } from "../src/shell/sfiWarnings";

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
  for (const check of [async () => ({ ...q, timedOut: true }), async () => ({ ...q, gameId: "b" }), () => { throw Error("offline"); }]) {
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
