// The background cook in the window (src/shell/cookAhead.tsx): which row says "Cooking", and that a mod it could not cook
// is said once, whatever view or page load asks.
import { expect, test } from "bun:test";
import type { Task } from "../src/api/commands";
import { COOK_AHEAD, cookingMod, cookingMods, sayOnce } from "../src/shell/cookAhead";

const task = (id: string, stage: string | undefined, state: Task["state"] = "running", kind = COOK_AHEAD): Task =>
  ({ id, kind, title: "Cook mods in the background", state, stage, progress: 0, message: null, started: "now", finished: null });
const at = (gameId: string, ...tasks: Task[]) => cookingMod(Object.fromEntries(tasks.map((x) => [x.id, x])), tasks.map((x) => x.id), gameId)?.id ?? null;
const allAt = (gameId: string, ...tasks: Task[]) => cookingMods(Object.fromEntries(tasks.map((x) => [x.id, x])), tasks.map((x) => x.id), gameId)?.ids ?? [];

test("the row of the mod that is cooked now says so, in its own game only", () => {
  expect(at("steam", task("a", "steam/horse"))).toBe("horse");
  expect(at("beta", task("a", "steam/horse"))).toBeNull();
  expect(at("steam", task("a", "steam-2/horse"))).toBeNull();
  expect(at("steam", task("b", "beta/cow"), task("a", "steam/horse"))).toBe("horse");
});

test("several rows show Cooking at once when mods cook side by side", () => {
  expect(allAt("steam", task("a", "steam/alpha,beta,gamma"))).toEqual(["alpha", "beta", "gamma"]);
  expect(at("steam", task("a", "steam/alpha,beta,gamma"))).toBe("alpha");
  expect(allAt("beta", task("a", "steam/alpha,beta"))).toEqual([]);
  expect(allAt("steam", task("a", "steam/"))).toEqual([]);
});

test("no row says so while the cook waits, before its first mod, after its end, or for another task", () => {
  expect(at("steam", task("a", "steam/"))).toBeNull();
  expect(at("steam", task("a", undefined))).toBeNull();
  for (const state of ["done", "failed", "canceled"] as const) expect(at("steam", task("a", "steam/horse", state))).toBeNull();
  expect(at("steam", task("a", "steam/horse", "running", "cook_run"))).toBeNull();
});

test("a task's failed mods are said once in a run of the launcher", () => {
  const kept = new Map<string, string>();
  const store = { getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => { kept.set(k, v); } };
  expect(sayOnce("cook_ahead-1", store)).toBe(true);
  expect(sayOnce("cook_ahead-1", store)).toBe(false);
  expect(sayOnce("cook_ahead-2", store)).toBe(true);
  // what it kept is not ours, or cannot be kept: said rather than lost
  for (const k of kept.keys()) kept.set(k, "{}");
  expect(sayOnce("cook_ahead-1", store)).toBe(true);
  expect(sayOnce("cook_ahead-1", null)).toBe(true);
});
