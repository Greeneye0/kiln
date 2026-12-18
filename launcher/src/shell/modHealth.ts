// Mod Health (kiln#344): the issues behind Play's count, as one list for Play (Hearth Dusk's "N issues", Classic's
// Last boot) and the Logs page's Mod Health view (pages/logs/ModHealthView.tsx), so both always say the same number and
// show the same things. Pure: what launch_state said (the one answer both read) and the mod list.
//
// With a boot.json, an issue is: each mod or DLL that failed at that start (`launch_state.failed`, the same list as the
// Play page's notice: Kiln mods, native mods, Kiln plugins, chain.ini lines, Greeneye and the other engines' mods), with
// the kiln.log lines that name it (a failed Kiln mod's "[E] ... mod <id> ... not loaded: <reason>" line is that mod's,
// not one more issue); each boot.json error no kiln.log line or failure says; each other kind of kiln.log error line
// (its repeats are one issue, "logged N times"); the error lines past the 64 kinds kiln.log's count keeps; and, when
// native.json is of another start, boot.json's count of native mods that failed. Without any of those: the mods that are
// on and will not run in this game (the mod list's own word), as before.
import type { BootState, LogGroup, StartFailure } from "../api/commands";
import { t } from "../i18n";
import { causeLine } from "./startFailures";

/** failed: a mod or DLL that did not start; native: native mods counted in boot.json whose names are in another start's
 *  native.json; boot: a boot.json error; log: one kind of kiln.log error line; more: the error lines past the kinds kept;
 *  blocked: a mod that is on and will not run in this game. */
export type HealthKind = "failed" | "native" | "boot" | "log" | "more" | "blocked";
/** Where an issue was found: the start's own record (boot.json and the state files), kiln.log, or the mod list. */
export type HealthSource = "start" | "log" | "list";

export interface HealthIssue {
  /** Unique in one list: React's key and the Logs view's item. */
  key: string;
  kind: HealthKind;
  /** The mod's display name, a DLL's file name, or what the error line says. */
  title: string;
  /** One plain line: a failed mod's cause ("Needs an update..."), the error line as written, why a mod will not run. */
  detail: string;
  source: HealthSource;
  /** How many kiln.log lines say it (0: none). */
  times: number;
  /** The mod list's row ("<kind>/<id>"): a failed mod the list has, a mod that will not run. */
  modKey?: string;
  /** The kiln.log groups behind it (`LogGroup.key`): launch_health_log's entries attach by these. */
  logKeys: string[];
  /** A failed mod that needs an update, chose not to start or will not run: a warning; the rest are errors. */
  tone: "err" | "warn";
  /** The failure itself (kind failed). */
  failure?: StartFailure;
  /** How many things it stands for, when more than one (native: the native mods counted; more: the lines). */
  count?: number;
}

/** The rows the issues read: what `useMods` gives (shell/mods.ts ModRow). */
export interface HealthRow {
  key: string;
  kind: string | null;
  id: string;
  name: string;
  on: boolean;
  wontRun: string | null;
}

/** A failure's own reason is looked for in kiln.log's lines only when it says this much: "failed", "missing" (a chain
 *  line's status) or "did not start" would be found in lines about anything. */
const SPECIFIC_REASON = 16;
/** boot.json's error for the native mods that failed (native/core boot.cpp): the native failures say each of them. */
const NATIVE_COUNT = /^\d+ native mod\(s\) failed \(state\/native\.json\)$/;
/** Characters of an id (Kiln's mod ids: [a-z0-9][a-z0-9._-]*). */
const ID_CHAR = /[a-z0-9_-]/;

/** `needle` in `hay` (both lower case) as a whole: no character of a longer name before it (a letter, digit, `_`, `.`,
 *  `-`; a path's `\` or `/` is fine), no id character after it (a `.` after it only at a sentence's end). */
function whole(hay: string, needle: string): boolean {
  for (let at = hay.indexOf(needle); at >= 0; at = hay.indexOf(needle, at + 1)) {
    const before = at > 0 ? hay[at - 1] : "";
    const after = hay[at + needle.length] ?? "";
    const next = hay[at + needle.length + 1] ?? "";
    if (before && /[\p{L}\p{N}_.-]/u.test(before)) continue;
    if (ID_CHAR.test(after) || (after === "." && ID_CHAR.test(next))) continue;
    return true;
  }
  return false;
}

/** The line names the failed mod or DLL: Kiln.Host's "mod <id>" ("mod xhl-vein-mining 1.0.0 not loaded: ..."), or a
 *  DLL's file name (a Kiln plugin, a chain.ini line). */
function namesIt(f: StartFailure, line: string): boolean {
  const low = line.toLowerCase();
  const id = f.id.toLowerCase();
  if (!id) return false;
  return /\.dll$/.test(id) ? whole(low, id) : whole(low, `mod ${id}`);
}

/** The line has the failure's own reason, when that says enough ([SPECIFIC_REASON]). */
function hasReason(f: StartFailure, line: string): boolean {
  const r = f.reason?.trim() ?? "";
  return r.length >= SPECIFIC_REASON && line.includes(r.slice(0, 200));
}

/** What an error line says: without its `[E hh:mm:ss.fff] ` prefix. */
export function lineMessage(text: string): string {
  return text.replace(/^\[[A-Z](?: [^\]]*)?\] /, "");
}

/** The issues of the last start (with a boot.json), else the mods that will not run. `st.log` is kiln.log's count of
 *  that start (null: another start's, or none). */
export function healthIssues(st: BootState | null | undefined, rows: readonly HealthRow[]): HealthIssue[] {
  const start = startIssues(st, rows);
  if (start.length) return start;
  return rows.filter((r) => r.on && r.wontRun).map((r): HealthIssue => ({
    key: `blocked:${r.key}`, kind: "blocked", title: r.name, detail: r.wontRun!, source: "list", times: 0, modKey: r.key, logKeys: [], tone: "warn",
  }));
}

function startIssues(st: BootState | null | undefined, rows: readonly HealthRow[]): HealthIssue[] {
  const boot = st?.boot;
  if (!st || !boot) return [];
  const failed = st.failed ?? [];
  const log = st.log ?? null;
  const groups: LogGroup[] = log?.groups ?? [];
  // an older answer without groups: every error line is one "more" issue
  const ungrouped = !log ? 0 : log.groups ? log.ungrouped ?? 0 : log.errors;
  // each group belongs to the first failure it names, else the first whose reason it has
  const owner = new Map<string, number>();
  for (const g of groups) {
    const byName = failed.findIndex((f) => namesIt(f, g.text));
    const i = byName >= 0 ? byName : failed.findIndex((f) => hasReason(f, g.text));
    if (i >= 0) owner.set(g.key, i);
  }
  const out: HealthIssue[] = [];
  failed.forEach((f, i) => {
    const mine = groups.filter((g) => owner.get(g.key) === i);
    const row = rows.find((r) => r.kind === f.source && r.id === f.id);
    out.push({
      key: `failed:${f.source}:${f.id}:${i}`, kind: "failed", title: f.name || row?.name || f.id, detail: causeLine(f), source: "start",
      times: mine.reduce((n, g) => n + g.count, 0), modKey: row?.key, logKeys: mine.map((g) => g.key),
      tone: f.cause === "error" ? "err" : "warn", failure: f,
    });
  });
  // native.json of another start: boot.json still counts the native mods that failed (their names are not known)
  const natives = boot.native?.failed ?? 0;
  if (natives > 0 && !failed.some((f) => f.source === "native")) {
    out.push({ key: "native", kind: "native", title: t("play.problems.nativeFailed", { count: natives }), detail: t("logs.health.nativeOther"),
      source: "start", times: 0, logKeys: [], tone: "err", count: natives });
  }
  // boot.json's errors that no kiln.log line and no failure says (kiln.log is another start's, or Kiln logged none);
  // its "N native mod(s) failed (state/native.json)" (native/core boot.cpp) is the native mods above, not one more
  const nativeSaid = natives > 0 || failed.some((f) => f.source === "native");
  (boot.errors ?? []).forEach((e, i) => {
    const text = e.trim();
    if (!text || (nativeSaid && NATIVE_COUNT.test(text))) return;
    const said = text.slice(0, 200);
    if (groups.some((g) => g.text.includes(said)) || failed.some((f) => namesIt(f, text) || hasReason(f, text))) return;
    out.push({ key: `boot:${i}`, kind: "boot", title: text, detail: text, source: "start", times: 0, logKeys: [], tone: "err" });
  });
  for (const g of groups) {
    if (owner.has(g.key)) continue;
    out.push({ key: `log:${g.key}`, kind: "log", title: lineMessage(g.text), detail: g.text, source: "log", times: g.count, logKeys: [g.key], tone: "err" });
  }
  if (ungrouped > 0) {
    out.push({ key: "more", kind: "more", title: t("play.problems.more", { count: ungrouped }), detail: t("logs.health.moreDetail"),
      source: "log", times: ungrouped, logKeys: [], tone: "err", count: ungrouped });
  }
  return out;
}

/** Classic's Last boot words for the last start's issues ("1 mod failed, 2 errors since start"; `logged`: kiln.log of
 *  that start was read): failed mods, native mods, then errors (a failed Kiln plugin or chain.ini line, a boot error, a
 *  kind of kiln.log line, the lines past the kinds kept). */
export function lastBootText(issues: readonly HealthIssue[], logged: boolean): string {
  let mods = 0;
  let natives = 0;
  let errors = 0;
  for (const i of issues) {
    const source = i.failure?.source;
    if (i.kind === "failed") {
      if (source === "native") natives++;
      else if (source === "plugin" || source === "chain") errors++;
      else mods++;
    } else if (i.kind === "native") natives += i.count ?? 1;
    else if (i.kind === "more") errors += i.count ?? 1;
    else if (i.kind === "boot" || i.kind === "log") errors++;
  }
  const parts = [
    mods ? t("play.problems.modsFailed", { count: mods }) : "",
    natives ? t("play.problems.nativeFailed", { count: natives }) : "",
    errors ? (logged ? t("play.problems.errorsSinceStart", { count: errors }) : t("play.problems.errors", { count: errors })) : "",
  ].filter(Boolean);
  return parts.length ? parts.join(", ") : t("play.problems.none");
}

/** One issue in one line, for a hover: "Better Chests: mod better-chests: OnLoad failed (...)", "emf-dinput8.dll did not
 *  load", the error line (and how many times it was logged). */
export function issueLine(i: HealthIssue): string {
  const f = i.failure;
  if (f) {
    if (f.source === "chain") return t("play.problems.didNotLoad", { file: f.id });
    if (f.source === "plugin") return t("play.problems.plugin", { id: f.id, error: f.reason ?? t("play.problems.failed") });
    return `${i.title}: ${f.reason ?? t("play.problems.failed")}`;
  }
  if (i.kind === "log") return i.times > 1 ? `${i.detail} (${t("logs.health.times", { count: i.times })})` : i.detail;
  if (i.kind === "blocked") return `${i.title}: ${i.detail}`;
  return i.title;
}
