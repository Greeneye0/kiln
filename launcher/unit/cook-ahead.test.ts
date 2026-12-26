// The background cook in the window (src/shell/cookAhead.tsx): which row says "Cooking", and that a mod it could not cook
// is said once, whatever view or page load asks.
import { expect, test } from "bun:test";
import type { Task } from "../src/api/commands";
import { backgroundPrep, COOK_AHEAD, cookingMod, cookingMods, parsePrepCount, sayOnce } from "../src/shell/cookAhead";
import { shownTasks } from "../src/ui/TaskProgress";
import { displayTaskMessage } from "../src/ui/taskTitle";
import { registerLocale, setLanguage, t } from "../src/i18n";
import en from "../src/i18n/en.json";
import de from "../src/i18n/de.json";
import es from "../src/i18n/es.json";
import fr from "../src/i18n/fr.json";
import it from "../src/i18n/it.json";
import ja from "../src/i18n/ja.json";
import ko from "../src/i18n/ko.json";
import pl from "../src/i18n/pl.json";
import ptBR from "../src/i18n/pt-BR.json";
import ru from "../src/i18n/ru.json";
import zhCN from "../src/i18n/zh-CN.json";

const task = (id: string, stage: string | undefined, state: Task["state"] = "running", kind = COOK_AHEAD, message: string | null = null): Task =>
  ({ id, kind, title: "Cook mods in the background", state, stage, progress: 0, message, started: "now", finished: null });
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

test("no row says so while the cook waits, before its first mod, during prepass, after its end, or for another task", () => {
  expect(at("steam", task("a", "steam/"))).toBeNull();
  expect(at("steam", task("a", "steam/prepass"))).toBeNull();
  expect(allAt("steam", task("a", "steam/prepass"))).toEqual([]);
  expect(at("steam", task("a", undefined))).toBeNull();
  for (const state of ["done", "failed", "canceled"] as const) expect(at("steam", task("a", "steam/horse", state))).toBeNull();
  expect(at("steam", task("a", "steam/horse", "running", "cook_run"))).toBeNull();
});

test("Play takes over the background preparation line only for its own game", () => {
  const bg = task("bg", "steam/horse", "running", COOK_AHEAD, "Horse: building mesh");
  const play = task("play", "steam/", "running", "cook_run");
  const prep = (p: Task) => backgroundPrep({ bg, play: p }, ["play", "bg"], "steam");
  expect(prep(play)).toBeNull();
  expect(prep({ ...play, stage: "beta/" })?.task).toBe(bg);
  expect(prep({ ...play, state: "failed" })?.task).toBe(bg);
});

test("backgroundPrep formats Mods-page preparation text and hides when nothing is due", () => {
  const prep = (gameId: string, remembered: { done: number; total: number } | null, ...tasks: Task[]) =>
    backgroundPrep(Object.fromEntries(tasks.map((x) => [x.id, x])), tasks.map((x) => x.id), gameId, remembered);

  // Idle / done / other game -> nothing shown
  expect(prep("steam", null)).toBeNull();
  expect(prep("steam", null, task("a", "steam/prepass", "done", COOK_AHEAD, "Mods prepared for the next start"))).toBeNull();
  expect(prep("beta", null, task("a", "steam/prepass", "running", COOK_AHEAD, "Preparing mods for the next start: 3 of 14"))).toBeNull();

  // Active ShroudForge prepass & Kiln cooks -> unified "Preparing mods for the next start: N of M"
  expect(prep("steam", null, task("a", "steam/prepass", "running", COOK_AHEAD, "Preparing mods for the next start: 3 of 14"))?.text)
    .toBe("Preparing mods for the next start: 3 of 14");
  expect(prep("steam", null, task("a", "steam/alpha,beta", "running", COOK_AHEAD, "Cooking 2 mods (1 of 4 done)"))?.text)
    .toBe("Preparing mods for the next start: 1 of 4");
  expect(prep("steam", null, task("a", "steam/horse", "running", COOK_AHEAD, "Cooking Horse (2 of 5)"))?.text)
    .toBe("Preparing mods for the next start: 2 of 5");
  // Raw tool line keeps remembered count without flickering
  expect(prep("steam", { done: 2, total: 5 }, task("a", "steam/horse", "running", COOK_AHEAD, "Horse: building mesh"))?.text)
    .toBe("Preparing mods for the next start: 2 of 5");
  expect(prep("steam", null, task("a", "steam/prepass", "running", COOK_AHEAD, "Preparing mods for the next start"))?.text)
    .toBe("Preparing mods for the next start");
  expect(prep("steam", null, task("a", "steam/", "running", COOK_AHEAD, "Waiting for the launcher's other work"))?.text)
    .toBe("Waiting for the launcher's other work");
  expect(parsePrepCount("Preparing ShroudForge mods: Alpha (3 of 14)")).toEqual({ done: 3, total: 14 });
  // Monotonicity: switching from 1-based single-mod cook ("2 of 3") to 0-based multi-mod cook ("1 of 3 done") must never go backward.
  expect(prep("steam", { done: 2, total: 3 }, task("a", "steam/alpha,beta", "running", COOK_AHEAD, "Cooking 2 mods (1 of 3 done)"))?.text)
    .toBe("Preparing mods for the next start: 2 of 3");
});

test("the task list shows the background cook and the Play that waits for it as one entry, Play's", () => {
  const shown = (...tasks: Task[]) => shownTasks(Object.fromEntries(tasks.map((x) => [x.id, x])), tasks.map((x) => x.id));
  const ended = (id: string, joined: boolean): Task => ({ ...task(id, "steam/horse", "done"), result: { gameId: "steam", mods: [], joined } });
  const other = task("other", undefined, "running", "runtime_install");
  expect(shown(task("play", "steam/", "running", "cook_run"), other, task("bg", "steam/horse"))).toEqual(["play", "other"]);
  // another game's Play, "Cook again" (no stage) and a Play that ended stand for no cook but their own
  expect(shown(task("play", "beta/", "running", "cook_run"), task("bg", "steam/horse"))).toEqual(["play", "bg"]);
  expect(shown(task("again", undefined, "running", "cook_run"), task("bg", "steam/horse"))).toEqual(["again", "bg"]);
  expect(shown(task("play", "steam/", "canceled", "cook_run"), task("bg", "steam/horse"))).toEqual(["play", "bg"]);
  // ended: Play's entry stays, a cook nobody waited for has its own
  expect(shown(task("play", "steam/", "done", "cook_run"), ended("bg", true))).toEqual(["play"]);
  expect(shown(ended("bg", true))).toEqual(["bg"]);
  expect(shown(task("play", "steam/", "done", "cook_run"), { ...ended("bg", true), result: { joined: true } })).toEqual(["play", "bg"]);
  for (const state of ["failed", "canceled"] as const) {
    expect(shown(task("play", "steam/", state, "cook_run"), ended("bg", true))).toEqual(["play", "bg"]);
  }
  expect(shown(task("play", "beta/", "done", "cook_run"), ended("bg", true))).toEqual(["play", "bg"]);
  const earlier = { ...task("old", "steam/", "done", "cook_run"), started: "2026-01-01T01:00:00Z", finished: "2026-01-01T01:00:10Z" };
  expect(shown(earlier, { ...ended("bg", true), started: "2026-01-01T01:00:20Z" })).toEqual(["old", "bg"]);
  const more = { ...ended("bg", true), result: { gameId: "steam", joined: true, mods: [{ id: "first" }, { id: "next" }] } };
  const play = { ...task("play", "steam/", "done", "cook_run"), result: { mods: [{ id: "first" }] } };
  expect(shown(play, more)).toEqual(["play", "bg"]);
  expect(shown({ ...play, result: more.result }, more)).toEqual(["play"]);
  expect(shown(ended("bg", false))).toEqual(["bg"]);
  expect(shown(task("bg", "steam/horse", "failed"))).toEqual(["bg"]);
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

test("cook task messages translate in all 11 locales and leave raw tool lines untouched", () => {
  const locales = [
    ["en", en], ["de", de], ["es", es], ["fr", fr], ["it", it],
    ["ja", ja], ["ko", ko], ["pl", pl], ["pt-BR", ptBR], ["ru", ru], ["zh-CN", zhCN],
  ] as const;
  const samples = [
    "Cooking 3 mods (1 of 4 done)",
    "Cooking 2 mods (2 of 4 done, 1 failed)",
    "Cooking New Items (1 of 1)",
    "Waiting for the launcher's other work",
    "Paused while the game runs",
    "Paused while the game starts",
    "Paused while Steam updates the game",
    "3 cooked",
    "2 cooked, 1 failed (bad-mod)",
    "Preparing mods for the next start: 3 of 14",
    "Preparing mods for the next start",
    "Mods prepared for the next start",
    "Preparing the game's files: Alpha Stacker, 3 of 14",
    "Preparing the game's files: writing game data",
    "Preparing the game's files",
  ];
  try {
    for (const [code, dict] of locales) {
      registerLocale(code, dict);
      setLanguage(code);
      for (const s of samples) {
        const out = displayTaskMessage(s, t);
        expect(out).not.toContain("{");
        if (code === "en") expect(out).toBe(s);
        else expect(out).not.toBe(s);
      }
      // Raw tool lines pass through untouched.
      expect(displayTaskMessage("New Items: kiln: cooking assets/cook.json (modelcook)", t))
        .toBe("New Items: kiln: cooking assets/cook.json (modelcook)");
    }
  } finally {
    setLanguage("en");
  }
});
