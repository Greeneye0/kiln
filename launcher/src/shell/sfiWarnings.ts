// the warning before Play. Every start this launcher asks for (the shell's Play and its
// pilot light, the Play page, Play once, the Deck's Home, a modpack offer's Launch) goes through launchWithPreflight
// after its own steps (switch back, cook, the boot game-data step): launch_play runs the start up to its check (the
// prepare: with warnings it opens nothing and answers them as a preflight with a one-start token, consent_required;
// without, it starts as before); with warnings, the dialog (components/SfiWarningDialog.tsx) waits for
// the player, and only "Continue without these mods" confirms that exact token (launch_confirm). Nothing else
// acknowledges a warning: not Settings' folder notes, not an earlier activation notice dismissed, not a toast. The
// backend stays the authority: launch_play itself refuses a start whose warnings nobody acknowledged
// (kiln_manage::sfi_launch).
//
// Rules the backend sets and this follows:
// - Any confirm uses its token up, refused, busy or failed ones too: a later try prepares again (the next Play).
// - A confirm that finds the warnings changed answers consent_required with the new preflight in detail.preflight:
//   that is a new dialog, never a confirm of its own.
// - While the dialog waits the start goes on being timed (launch_begin's timeline stays); a consent_required between
//   two dialogs does not end it. Only the end of the whole start ends it: Cancel, a refusal, a failure (play.ts and
//   ModpackOffer call launch_end then, as before).
// - launch_cancel is not bound to a window: the token is 32 random bytes only the window that prepared it was given,
//   and a cancel can only drop a start, never open one. A window cancels only tokens it holds.
//
// Kiln Doctor's quick check (0.2.0-dev.33, doctor_quick; docs/kiln/launcher/doctor.md "Before each Play") runs before
// every prepare: cheap reads only (file sizes against Steam's record, other loaders, chain.ini,
// Kiln's own files). What it finds shows with Fix (the Doctor page's own confirmed repair; the start is dropped) and
// Play anyway. It never blocks a start by itself: an error, no answer within DOCTOR_QUICK_WAIT_MS or no dialog host
// lets the start go on. (0.2.0-dev.33.13) The player's Play anyway is remembered per finding and game (its fingerprint,
// in this launcher's localStorage): the next starts do not ask again while that finding stays as it was; any change (a
// data file's size, another repair record) is another fingerprint and asks at once. The Doctor page still lists it all.
import { useEffect } from "react";
import { create } from "zustand";
import * as api from "../api/commands";
import type { BuildCheck, DoctorFinding, DoctorQuick, GameId, KilnError, LaunchRequest, LaunchResult, MemoryNotice, Preflight, StartWarning, VoxelEnvelopeReport } from "../api/commands";
import { t } from "../i18n";
import { MEMORY_NOTICE_WAIT_MS } from "./memoryNotice";
import { MIN_SAFE_KILN_VERSION, isBelowDynamicVoxelStore } from "./voxelGuard";

type StartWarningRequest =
  | { kind: "no-profile" }
  | { kind: "sfi"; preflight: Preflight; round: number }
  | { kind: "unverified-build"; build: string }
  | { kind: "doctor"; quick: DoctorQuick }
  | { kind: "memory-commit"; gameId: GameId; notice: MemoryNotice }
  | { kind: "vanilla-voxel-guard"; gameId: GameId; report: VoxelEnvelopeReport }
  | { kind: "rollback-voxel-guard"; gameId: GameId; targetVersion: string; report: VoxelEnvelopeReport };

export type StartAsk = StartWarningRequest & { id: number; answer: (go: boolean) => void };

/** The dialogs waiting, the oldest shown first, and how many dialog hosts are mounted (AppShell, DeckApp). */
export const useStartWarnings = create<{ asks: StartAsk[]; hosts: number }>(() => ({ asks: [], hosts: 0 }));

let seq = 0;

/** Shows the warnings and waits for the player: true for "Continue without these mods", false for Cancel, Escape,
 *  back, a click beside the dialog or the dialog going away. With no host mounted, false at once: a start nobody could
 *  look at is never confirmed. */
function queueStartWarning(warning: StartWarningRequest): Promise<boolean> {
  if (useStartWarnings.getState().hosts <= 0) return Promise.resolve(false);
  return new Promise<boolean>((resolve) => {
    const id = ++seq;
    const answer = (go: boolean) => {
      useStartWarnings.setState((s) => ({ asks: s.asks.filter((a) => a.id !== id) }));
      resolve(go);
    };
    useStartWarnings.setState((s) => ({ asks: [...s.asks, { ...warning, id, answer }] }));
  });
}

export function askStartWarnings(preflight: Preflight, round = 0): Promise<boolean> {
  return queueStartWarning({ kind: "sfi", preflight, round });
}

/** Pre-vanilla launch warning when local saves exceed vanilla Enshrouded's building-memory envelope. */
export function askVanillaVoxelGuard(gameId: GameId, report: VoxelEnvelopeReport): Promise<boolean> {
  return queueStartWarning({ kind: "vanilla-voxel-guard", gameId, report });
}

/** Pre-rollback warning when switching/rolling back Kiln below 0.2.0-dev.33.10 with overgrown local saves. */
export function askRollbackVoxelGuard(gameId: GameId, targetVersion: string, report: VoxelEnvelopeReport): Promise<boolean> {
  return queueStartWarning({ kind: "rollback-voxel-guard", gameId, targetVersion, report });
}

/** Missing or partial results need a distinct warning. Never substitute an empty mock scan. */
async function voxelWarning(gameId: GameId, scan: NonNullable<StartIo["voxelEnvelope"]>): Promise<VoxelEnvelopeReport | null> {
  const report = await scan(gameId).catch(() => null);
  if (!report) return { incomplete: true, worlds: [], minSafeKilnVersion: MIN_SAFE_KILN_VERSION, chunkThreshold: 25_000, mibThreshold: 26 };
  return report.incomplete || report.worlds.length ? report : null;
}

export async function confirmRollbackVoxelSafety(gameId: GameId, targetVersion: string): Promise<boolean> {
  if (!isBelowDynamicVoxelStore(targetVersion)) return true;
  const report = await voxelWarning(gameId, api.savesVoxelEnvelope);
  return !report || askRollbackVoxelGuard(gameId, targetVersion, report);
}

/** With Kiln installed but no profile selected, starting with just the game folder is a choice, not a fallback. */
export async function confirmProfileChoice(req: LaunchRequest, installed: boolean): Promise<void> {
  if (installed && req.mode === "profile" && !req.profileId && !(await queueStartWarning({ kind: "no-profile" }))) throw canceledStart();
}

function profileRefusal(e: unknown): unknown {
  const k = api.toKilnError(e);
  return (k.detail as { profileNotReady?: boolean } | null)?.profileNotReady
    ? { ...k, message: t("shell.play.profileNotReady", { reason: k.message }) } : e;
}

function askUnverifiedBuild(build: string): Promise<boolean> {
  return queueStartWarning({ kind: "unverified-build", build });
}

/** How long a start waits at most for Kiln Doctor's quick check (its own limit is 500 ms; it usually answers in some
 *  tens): past it, the start goes on. */
export const DOCTOR_QUICK_WAIT_MS = 1000;

/** Kiln Doctor's quick check found something: true for Play anyway, false for Fix (the dialog opens the Doctor page)
 *  or Cancel. With no dialog host the start goes on: the quick check never stops a start nobody could look at. */
export function askDoctorQuick(quick: DoctorQuick): Promise<boolean> {
  if (useStartWarnings.getState().hosts <= 0) return Promise.resolve(true);
  return queueStartWarning({ kind: "doctor", quick });
}

/** Windows commit limit is >= 1 GB short: asks once to confirm (Start anyway / Cancel). With no dialog host,
 *  continues immediately so nothing ever refuses a start. */
export function askMemoryCommit(gameId: GameId, notice: MemoryNotice): Promise<boolean> {
  if (useStartWarnings.getState().hosts <= 0) return Promise.resolve(true);
  return queueStartWarning({ kind: "memory-commit", gameId, notice });
}

/** What the quick check shows before a start: its problems and warnings (notes wait for the Doctor page). Also of a
 *  check that ran out of time: what it found by then is certain. */
export function quickShown(q: DoctorQuick | null | undefined): DoctorFinding[] {
  return !q ? [] : q.findings.filter((f) => f.level === "warning" || f.level === "problem");
}

// ---------------------------------------------------------------- Play anyway, remembered (0.2.0-dev.33.13)

/** Where Play anyway answers are kept (tests give their own). */
export type PlayedStore = Pick<Storage, "getItem" | "setItem">;
/** localStorage: `[[gameId, [fingerprint, ...]], ...]`, the game answered last at the end. */
export const PLAYED_ANYWAY_KEY = "kiln.doctor.playAnyway";
/** At most this many fingerprints per game and this many games are kept (the oldest go first). */
export const PLAYED_ANYWAY_MAX = 32;
export const PLAYED_ANYWAY_GAMES = 16;
const FINGERPRINT = /^[0-9a-f]{64}$/;
const fingerprintOf = (f: DoctorFinding): string | null => (typeof f.fingerprint === "string" && FINGERPRINT.test(f.fingerprint) ? f.fingerprint : null);

/** This page's localStorage, read when used (none: nothing is remembered, every start asks). */
export const pageStore: PlayedStore = {
  getItem: (key) => { try { return typeof localStorage === "undefined" ? null : localStorage.getItem(key); } catch { return null; } },
  setItem: (key, value) => { try { if (typeof localStorage !== "undefined") localStorage.setItem(key, value); } catch { /* full or blocked: not remembered */ } },
};

/** The kept answers, newest game last. Anything unreadable or malformed is no answer (the dialog asks again). */
export function loadPlayedAnyway(store: PlayedStore | null | undefined): [string, string[]][] {
  try {
    const v: unknown = JSON.parse(store?.getItem(PLAYED_ANYWAY_KEY) ?? "[]");
    if (!Array.isArray(v)) return [];
    const out: [string, string[]][] = [];
    for (const e of v) {
      if (!Array.isArray(e) || e.length !== 2 || typeof e[0] !== "string" || !e[0] || !Array.isArray(e[1])) continue;
      const fps = [...new Set((e[1] as unknown[]).filter((x): x is string => typeof x === "string" && FINGERPRINT.test(x)))].slice(-PLAYED_ANYWAY_MAX);
      if (fps.length && !out.some(([g]) => g === e[0])) out.push([e[0], fps]);
    }
    return out.slice(-PLAYED_ANYWAY_GAMES);
  } catch { return []; }
}

function savePlayedAnyway(store: PlayedStore | null | undefined, played: [string, string[]][]): void {
  const kept = played.filter(([, fps]) => fps.length).slice(-PLAYED_ANYWAY_GAMES).map(([g, fps]): [string, string[]] => [g, fps.slice(-PLAYED_ANYWAY_MAX)]);
  try { store?.setItem(PLAYED_ANYWAY_KEY, JSON.stringify(kept)); } catch { /* no storage: the next start asks again */ }
}

/** The player answered Play anyway to `findings` of `gameId`: remember their fingerprints (findings without one are
 *  never remembered: they ask every time). */
export function rememberPlayAnyway(gameId: GameId, findings: readonly DoctorFinding[], store: PlayedStore | null | undefined): void {
  const fps = findings.map(fingerprintOf).filter((x): x is string => !!x);
  if (!fps.length || !store) return;
  const played = loadPlayedAnyway(store);
  const before = played.find(([g]) => g === gameId)?.[1] ?? [];
  savePlayedAnyway(store, [...played.filter(([g]) => g !== gameId), [gameId, [...before.filter((x) => !fps.includes(x)), ...fps]]]);
}

/** `findings` less those the player answered Play anyway to for `gameId` while they stay unchanged. */
export function notPlayedAnyway(gameId: GameId, findings: readonly DoctorFinding[], store: PlayedStore | null | undefined): DoctorFinding[] {
  const known = new Set(loadPlayedAnyway(store).find(([g]) => g === gameId)?.[1] ?? []);
  return findings.filter((f) => { const fp = fingerprintOf(f); return !fp || !known.has(fp); });
}

/** A complete quick check (in time, nothing skipped): answers whose finding is no longer there are forgotten, so the
 *  same problem coming back later asks again. A partial check forgets nothing. */
export function forgetChangedPlayAnyway(quick: DoctorQuick, store: PlayedStore | null | undefined): void {
  if (!store || quick.timedOut || quick.skipped.length) return;
  const played = loadPlayedAnyway(store);
  const list = played.find(([g]) => g === quick.gameId)?.[1];
  if (!list) return;
  const now = new Set(quick.findings.map(fingerprintOf).filter(Boolean));
  const kept = list.filter((fp) => now.has(fp));
  if (kept.length === list.length) return;
  savePlayedAnyway(store, played.map(([g, fps]): [string, string[]] => [g, g === quick.gameId ? kept : fps]));
}

/** The quick check dialog's Play anyway (desktop and Deck): remembers what it showed for that game, then goes on. */
export function playAnyway(ask: Extract<StartAsk, { kind: "doctor" }>, store: PlayedStore | null = pageStore): void {
  rememberPlayAnyway(ask.quick.gameId, ask.quick.findings, store);
  ask.answer(true);
}

/** `p`'s value, or null when it fails or takes longer than `ms`. */
function within<T>(p: Promise<T>, ms: number): Promise<T | null> {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(null), ms);
    p.then((v) => { clearTimeout(timer); resolve(v); }, () => { clearTimeout(timer); resolve(null); });
  });
}

/** For a dialog host: counts it while mounted, and cancels outstanding consent requests when the last one goes.
 *  The dialog to show now (null: none). */
export function useStartWarningHost(): StartAsk | null {
  useEffect(mountStartWarningHost, []);
  return useStartWarnings((s) => s.asks[0] ?? null);
}

/** Counts one host; the function it returns takes it away again (only a Doctor hint or memory notice can continue without consent). */
export function mountStartWarningHost(): () => void {
  useStartWarnings.setState((s) => ({ hosts: s.hosts + 1 }));
  return () => {
    useStartWarnings.setState((s) => ({ hosts: s.hosts - 1 }));
    if (useStartWarnings.getState().hosts <= 0) useStartWarnings.getState().asks.forEach((a) => a.answer(a.kind === "doctor" || a.kind === "memory-commit"));
  };
}

/** The message of the error a canceled start ends with (no toast: the player chose it). */
export const START_CANCELED = "The start was canceled before the game was opened.";
export const canceledStart = (): KilnError => ({ code: "canceled", message: START_CANCELED });
export function isCanceledStart(e: unknown): boolean {
  const k = e as Partial<KilnError> | null;
  return !!k && k.code === "canceled" && k.message === START_CANCELED;
}

/** The new preflight a consent_required carries (launch_play's or launch_confirm's), or null. */
export function preflightOf(e: unknown): Preflight | null {
  const k = e as { code?: unknown; detail?: { preflight?: Preflight } } | null;
  const p = k?.code === "consent_required" ? k.detail?.preflight : undefined;
  return p && typeof p.token === "string" && Array.isArray(p.warnings) ? p : null;
}

/** A preflight of another game than the one asked for: refused, nothing confirmed. */
const otherGame = (): KilnError => ({ code: "refused", message: t("sfBackend.startWarning.otherGame") });

/** (0.2.0-dev.33.2) "Back up saves before Play when mods change" (Settings > Game & Kiln > Games, `backUpSaves`) as a
 *  start's request: with the switch off the start asks for no copy of the saves (`skipBackup`, launch step 3 of
 *  docs/kiln/launcher/contracts.md), whatever mode it is. On: the request as the caller made it (a caller's own
 *  `skipBackup` stays). A copy: the caller's request is not changed. */
export function withSaveBackup(req: LaunchRequest, backUpSaves: boolean): LaunchRequest {
  return backUpSaves || req.skipBackup ? req : { ...req, skipBackup: true };
}

/** The commands the check before Play uses (tests give their own). */
export interface StartIo {
  /** The player's "Back up saves before Play" switch (none: on). A read that fails counts as on: a copy is the safe side. */
  backUpSaves?: () => Promise<boolean>;
  gameBuild?: (gameId: GameId) => Promise<BuildCheck | null>;
  /** Kiln Doctor's quick check (none: not asked). */
  doctorQuick?: (gameId: GameId) => Promise<DoctorQuick | null>;
  /** Where the player's Play anyway answers to it are kept (none: nothing remembered, every finding asks). */
  played?: PlayedStore | null;
  /** Local save voxel-envelope check for vanilla starts (none: not asked). */
  voxelEnvelope?: (gameId: GameId) => Promise<VoxelEnvelopeReport | null>;
  /** Advisory pre-Play memory check (none: not asked). Only a short Windows commit limit asks to confirm; errors never block. */
  memoryNotice?: (gameId: GameId, profileId?: string | null) => Promise<MemoryNotice | null>;
  /** Marks a shown/confirmed memory notice seen for this mod list and gap. */
  memoryNoticeAck?: (gameId: GameId, modSetHash: string, maxShortBytes: number) => Promise<unknown>;
  play: (gameId: GameId, req: LaunchRequest) => Promise<LaunchResult>;
  confirm: (gameId: GameId, token: string, req: LaunchRequest) => Promise<LaunchResult>;
  cancel: (gameId: GameId, token: string) => Promise<boolean>;
}
const apiIo: StartIo = {
  backUpSaves: async () => (await api.appSettingsGet()).backUpSaves !== false,
  gameBuild: async (gameId) => (await api.gameStatus(gameId)).build ?? null,
  doctorQuick: api.doctorQuick,
  played: pageStore,
  voxelEnvelope: api.savesVoxelEnvelope,
  memoryNotice: api.memoryNoticeGet,
  memoryNoticeAck: api.memoryNoticeAck,
  play: api.launchPlay,
  confirm: api.launchConfirm,
  cancel: api.launchCancel,
};

/** The start of `req` in `gameId` with the check before Play: launch_play (the prepare), the dialog when it answers
 *  warnings, confirm of exactly that token. A changed set of warnings (consent_required with a new preflight) is a new dialog. Cancel
 *  drops the token and rejects with canceledStart(); any other failure rejects as it came (its token cancelled, in
 *  case the confirm never reached the backend). `gameId` travels with the call: never a closure's game. */
export async function launchWithPreflight(gameId: GameId, req: LaunchRequest, ask: typeof askStartWarnings = askStartWarnings, io: StartIo = apiIo, askBuild = askUnverifiedBuild,
  askDoctor = askDoctorQuick, askVoxel = askVanillaVoxelGuard, askMemory = askMemoryCommit): Promise<LaunchResult> {
  // A retry/preflight may carry an earlier answer. Only this invocation's actual Continue can acknowledge this start.
  req = { ...req };
  delete req.unverifiedBuild;
  // the player's switch for Play's own copy of the saves: the prepare and its confirm carry the same request
  req = withSaveBackup(req, io.backUpSaves ? await io.backUpSaves().catch(() => true) : true);
  if (req.mode === "vanilla" && io.voxelEnvelope) {
    const report = await voxelWarning(gameId, io.voxelEnvelope);
    if (report && !(await askVoxel(gameId, report))) throw canceledStart();
  }
  if (req.mode === "profile" || req.mode === "once") {
    const build = await io.gameBuild?.(gameId).catch(() => null);
    if (build && !build.known && (build.policy ?? "ask") === "ask") {
      if (!(await askBuild(build.sha256.slice(0, 8)))) throw canceledStart();
      // the player's Continue goes with this start (its prepare and its confirm): the game then does not ask again.
      // A copy: the caller's request stays as it was, so the next Play asks again.
      req = { ...req, unverifiedBuild: build.sha256 };
    }
  }
  // Advisory only. Keep explicit Cancel/Fix separate from a failed check or a lost dialog host.
  let proceed = true;
  try {
    const quick = io.doctorQuick ? await within(io.doctorQuick(gameId), DOCTOR_QUICK_WAIT_MS) : null;
    if (quick && quick.gameId === gameId) {
      // answers whose finding changed are forgotten first; what the player let pass unchanged does not ask again
      forgetChangedPlayAnyway(quick, io.played);
      const shown = notPlayedAnyway(gameId, quickShown(quick).filter(f => req.mode === "profile" || req.mode === "once" || f.check === "game-data"), io.played);
      if (shown.length) proceed = await askDoctor({ ...quick, findings: shown });
    }
  } catch { /* Play can proceed without Doctor. The normal launch consent checks still run below. */ }
  if (!proceed) throw canceledStart();
  // Advisory memory check: ONLY a short Windows commit limit asks to confirm; RAM/VRAM notes never block Play, and
  // any error or timeout lets the start continue immediately.
  if (io.memoryNotice && (req.mode === "profile" || req.mode === "once")) {
    let memoryProceed = true;
    try {
      const notice = await within(io.memoryNotice(gameId, req.profileId ?? null), MEMORY_NOTICE_WAIT_MS);
      if (notice?.confirmCommit) {
        memoryProceed = await askMemory(gameId, notice);
        if (memoryProceed) void io.memoryNoticeAck?.(gameId, notice.profile.modSetHash, notice.maxShortBytes).catch(() => {});
      } else if (notice?.showNote) {
        void io.memoryNoticeAck?.(gameId, notice.profile.modSetHash, notice.maxShortBytes).catch(() => {});
      }
    } catch { /* never refuse a start on memory check errors */ }
    if (!memoryProceed) throw canceledStart();
  }
  // launch_play is the prepare: it runs the start up to the check and opens nothing while warnings wait (answering
  // them as a preflight); without warnings it starts at once, so a start with nothing to say costs one refresh, not two
  let p: Preflight;
  try {
    return await io.play(gameId, req);
  } catch (e) {
    const first = preflightOf(e);
    if (!first) throw profileRefusal(e);
    p = first;
  }
  for (let round = 0; ; round++) {
    if (p.gameId !== gameId) {
      await io.cancel(p.gameId, p.token).catch(() => false);
      throw otherGame();
    }
    // every preflight is shown (a changed set too), never confirmed on its own
    const go = await ask(p, round).catch(() => false);
    if (!go) {
      await io.cancel(gameId, p.token).catch(() => false);
      throw canceledStart();
    }
    try {
      return await io.confirm(gameId, p.token, req);
    } catch (e) {
      const next = preflightOf(e);
      if (!next) {
        await io.cancel(gameId, p.token).catch(() => false);
        throw profileRefusal(e);
      }
      p = next;
    }
  }
}

// ---------------------------------------------------------------- what the dialog says

/** The strongest thing the warnings say, for the dialog's lead: save (a save-sensitive package is off), check (Kiln
 *  could not check everything), or plain (mods do not run). */
export function strongest(warnings: readonly StartWarning[]): "save" | "check" | "plain" {
  if (warnings.some((w) => w.severity === "save-warning" || w.package?.saveSensitive)) return "save";
  if (warnings.some((w) => w.severity === "infrastructure-error")) return "check";
  return "plain";
}

/** A package as the dialog names it: "Quiver (ammo-slots 0.8.2)", "ammo-slots 0.8.2". */
export function packageLabel(id: string, version?: string | null, name?: string | null): string {
  const iv = version ? `${id} ${version}` : id;
  return name && name !== id ? `${name} (${iv})` : iv;
}

/** One warning as the dialog lists it: its heading, its lines (each in full), whether it is about save data. */
export interface WarningText {
  key: string;
  title: string;
  lines: string[];
  save: boolean;
}

export function warningText(w: StartWarning, i = 0): WarningText {
  const lines: string[] = [];
  const save = w.severity === "save-warning" || !!w.package?.saveSensitive;
  const key = `${i}:${w.kind}:${w.code}:${w.package?.id ?? w.previous?.id ?? ""}`;
  if (w.kind === "package-skipped" && w.package) {
    const p = w.package;
    for (const r of p.reasons.length ? p.reasons : [{ code: w.code, message: w.message }]) lines.push(r.message);
    const parts = [p.data && t("sfBackend.startWarning.partData"), p.lua && t("sfBackend.startWarning.partLua"), p.dlls.length && t("sfBackend.startWarning.partDlls", { list: p.dlls.join(", ") })].filter(Boolean) as string[];
    if (parts.length) lines.push(t("sfBackend.startWarning.parts", { list: parts.join(" · ") }));
    if (p.data) lines.push(t("sfBackend.startWarning.dataNotApplied"));
    if (w.causedBy?.length) lines.push(t("sfBackend.startWarning.chain", { chain: w.causedBy.join(" → ") }));
    lines.push(t("sfBackend.startWarning.folder", { root: p.root }));
    if (w.previous) lines.push(t("sfBackend.startWarning.wasActive", { launch: w.previous.fromLaunchId ?? t("sfBackend.startWarning.unknownStart") }));
    if (save) lines.push(p.saveSensitive || w.previous ? t("sfBackend.startWarning.saveLine") : t("sfBackend.startWarning.saveUnknown"));
    return { key, title: t("sfBackend.startWarning.skipped", { name: packageLabel(p.id, p.version) }), lines, save };
  }
  if (w.kind === "start-refused") {
    lines.push(w.message);
    if (w.packages?.length) lines.push(t("sfBackend.startWarning.notStarted", { list: w.packages.join(", ") }));
    return { key, title: t("sfBackend.startWarning.refused"), lines, save };
  }
  if (w.kind === "previously-active-off" && w.previous) {
    const p = w.previous;
    lines.push(t("sfBackend.startWarning.offNow"));
    lines.push(t("sfBackend.startWarning.wasActive", { launch: p.fromLaunchId ?? t("sfBackend.startWarning.unknownStart") }));
    lines.push(p.basis === "policy" ? t("sfBackend.startWarning.basisPolicy") : t("sfBackend.startWarning.basisUnknown"));
    lines.push(t("sfBackend.startWarning.saveLine"));
    return { key, title: t("sfBackend.startWarning.previous", { name: packageLabel(p.id, p.version, p.name) }), lines, save: true };
  }
  lines.push(w.message);
  if (w.causedBy?.length) lines.push(t("sfBackend.startWarning.about", { list: w.causedBy.join(", ") }));
  return { key, title: w.code === "inspector-unresolved" ? t("sfBackend.startWarning.inspector") : t("sfBackend.startWarning.planWarning"), lines, save };
}

/** An advisory as the dialog shows it, apart from the warnings (it claims no package is skipped). `i`: its place in the
 *  list, part of its key (two advisories may share a kind and a code). */
export function advisoryText(a: StartWarning, i = 0): { key: string; title: string; lines: string[] } {
  if (a.kind === "base-origin") return { key: `${i}:base:${a.code}`, title: t("sfBackend.startWarning.baseTitle"), lines: [a.message, t("sfBackend.startWarning.baseRestore"), t("sfBackend.startWarning.baseVerify")] };
  if (a.code === "keybinds-unsupported") {
    const name = a.packages?.[0] ?? "";
    return { key: `${i}:${a.kind}:${a.code}:${name}`, title: t("sfBackend.startWarning.keybindsTitle"), lines: [name ? t("sfBackend.startWarning.keybinds", { name }) : a.message] };
  }
  return { key: `${i}:${a.kind}:${a.code}`, title: a.kind === "cost" ? t("sfBackend.startWarning.costTitle") : t("sfBackend.startWarning.noteTitle"), lines: [a.message] };
}
