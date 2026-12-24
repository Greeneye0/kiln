// bun test unit/ (from launcher/): what a start says in words (shell/startProgress.ts) and the mock's scripted start
// (src/api/mockProgress.ts: the owner's start of 13 Nov, the port of kiln_manage::start_progress::estimate).
import { expect, test } from "bun:test";
import type { StartStep, StartTimeline } from "../src/api/commands";
import {
  aboutText, askedSteamAt, cleanModName, displayStepLabel, isAlreadyStarting, isDataDecodeStep, isVanillaStart,
  parseStepDetail, preStartLine, quietIsKiln, quietText, seededLaunch, startWords, stepLine, tookText,
} from "../src/shell/startProgress";
import { displayTaskMessage } from "../src/ui/taskTitle";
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
import { clearStartHistory, endAt, estimate, mockAsked, mockBegin, mockHoldsNextStart, mockProgress, mockStartEnded, ownerScript, setStartScript, type KeptStart, type StepNow } from "../src/api/mockProgress";
import { registerLocale, resetLocalesForTests, setLanguage, t } from "../src/i18n";
import shared from "../../crates/kiln-manage/tests/start-progress/estimate-cases.json";

test("the time left is rounded as a person says it", () => {
  expect(aboutText(3_900)).toBe("a few seconds");
  expect(aboutText(12_400)).toBe("about 12 s");
  expect(aboutText(38_000)).toBe("about 40 s");
  expect(aboutText(41_000)).toBe("about 40 s");
  expect(aboutText(83_000)).toBe("about 1 min 25 s");
  expect(aboutText(120_000)).toBe("about 2 min");
  expect(tookText(605)).toBe("0.6 s");
  expect(tookText(18_750)).toBe("19 s");
  expect(tookText(79_000)).toBe("1 min 19 s");
});

const step = (o: Partial<StartStep>): StartStep => ({ id: "services", label: "Starting Kiln's services", state: "running", launcher: false, ...o });

test("the running step's line names the step, what it works on and the count", () => {
  expect(stepLine(step({ detail: "kiln-vfx: building 85 materials", done: 14, total: 31 }))).toBe("Starting Kiln's services: kiln-vfx, building 85 materials (14 of 31)");
  expect(stepLine(step({ id: "cook", label: "Cooking Kiln Equipment (1 of 3)", done: 0, total: 3, detail: "kiln: cooking assets/cook.json (modelcook)" })))
    .toBe("Cooking Kiln Equipment (1 of 3): kiln, cooking assets/cook.json (modelcook)");
  // kiln-eml's own progress is the detail of the early plugins
  const prep = { message: "Preparing the game data for EML mods: 12.3 GiB of 48.6 GiB." } as never;
  expect(stepLine(step({ id: "early-plugins", label: "Starting ShroudForge" }), prep)).toBe("Preparing the game data for EML mods: 12.3 GiB of 48.6 GiB");
});

test("a kiln-mode start's startup pass is said by its step, in the launcher's words", () => {
  const prep = (o: object) => ({ stage: "startup", label: "", doneBytes: 0, totalBytes: 0, filesDone: 0, filesTotal: 0, quietMs: 0, message: "(kiln-manage's English)", ...o }) as never;
  expect(preStartLine(prep({ step: "verify", stepNumber: 3, steps: 5 }))).toBe("Preparing ShroudForge mods for Kiln's interpreter: checking the prepared game data (3 of 5).");
  expect(preStartLine(prep({ step: "checking", stepNumber: 1, steps: 5 }))).toBe("Preparing ShroudForge mods for Kiln's interpreter: checking the game files (1 of 5).");
  expect(preStartLine(prep({ step: "save" }))).toBe("Preparing ShroudForge mods for Kiln's interpreter: saving the result.");
  // a step this launcher does not know (a newer kiln-eml): the sentence without it
  expect(preStartLine(prep({ step: "later", stepNumber: 6, steps: 6 }))).toBe("Preparing ShroudForge mods for Kiln's interpreter.");
  for (const step of ["constructor", "toString", "hasOwnProperty", "__proto__"]) {
    expect(preStartLine(prep({ step }))).toBe("Preparing ShroudForge mods for Kiln's interpreter.");
  }
  // the EML stages keep kiln-manage's sentence
  expect(preStartLine(prep({ stage: "checking" }))).toBe("(kiln-manage's English)");
  // as the early plugins' detail
  expect(stepLine(step({ id: "early-plugins", label: "Starting ShroudForge" }), prep({ step: "write", stepNumber: 4, steps: 5 })))
    .toBe("Preparing ShroudForge mods for Kiln's interpreter: writing the game data (4 of 5)");
  // without its full stop, in the languages that write 。 too
  registerLocale("ja", { shell: { startProgress: { sfStartup: "準備しています。" } } });
  setLanguage("ja");
  expect(stepLine(step({ id: "early-plugins", label: "Starting ShroudForge" }), prep({ step: "later" }))).toBe("準備しています");
  resetLocalesForTests();
});

test("an EML startup pass keeps its own wording", () => {
  const prep = { stage: "startup", label: "Preparing the game data for EML mods", step: "mods", stepNumber: 2, steps: 5,
    message: "Preparing the game data for EML mods: running the mods (2 of 5)." } as never;
  expect(preStartLine(prep)).toBe("Preparing the game data for EML mods: running the mods (2 of 5).");
});

function play(at: number): StartTimeline {
  return mockProgress("g", Date.now() + 0 * at)!;
}

test("the scripted start: the first start is timed, the second counts down from its history", () => {
  const s = ownerScript({ scale: 1 });
  setStartScript(s);
  clearStartHistory("g");
  const real = Date.now;
  let clock = 1_000_000;
  Date.now = () => clock;
  try {
    mockBegin("g", "profile");
    const firsts: StartTimeline[] = [];
    for (let t = 0; t <= endAt(s); t += 1000) { clock = 1_000_000 + t; firsts.push(play(t)); }
    clock = 1_000_000 + endAt(s);
    expect(play(0).phase).toBe("ready");
    for (const tl of firsts.slice(0, -1)) expect(tl.estimate.leftMs).toBeNull();
    // the bar never moves back, also where the count of steps turns into time (the launcher's kept maximum)
    firsts.forEach((tl, i) => { if (i) expect(tl.estimate.fraction).toBeGreaterThanOrEqual(firsts[i - 1].estimate.fraction); });
    const w = startWords(firsts[30]);
    expect(w.left).toMatch(/^First start with these mods on this PC: Kiln is timing it\. Step 1 of 14\.$/);
    expect(w.line).toBe("Cooking BetterDummies (2 of 3): kiln, cooking assets/cook.json (modelcook)");
    // the second identical start: a number within 3 s of the truth at every second
    mockBegin("g", "profile");
    let worst = 0;
    for (let t = 0; t < endAt(s); t += 1000) {
      clock = 1_000_000 + endAt(s) + 1 + t;
      const tl = play(t);
      worst = Math.max(worst, Math.abs((tl.estimate.leftMs ?? 1e9) - (endAt(s) - t)));
    }
    expect(worst).toBeLessThanOrEqual(3_000);
  } finally {
    Date.now = real;
    setStartScript(null);
  }
});

test("a slow step says it takes longer than usual", () => {
  const tl: StartTimeline = {
    phase: "booting", started: "2026-11-13T17:26:52.000Z", atMs: 125_000, launcher: true,
    steps: [step({ state: "running", usualMs: 18_750 })], running: 0,
    estimate: { leftMs: 32_600, starts: 1, same: true, slow: { id: "services", usualMs: 18_750 }, fraction: 0.79, byTime: true, stepsDone: 7, stepsPlanned: 14, usual: [] },
  };
  const w = startWords(tl);
  expect(w.left).toBe("Starting Kiln's services: taking longer than usual (usually 19 s). Then about 35 s.");
  expect(w.basis).toBe("From your last start with these mods");
  expect(w.valueText).toBe("79 percent, longer than usual: Starting Kiln's services");
  expect(startWords({ ...tl, phase: "ready" }).pct).toBe(100);
});

test("the mock's estimate gives what kiln_manage's gives in every shared case (no drift)", () => {
  const all = shared as unknown as { histories: Record<string, KeptStart[]>; cases: { name: string; plan: string[]; history: string | null; kiln: string; fingerprint: string;
    now: number; ready: boolean; steps: (Partial<StepNow> & { id: string; ms: number })[]; expect: Record<string, unknown> }[] };
  expect(all.cases.length).toBeGreaterThanOrEqual(9);
  for (const c of all.cases) {
    const steps: StepNow[] = c.steps.map((s) => ({ tookMs: null, keys: [], parts: [], partMs: s.ms, ...s }));
    const e = estimate(c.plan, steps, c.now, c.history ? all.histories[c.history] : [], c.kiln, c.fingerprint, c.ready);
    expect({ name: c.name, leftMs: e.leftMs, slow: e.slow, starts: e.starts, same: e.same, stepsDone: e.stepsDone, usual: e.usual })
      .toEqual({ name: c.name, ...c.expect });
  }
});

test("a silent start names its step; at the last step it says the game is loading or at its menu", () => {
  const quiet = (s: StartStep): StartTimeline => ({
    phase: "quiet", started: "2026-11-14T18:09:00.000Z", atMs: 5_200_000, quietMs: 5_183_000, launcher: true, steps: [s], running: 0,
    estimate: { leftMs: null, starts: 0, same: false, slow: null, fraction: 0.9, byTime: false, stepsDone: 12, stepsPlanned: 15, usual: [] },
  });
  // a step that never ends is said with its name
  expect(quietText(quiet(step({ id: "content", label: "Applying the mods' content", done: 3, total: 198 }))))
    .toBe("Kiln has said nothing for 5183 s (last: Applying the mods' content). A step can be slow on a busy PC; if the game does not move, close it and save a support report on the Logs page.");
  // Kiln's part is over and the menu's mark has not come (a Nexus report, 2026-11-14): no "close it", and when it ends
  const game = quietText(quiet(step({ id: "game", label: "The game is loading" })));
  expect(game).toBe("Kiln has loaded the mods. The game is still loading, or it is at its menu and Kiln did not see the menu appear; this goes away once you load a world.");
  // the mods that load at the first world, as before
  expect(quietText(quiet(step({ id: "mods", label: "Waiting for the game to load the mods" })))).toMatch(/^The game is waiting at its menu/);
});

// (review, 0.2.0-dev.31.13) a page loaded again after its web process ended knew nothing of a start Steam was asked
// for and offered Play again: a second press could ask Steam again or start a second Proton. The backend's timeline
// says when Steam was asked; shell/play.ts seeds the page's wait from it.
test("a start Steam was asked for, as the backend follows it, is found after the page loads again", () => {
  const step = (id: string, state: StartStep["state"], ms: number | null, tookMs: number | null = null): StartStep =>
    ({ id, label: id, state, ms, tookMs, launcher: true });
  const tl = (phase: StartTimeline["phase"], steps: StartStep[], atMs: number, launcher = true): StartTimeline => ({
    phase, started: "2026-11-25T21:00:00.000Z", atMs, steps, launcher,
    estimate: { leftMs: null, starts: 0, same: false, slow: null, fraction: 0, byTime: false, stepsDone: 0, stepsPlanned: 3, usual: [] },
  });
  const now = 1_000_000;
  // Steam asked 40 s ago (the start began 52 s ago: the profile took 12 s)
  const asking = tl("launcher", [step("profile", "done", 0, 12_000), step("steam", "running", 12_000)], 52_000);
  expect(askedSteamAt(asking, now)).toBe(now - 40_000);
  // not yet asked, the game runs, the start is not the launcher's, or nothing at all: no wait to seed
  expect(askedSteamAt(tl("launcher", [step("profile", "running", 0), step("steam", "next", null)], 5_000), now)).toBeNull();
  expect(askedSteamAt(tl("booting", [step("steam", "done", 12_000, 30_000)], 60_000), now)).toBeNull();
  expect(askedSteamAt(tl("launcher", [step("steam", "running", 12_000)], 52_000, false), now)).toBeNull();
  expect(askedSteamAt(null, now)).toBeNull();
});

// (0.2.0-dev.31.13) a Vanilla start is tracked by the backend too: the page loaded again takes its wait over as Vanilla
// (its game is then said as Vanilla, not as a Kiln start without Kiln), without a bar; a refused second start is told
// apart from a failed one (it ends nothing)
test("a page loaded again takes a Vanilla start's wait over as Vanilla, and a Kiln start's with its mode", () => {
  const step = (id: string, state: StartStep["state"], ms: number | null, tookMs: number | null = null): StartStep =>
    ({ id, label: id, state, ms, tookMs, launcher: true });
  const tl = (mode: StartTimeline["mode"], steps: StartStep[], atMs: number, phase: StartTimeline["phase"] = "launcher"): StartTimeline => ({
    phase, started: "2026-11-25T21:00:00.000Z", atMs, steps, launcher: true, ...(mode !== undefined ? { mode } : {}),
    estimate: { leftMs: null, starts: 0, same: false, slow: null, fraction: 0, byTime: false, stepsDone: 0, stepsPlanned: 2, usual: [] },
  });
  const now = 1_000_000;
  const asked = [step("profile", "done", 0, 2_000), step("steam", "running", 2_000)];
  expect(seededLaunch(tl("vanilla", asked, 32_000), now)).toEqual({ at: now - 30_000, mode: "vanilla" });
  expect(seededLaunch(tl("no-mods", asked, 32_000), now)).toEqual({ at: now - 30_000, mode: "no-mods" });
  // a backend before 31.13 says no mode: a start with the profile, as the page seeded it before
  expect(seededLaunch(tl(undefined, asked, 32_000), now)).toEqual({ at: now - 30_000, mode: "profile" });
  expect(seededLaunch(tl(null, asked, 32_000), now)).toEqual({ at: now - 30_000, mode: "profile" });
  // Steam not asked yet, or no start: nothing to take over
  expect(seededLaunch(tl("vanilla", [step("profile", "running", 0), step("steam", "next", null)], 1_000), now)).toBeNull();
  expect(seededLaunch(null, now)).toBeNull();
  // a Vanilla start's timeline holds Play without a bar (said as before)
  expect(isVanillaStart(tl("vanilla", asked, 32_000))).toBe(true);
  expect(isVanillaStart(tl("profile", asked, 32_000))).toBe(false);
  expect(isVanillaStart(tl(undefined, asked, 32_000))).toBe(false);
  expect(isVanillaStart(null)).toBe(false);
});

test("the backend's refusal of a second start is told apart from a failed start", () => {
  expect(isAlreadyStarting({ code: "busy", message: "The game is already starting.", detail: { kind: "already_starting" } })).toBe(true);
  // other busy answers, other refusals, and anything that is not a Kiln error end the start as before
  expect(isAlreadyStarting({ code: "busy", message: "Too many tasks." })).toBe(false);
  expect(isAlreadyStarting({ code: "busy", message: "x", detail: { kind: "tasks" } })).toBe(false);
  expect(isAlreadyStarting({ code: "game_running", message: "Close the game first." })).toBe(false);
  expect(isAlreadyStarting({ code: "refused", message: "x", detail: { kind: "already_starting" } })).toBe(false);
  expect(isAlreadyStarting(new Error("boom"))).toBe(false);
  expect(isAlreadyStarting(null)).toBe(false);
});

test("the browser mock follows a Vanilla start as the backend does, and holds the next start while Steam is asked", () => {
  setStartScript(ownerScript({ scale: 1, noProcess: true }));
  const g = "vanilla-guard-unit";
  const t0 = Date.now();
  mockBegin(g, "vanilla");
  // Play pressed, Steam not asked yet: a timeline (Vanilla, no cook), and nothing held
  const before = mockProgress(g, t0)!;
  expect(before.mode).toBe("vanilla");
  expect(before.steps.slice(0, 2).map((s) => s.id)).toEqual(["profile", "steam"]);
  expect(before.steps.some((s) => s.id === "cook" || s.id === "boot-snapshot")).toBe(false);
  expect(mockHoldsNextStart(g, false, t0)).toBe(false);
  mockAsked(g);
  expect(mockHoldsNextStart(g, false)).toBe(true);
  // the game's process is there, or the wait is over: nothing held
  expect(mockHoldsNextStart(g, true)).toBe(false);
  expect(mockHoldsNextStart(g, false, Date.now() + 5 * 60_000 + 1)).toBe(false);
  // Stop waiting / the start ended
  mockStartEnded(g);
  expect(mockHoldsNextStart(g, false)).toBe(false);
  expect(mockProgress(g)).toBeNull();
  // a Vanilla start whose game came is over: nothing of Kiln to follow
  setStartScript(ownerScript({ scale: 0.001 }));
  mockBegin(g, "vanilla");
  expect(mockProgress(g, Date.now() + 60_000)).toBeNull();
  mockStartEnded(g);
  setStartScript(null);
});

test("1.0 ShroudForge pass and game-data decode lines format cleanly alongside 33.x compatibility", () => {
  // 1.0 ShroudForge pass inside early-plugins: no double prefix or conflicting early-plugin count (3 of 5)
  const sfMod = step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: Alpha Stacker, 3 of 14", done: 3, total: 5 });
  expect(stepLine(sfMod)).toBe("Preparing the game's files: Alpha Stacker, 3 of 14");
  expect(displayStepLabel(sfMod)).toBe("Preparing the game's files: Alpha Stacker, 3 of 14");

  // Commas, non-Latin scripts, bidi overrides, Unicode line separators, and RTL Arabic names
  expect(cleanModName("Alpha\u202ESpoof\u2028Next\u2029End")).toBe("AlphaSpoof Next End");
  expect(stepLine(step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: Shields, Swords, and Staves, 5 of 14", done: 3, total: 5 })))
    .toBe("Preparing the game's files: Shields, Swords, and Staves, 5 of 14");
  expect(stepLine(step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: \u202E日本語モッド\u202C, 4 of 12", done: 3, total: 5 })))
    .toBe("Preparing the game's files: 日本語モッド, 4 of 12");
  expect(stepLine(step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: تعديل النار, 3 of 14", done: 3, total: 5 })))
    .toBe("Preparing the game's files: \u2068تعديل النار\u2069, 3 of 14");
  expect(displayTaskMessage("Preparing the game's files: Alpha\u202E\nBeta, 2 of 5", t))
    .toBe("Preparing the game's files: Alpha Beta, 2 of 5");
  expect(displayTaskMessage("Preparing the game's files: تعديل النار, 3 of 14", t))
    .toBe("Preparing the game's files: \u2068تعديل النار\u2069, 3 of 14");
  expect(stepLine(step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: writing game data", done: 3, total: 5 })))
    .toBe("Preparing the game's files: writing game data");
  expect(stepLine(step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files", done: 3, total: 5 })))
    .toBe("Preparing the game's files");

  // Play joining a running pre-start ShroudForge pass (cook step)
  expect(stepLine(step({ id: "cook", label: "Preparing the game's files: Alpha Stacker, 3 of 14", done: 3, total: 14 })))
    .toBe("Preparing the game's files: Alpha Stacker, 3 of 14");

  // 33.30 backward-compatible ShroudForge pass lines
  expect(parseStepDetail({ label: "Running the early plugins", detail: "ShroudForge: Alpha (v2) (3 of 14)" }))
    .toEqual({ kind: "sf-pass", modName: "Alpha (v2)", current: 3, total: 14 });
  // 33.x legacy early-plugins detail ("ShroudForge") keeps its original display untouched
  const legacySf = step({ id: "early-plugins", label: "Running the early plugins", detail: "ShroudForge", done: 3, total: 5 });
  expect(parseStepDetail(legacySf)).toBeNull();
  expect(stepLine(legacySf)).toBe("Running the early plugins: ShroudForge (3 of 5)");

  // 1.0 post-update game-data decode on step mods
  const decode = step({ id: "mods", label: "Reading the game's data after an update", detail: "62 %", done: 0, total: 0 });
  expect(isDataDecodeStep(decode)).toBe(true);
  expect(stepLine(decode)).toBe("Reading the game's data after an update: 62 %");
  expect(displayStepLabel(decode)).toBe("Reading the game's data after an update: 62 %");
});

test("a stalled game-data decode on step mods is reported as a quiet Kiln step, not the menu wait", () => {
  const mkQuiet = (s: StartStep): StartTimeline => ({
    phase: "quiet", started: "2026-12-24T12:00:00.000Z", atMs: 90_000, quietMs: 65_000, launcher: true, steps: [s], running: 0,
    estimate: { leftMs: null, starts: 0, same: false, slow: null, fraction: 0.7, byTime: false, stepsDone: 8, stepsPlanned: 14, usual: [] },
  });
  const menuWait = mkQuiet(step({ id: "mods", label: "Waiting for the game to load the mods", done: 0, total: 0 }));
  expect(quietIsKiln(menuWait)).toBe(false);
  expect(quietText(menuWait)).toMatch(/^The game is waiting at its menu/);

  const hungDecode = mkQuiet(step({ id: "mods", label: "Reading the game's data after an update", detail: "62 %", done: 0, total: 0 }));
  expect(quietIsKiln(hungDecode)).toBe(true);
  expect(quietText(hungDecode)).toContain("Reading the game's data after an update: 62 %");
  expect(quietText(hungDecode)).toContain("65 s");
});

test("1.0 start progress lines translate in all 11 launcher locales", () => {
  const locales = [
    ["en", en], ["de", de], ["es", es], ["fr", fr], ["it", it],
    ["ja", ja], ["ko", ko], ["pl", pl], ["pt-BR", ptBR], ["ru", ru], ["zh-CN", zhCN],
  ] as const;
  const sfMod = step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: Alpha Stacker, 3 of 14", done: 3, total: 5 });
  const sfCommit = step({ id: "early-plugins", label: "Running the early plugins", detail: "Preparing the game's files: writing game data", done: 3, total: 5 });
  const decode = step({ id: "mods", label: "Reading the game's data after an update", detail: "62 %", done: 0, total: 0 });
  try {
    for (const [code, dict] of locales) {
      registerLocale(code, dict);
      setLanguage(code);
      const a = stepLine(sfMod), b = stepLine(sfCommit), c = stepLine(decode);
      for (const s of [a, b, c]) expect(s).not.toContain("{");
      expect(a).toContain("Alpha Stacker");
      expect(a).toContain("3");
      expect(a).toContain("14");
      expect(c).toContain("62");
      if (code === "en") {
        expect(a).toBe("Preparing the game's files: Alpha Stacker, 3 of 14");
        expect(b).toBe("Preparing the game's files: writing game data");
        expect(c).toBe("Reading the game's data after an update: 62 %");
      } else {
        expect(a).not.toBe("Preparing the game's files: Alpha Stacker, 3 of 14");
        expect(b).not.toBe("Preparing the game's files: writing game data");
        expect(c).not.toBe("Reading the game's data after an update: 62 %");
      }
    }
  } finally {
    resetLocalesForTests();
  }
});
