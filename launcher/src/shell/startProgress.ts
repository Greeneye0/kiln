// What a start is doing, in words (launch_progress, kiln_manage::start_progress; docs/kiln/launcher/app.md "What a start
// is doing"): the running step's line, the time left as a person reads it, where the number comes from, and what the
// bar says to a screen reader. Shared by the Play page, the top bar's pill, the mouth and the Deck's Home.
import type { LaunchMode, PreStart, StartStep, StartTimeline } from "../api/commands";
import { toKilnError } from "../api/shared";
import { t } from "../i18n";
import { displayTaskMessage } from "../ui/taskTitle";

/** The label launch_play gives the `steam` step of a direct start (src-tauri commands/launch.rs). */
export const DIRECT_STEP_LABEL = "Starting the game";
/** Canonical English label emitted by kiln.content while decoding game data after an update. */
export const DATA_DECODE_LABEL = "Reading the game's data after an update";

export type ParsedStepDetail =
  | { kind: "sf-pass"; modName: string | null; current: number; total: number }
  | { kind: "sf-commit" }
  | { kind: "sf-preparing" }
  | { kind: "data-decode"; percent: number };

const BIDI_AND_CONTROL = /[\u0000-\u001F\u007F-\u009F\u061C\u200E\u200F\u202A-\u202E\u2066-\u2069]/g;

/** Cleans a mod display name for single-line startup progress (strips control & bidi overrides, collapses spaces). */
export function cleanModName(raw: string): string {
  return raw.replace(BIDI_AND_CONTROL, " ").replace(/\s+/g, " ").trim();
}

function parseOfPair(raw: string): { current: number; total: number } | null {
  const m = raw.trim().match(/^(\d+)\s+of\s+(\d+)$/);
  if (!m) return null;
  const total = Number(m[2]);
  if (total <= 0) return null;
  return { current: Math.min(Number(m[1]), total), total };
}

function parsePercent(raw: string): number | null {
  const m = raw.trim().match(/^(\d{1,3})\s*%$/);
  if (!m) return null;
  const pct = Number(m[1]);
  return pct <= 100 ? pct : null;
}

/** Parses structured 1.0 (and backward-compatible 33.30) progress lines from a step's label/detail.
 *  Returns null for ordinary steps and legacy 33.x details like `("Running the early plugins", "ShroudForge")`. */
export function parseStepDetail(s: Pick<StartStep, "label" | "detail">): ParsedStepDetail | null {
  const label = s.label.trim();
  const detail = s.detail?.trim() ?? "";
  if (label === DATA_DECODE_LABEL && detail) {
    const pct = parsePercent(detail);
    if (pct !== null) return { kind: "data-decode", percent: pct };
  }
  const candidate = detail || label;
  if (candidate.startsWith(`${DATA_DECODE_LABEL}:`)) {
    const pct = parsePercent(candidate.slice(DATA_DECODE_LABEL.length + 1));
    if (pct !== null) return { kind: "data-decode", percent: pct };
  }
  if (candidate === "Preparing the game's files" || candidate === "ShroudForge: preparing" || candidate === "Preparing ShroudForge mods") {
    return { kind: "sf-preparing" };
  }
  if (candidate === "Preparing the game's files: writing game data" || candidate === "ShroudForge: writing game data") {
    return { kind: "sf-commit" };
  }
  if (candidate.startsWith("Preparing the game's files: ")) {
    const rest = candidate.slice("Preparing the game's files: ".length);
    const bare = parseOfPair(rest);
    if (bare) return { kind: "sf-pass", modName: null, ...bare };
    // Parse ", N of M" from the right so mod names with commas remain intact.
    const idx = rest.lastIndexOf(", ");
    if (idx >= 0) {
      const pair = parseOfPair(rest.slice(idx + 2));
      if (pair) {
        const modName = cleanModName(rest.slice(0, idx));
        return { kind: "sf-pass", modName: modName || null, ...pair };
      }
    }
    return null;
  }
  for (const prefix of ["ShroudForge: ", "Preparing ShroudForge mods: "]) {
    if (!candidate.startsWith(prefix)) continue;
    const rest = candidate.slice(prefix.length);
    const bare = parseOfPair(rest);
    if (bare) return { kind: "sf-pass", modName: null, ...bare };
    if (rest.endsWith(")")) {
      const idx = rest.lastIndexOf(" (");
      if (idx >= 0) {
        const pair = parseOfPair(rest.slice(idx + 2, -1));
        if (pair) {
          const modName = cleanModName(rest.slice(0, idx));
          return { kind: "sf-pass", modName: modName || null, ...pair };
        }
      }
    }
  }
  return null;
}

export function isDataDecodeStep(s: Pick<StartStep, "label" | "detail"> | null | undefined): boolean {
  return !!s && (s.label.trim() === DATA_DECODE_LABEL || parseStepDetail(s)?.kind === "data-decode");
}

function formatParsedDetail(parsed: ParsedStepDetail): string {
  switch (parsed.kind) {
    case "sf-pass":
      return parsed.modName
        ? t("shell.startProgress.sfPassMod", { mod: parsed.modName, current: parsed.current, total: parsed.total })
        : t("shell.startProgress.sfPassCount", { current: parsed.current, total: parsed.total });
    case "sf-commit":
      return t("shell.startProgress.sfPassCommit");
    case "sf-preparing":
      return t("shell.startProgress.sfPassPreparing");
    case "data-decode":
      return t("shell.startProgress.dataDecode", { pct: parsed.percent });
  }
}

/** Localized label for a step row or summary line (structured 1.0 ShroudForge pass / decode / cook). */
export function displayStepLabel(s: StartStep): string {
  const parsed = parseStepDetail(s);
  if (parsed) return formatParsedDetail(parsed);
  return s.id === "cook" ? displayTaskMessage(s.label, t) : s.label;
}

/** Phases in which the start is still going: the bar shows. `quiet` (no word from Kiln for 60 s) is not one: it is
 *  said as what it is, without a bar or a countdown (quietText). */
export const ACTIVE = new Set(["launcher", "waiting", "booting", "loading"]);
/** Steam was asked this long ago and no game came: the start is over (kiln_manage::start_progress::STEAM_WAIT_MS; the
 *  browser tests set a shorter one before the page loads, `window.__kilnSteamWaitMs`). */
export const STEAM_WAIT_MS: number = (globalThis as { __kilnSteamWaitMs?: number }).__kilnSteamWaitMs ?? 5 * 60_000;

/** The sentence of a start Kiln has said nothing about for 60 s (120 s in the early plugins). A client in its world is
 *  not given one: the launcher takes that start for over (kiln_manage::start_progress, phase ready). */
export function quietText(tl: StartTimeline): string {
  const s = tl.running != null ? tl.steps[tl.running] : null;
  const secs = Math.round((tl.quietMs ?? 0) / 1000);
  // a client that loads its mods only at the first world waits at `mods` with nothing done: the game is at its menu.
  // Do NOT treat a stalled game-data decode on step `mods` as the menu wait: report it as a silent Kiln step.
  if (s?.id === "mods" && !s.done && !isDataDecodeStep(s)) return t("shell.startProgress.quietMods");
  // Kiln's part is done (the last step): the game still loads, or its menu drew and Kiln did not see it (another mod's
  // hook over the menu); the start ends at the first world then
  if (s?.id === "game") return t("shell.startProgress.quietGame");
  return s ? t("shell.startProgress.quietLast", { secs, last: displayStepLabel(s) }) : t("shell.startProgress.quiet", { secs });
}
/** True when quietText's sentence is about Kiln itself (every one but the menu wait at `mods`): Play's elapsed line
 *  leaves it out (GameStateView.detailKiln). */
export function quietIsKiln(tl: StartTimeline): boolean {
  const s = tl.running != null ? tl.steps[tl.running] : null;
  return !(s?.id === "mods" && !s.done && !isDataDecodeStep(s));
}
/** The timeline is shown in place of the boot stages (a dev.26 runtime's `legacy` and the end states are not). */
export const showsProgress = (tl: StartTimeline | null | undefined): tl is StartTimeline => !!tl && ACTIVE.has(tl.phase);

/** (0.2.0-dev.31.13) When this launcher asked Steam (or started the game directly) for the start the backend still
 *  follows, on the clock `now` is read from: the timeline is the launcher's, its `steam` step runs (no game process
 *  yet) and the game does not run. Null otherwise. A page loaded again after its web process ended
 *  (src-tauri/src/webproc.rs) remembers no start: shell/play.ts seeds its wait from this, so Play is not offered again
 *  while Steam prepares the game (a second press could ask Steam again or start a second Proton). */
export function askedSteamAt(tl: StartTimeline | null | undefined, now: number): number | null {
  if (!tl || !tl.launcher || (tl.phase !== "launcher" && tl.phase !== "waiting")) return null;
  const steam = tl.steps.find((s) => s.id === "steam");
  if (!steam || steam.state !== "running" || steam.ms == null) return null;
  return now - Math.max(0, tl.atMs - steam.ms);
}

/** (0.2.0-dev.31.13) The wait a page loaded again takes over from the backend's timeline (askedSteamAt), with the start's
 *  mode: a Vanilla start is one too (the backend follows it and refuses a second start meanwhile), and its game is
 *  then shown as Vanilla, not as a Kiln start without Kiln. A timeline that does not say its mode is a start with the
 *  profile (the backend before 31.13). Null: no wait to take over. */
export function seededLaunch(tl: StartTimeline | null | undefined, now: number): { at: number; mode: LaunchMode } | null {
  const at = askedSteamAt(tl, now);
  return at == null ? null : { at, mode: tl?.mode ?? "profile" };
}

/** (0.2.0-dev.31.13) The backend refused a start because another start of the game is pending (Steam asked, no game
 *  yet; src-tauri commands/launch.rs `already_starting`): `busy` with `detail.kind` "already_starting". The pending
 *  start is not this Play's to end: no launch_end for it. */
export function isAlreadyStarting(e: unknown): boolean {
  const k = toKilnError(e);
  return k.code === "busy" && (k.detail as { kind?: unknown } | null | undefined)?.kind === "already_starting";
}

/** (0.2.0-dev.31.13) A Vanilla start's timeline (the backend follows it until its game is there): it holds Play while it
 *  waits for Steam, and is said as before, without a bar. */
export const isVanillaStart = (tl: StartTimeline | null | undefined): boolean => tl?.mode === "vanilla";

/** "about 40 s", "about 1 min 25 s", "a few seconds": rounded to 5 s above 20 s, whole seconds from 5 to 20 s. */
export function aboutText(ms: number): string {
  const s = ms / 1000;
  if (s < 5) return t("shell.startProgress.fewSeconds");
  const r = s > 20 ? Math.round(s / 5) * 5 : Math.round(s);
  return r >= 60
    ? (r % 60 ? t("shell.startProgress.aboutMinSec", { min: Math.floor(r / 60), sec: r % 60 }) : t("shell.startProgress.aboutMin", { min: Math.floor(r / 60) }))
    : t("shell.startProgress.aboutSec", { sec: r });
}

/** A step's duration: "0.6 s", "19 s", "1 min 19 s". */
export function tookText(ms: number): string {
  const s = ms / 1000;
  if (s < 10) return t("shell.startProgress.sec", { sec: s.toFixed(1) });
  const r = Math.round(s);
  return r >= 60
    ? (r % 60 ? t("shell.startProgress.minSec", { min: Math.floor(r / 60), sec: r % 60 }) : t("shell.startProgress.min", { min: Math.floor(r / 60) }))
    : t("shell.startProgress.sec", { sec: r });
}

/** "from your last 4 starts", "from your last start" (with other mods: "of this game"). */
export function basisText(tl: StartTimeline): string {
  const n = tl.estimate.starts;
  return tl.estimate.same ? t("shell.startProgress.basisSame", { count: n }) : t("shell.startProgress.basisOther", { count: n });
}

/** The steps of a kiln-mode start's startup pass (kiln-eml progress.rs PassStep), by the state file's `step`. */
const SF_STEPS: Record<string, () => string> = {
  checking: () => t("shell.startProgress.sfStepChecking"),
  mods: () => t("shell.startProgress.sfStepMods"),
  verify: () => t("shell.startProgress.sfStepVerify"),
  write: () => t("shell.startProgress.sfStepWrite"),
  save: () => t("shell.startProgress.sfStepSave"),
};

/** What kiln-eml says before the game's window exists (`launch_prestart`): a kiln-mode start's startup pass in the
 *  launcher's language, by its step ("Preparing ShroudForge mods for Kiln's interpreter: checking the prepared game data
 *  (3 of 5)."); anything else as kiln-manage worded it. */
export function preStartLine(prep: PreStart): string {
  if (prep.stage !== "startup" || prep.label === "Preparing the game data for EML mods") return prep.message;
  const word = prep.step && Object.hasOwn(SF_STEPS, prep.step) ? SF_STEPS[prep.step] : undefined;
  if (!word) return t("shell.startProgress.sfStartup");
  const n = prep.stepNumber ?? 0, total = prep.steps ?? 0;
  return n > 0 && total >= n ? t("shell.startProgress.sfStartupStep", { step: word(), n, total }) : t("shell.startProgress.sfStartupStepOnly", { step: word() });
}

/** "Starting Kiln's services: kiln-vfx, building 85 materials (14 of 31)". */
export function stepLine(s: StartStep, prep?: PreStart | null): string {
  // kiln-eml's own progress is the detail of the early plugins (it is the finer source there)
  if (s.id === "early-plugins" && prep) return preStartLine(prep).replace(/[.。]$/, "");
  const parsed = parseStepDetail(s);
  if (parsed) return formatParsedDetail(parsed);
  const label = s.id === "cook" ? displayTaskMessage(s.label, t) : s.label;
  const detail = s.detail ? s.detail.replace(/: /g, ", ") : "";
  const counted = s.id !== "cook" && !!s.total;
  const done = Math.min(s.done ?? 0, s.total ?? 0), total = s.total;
  if (detail && counted) return t("shell.startProgress.stepDetailCount", { label, detail, done, total });
  if (detail) return t("shell.startProgress.stepDetail", { label, detail });
  if (counted) return t("shell.startProgress.stepCount", { label, done, total });
  return label;
}

export interface StartWords {
  /** The running step's line, or the sentence of a state that is not progress. */
  line: string;
  /** "About 40 s left", the first start's sentence, "taking longer than usual (usually 19 s)". */
  left: string;
  /** Where the number comes from (on hover). */
  basis: string | null;
  /** 0..100 for the bar. */
  pct: number;
  /** The bar's aria-valuetext. */
  valueText: string;
  /** Short: the pill and the mouth ("about 40 s left", "step 5 of 14"). */
  short: string;
  /** Step N of M. */
  stepOf: string;
  first: boolean;
}

/** The words for a timeline. Its fraction is the launcher's, kept from moving back per install and start
 *  (kiln_manage::start_progress::Steady): the window draws it as it comes. */
export function startWords(tl: StartTimeline, prep?: PreStart | null): StartWords {
  const fraction = tl.phase === "ready" ? 1 : tl.estimate.fraction;
  const e = tl.estimate;
  const running = tl.running != null ? tl.steps[tl.running] : null;
  const pct = Math.round(Math.max(0, Math.min(1, fraction)) * 100);
  const n = Math.min(e.stepsPlanned, e.stepsDone + (running ? 1 : 0));
  const stepOf = t("shell.startProgress.stepOf", { n: Math.max(1, n), total: e.stepsPlanned });
  let line = running ? stepLine(running, prep) : t("shell.gameState.starting");
  // the game's process exists, Kiln has not said anything yet (a 0.2.0-dev.26 runtime never does: its boot.json then
  // ends the bar, as it ended "Waiting for Kiln to boot" before)
  if (tl.phase === "waiting") line = t("shell.gameState.waitingBoot");
  const first = e.leftMs === null;
  let left: string;
  let short: string;
  if (tl.steamSlow) {
    // Steam took the start a minute ago and the game's process does not exist yet: no number, and why. A direct start
    // (the launcher's step label for it, launch_play) is slow for another reason: Proton makes the prefix first.
    const direct = tl.steps.some((s) => s.id === "steam" && s.label === DIRECT_STEP_LABEL);
    left = direct ? t("shell.startProgress.directSlow") : t("shell.startProgress.steamSlow");
    short = direct ? t("shell.startProgress.directSlowShort") : t("shell.startProgress.steamSlowShort");
  } else if (first) {
    left = t("shell.startProgress.firstStart", { stepOf });
    short = t("shell.startProgress.stepOfShort", { n: Math.max(1, n), total: e.stepsPlanned });
  } else if (e.slow) {
    const slow = tl.steps.find((s) => s.id === e.slow!.id);
    const step = slow ? (isDataDecodeStep(slow) ? t("shell.startProgress.dataDecodeStep") : slow.label) : t("shell.startProgress.thisStep");
    const usual = tookText(e.slow.usualMs);
    left = e.leftMs! > 0 ? t("shell.startProgress.slowThen", { step, usual, about: aboutText(e.leftMs!) }) : t("shell.startProgress.slow", { step, usual });
    short = t("shell.startProgress.slowShort");
  } else {
    left = t("shell.startProgress.left", { about: cap(aboutText(e.leftMs!)) });
    short = t("shell.startProgress.leftShort", { about: aboutText(e.leftMs!) });
  }
  const valueText = first ? t("shell.startProgress.valueFirst", { stepOf, line }) : t("shell.startProgress.value", { pct, short, line });
  return { line, left, basis: first ? null : basisText(tl), pct, valueText, short, stepOf, first };
}

const cap = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

/** What a step row says on the right: what it took, that it runs (and what it usually takes), what it usually takes. */
export function stepTime(s: StartStep): string {
  if (s.state === "done") return s.tookMs != null ? tookText(s.tookMs) : t("shell.startProgress.done");
  if (s.state === "running") return s.usualMs != null ? t("shell.startProgress.usually", { took: tookText(s.usualMs) }) : t("shell.startProgress.now");
  if (s.state === "skipped") return t("shell.startProgress.notNeeded");
  return s.usualMs != null ? t("shell.startProgress.usually", { took: tookText(s.usualMs) }) : "";
}
