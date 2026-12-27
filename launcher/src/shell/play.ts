// The Play control shared by the mouth (the shell's Play button and pilot light) and the Play page: the game's state
// as one view, whether Play can start, and launch_play. Remembers how this launcher started each game this session
// (a vanilla start writes no boot.json). The elapsed time counts from the game process's real start (game status
// `started`), whoever started it; only without one from what this launcher saw.
import { useIsMutating, useMutation, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { createContext, createElement, useContext, useEffect, useState, type ReactNode } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import { create } from "zustand";
import { persist } from "zustand/middleware";
import { stopForProcess, stopKey } from "./stoppedStart";

const useStops = create(persist<{ notices: Record<string, api.StoppedStart>; dismissed: Record<string, string> }>(() => ({ notices: {}, dismissed: {} }), { name: "kiln-stopped-starts" }));
function clearStop(id: string) {
  const s = useStops.getState().notices[id];
  useStops.setState((m) => ({ notices: Object.fromEntries(Object.entries(m.notices).filter(([g]) => g !== id)), dismissed: s ? { ...m.dismissed, [id]: stopKey(s) } : m.dismissed }));
}
import * as api from "../api/commands";
import { kilnOldIn } from "../crucible/KilnOld";
import type { GameInstall, KilnError, LaunchMode, StartTimeline } from "../api/commands";
import { acceptStatus, invalidateGame, qk, useActiveProfile, useGame, useGameSel, useGameStatus, useLaunchState, useProfiles, useRuntimeChanges, useStartTimeline, type RuntimeChange } from "../api/hooks";
import { runTask, toast } from "../ui";
import { bootSnapshotBeforeOnce, canceledWaiting, cookBeforePlay, cookingNotice } from "./cook";
import { notifyLibraryChanged } from "./libraryChanged";
import { notifyRuntimeRepair } from "./runtimeChange";
import { activationBusy } from "../api/oneActivation";
import { useApplying, type Applying } from "./applying";
import { gameState, playState, runStarted, type GameStateView } from "./gameState";
import { featureRead } from "./partialMode";
import { notifyActivation, notifyActivationOf, notifyInstall, notifyOnceWarnings } from "./notices";
import { blockedLine } from "./RuntimeFailure";
import { asHalfInstalled, halfInstalled } from "./runtimeFiles";
import { displayStepLabel, isAlreadyStarting, isVanillaStart, quietIsKiln, quietText, seededLaunch, showsProgress, STEAM_WAIT_MS } from "./startProgress";
import { t } from "../i18n";
import { beforePlay as applyModUpdates } from "../modInstall";
// the warning before Play
import { confirmRollbackVoxelSafety, canceledStart, confirmProfileChoice, isCanceledStart, launchWithPreflight } from "./sfiWarnings";
import { beginGameFireHold, captureGameActiveEpoch, clearGameLaunchPending, markGameLaunchPending, noteGameRunning, onGameStopped } from "./gameActive";

// A shared monotonic clock: changing the system clock while a start is pending cannot restart its grace period.
const epoch = Date.now(), tick = performance.now();
const playNow = () => epoch + performance.now() - tick;

interface LaunchMemo {
  at: Record<string, number>;
  mode: Record<string, LaunchMode>;
  /** When the game was first seen running, per game (the clock's fallback when the status has no start time). */
  since: Record<string, number>;
  process: Record<string, string>;
}
export const useLaunchMemo = create<LaunchMemo>(() => ({ at: {}, mode: {}, since: {}, process: {} }));

/** A start this launcher asked Steam for (Play, a modpack offer's Launch): the window follows it until the game runs. */
export function rememberLaunch(gameId: string, mode: LaunchMode) {
  useLaunchMemo.setState((m) => ({ at: { ...m.at, [gameId]: playNow() }, mode: { ...m.mode, [gameId]: mode } }));
  markGameLaunchPending(gameId, STEAM_WAIT_MS);
}

/** Games whose start the backend was asked about since this page loaded (seedLaunch). */
const seeded = new Set<string>();

/** (0.2.0-dev.31.13) Once per game and page: a start the backend still follows with Steam asked and no game yet
 *  (askedSteamAt) becomes this page's own wait, as if Play had been pressed here, with its mode (seededLaunch: a Vanilla
 *  start is one too). Only a page loaded again after its web process ended (src-tauri/src/webproc.rs) finds one: a
 *  fresh launcher follows no start. `again`: asked once more whatever this page asked before (the backend refused a
 *  Play because such a start is pending: isAlreadyStarting). */
function seedLaunch(qc: ReturnType<typeof useQueryClient>, gameId: string, again = false) {
  if (!gameId || (seeded.has(gameId) && !again)) return;
  seeded.add(gameId);
  const epoch = captureGameActiveEpoch(gameId);
  void api.launchProgress(gameId).then((tl) => {
    const now = playNow();
    const seed = seededLaunch(tl, now);
    // Play pressed or authoritative game transition happened meanwhile: do not revive a stale pending wait
    if (seed == null || useLaunchMemo.getState().at[gameId] !== undefined || qc.isMutating({ mutationKey: ["launch_play"] }) > 0) return;
    const remaining = STEAM_WAIT_MS - (now - seed.at);
    if (remaining <= 0 || !markGameLaunchPending(gameId, remaining, { ifEpoch: epoch })) return;
    useLaunchMemo.setState((m) => ({ at: { ...m.at, [gameId]: seed.at }, mode: { ...m.mode, [gameId]: m.mode[gameId] ?? seed.mode } }));
  }).catch(() => {});
}

/** The window stops following the start it asked Steam for (its time and mode go): Play again. */
function forgetLaunch(gameId: string, opts?: { ifEpoch?: number }): boolean {
  if (!clearGameLaunchPending(gameId, opts)) return false;
  useLaunchMemo.setState((m) => {
    const drop = <T,>(r: Record<string, T>) => { const n = { ...r }; delete n[gameId]; return n; };
    return { at: drop(m.at), mode: drop(m.mode) };
  });
  return true;
}

/** The backend saw the game go (kiln://game "stopped"): the wait for its start is over. A game can close before any
 *  render saw it running (at once: the status read for "started" already finds it gone), and then nothing else ended the
 *  wait: "Starting", Play off, until two minutes after Play. A run this window did read (`since`) is left to the
 *  control's own effect; the late stop of a run from before this Play never comes here (onGameStopped). */
onGameStopped((gameId) => {
  const { at, since } = useLaunchMemo.getState();
  if (at[gameId] !== undefined && since[gameId] === undefined) forgetLaunch(gameId);
});

export interface PlayControl {
  game: GameInstall | null;
  view: GameStateView;
  /** (0.2.0-dev.33.17) The game's status has been read (game_status answered for this game). While it loads, or when it
   *  could not be read, `installed` is false too: that means not known, never "Kiln is not in the game" (HTR: Install
   *  Kiln showed through the whole load). */
  known: boolean;
  installed: boolean;
  running: boolean;
  /** Play can start now (a game, stopped, not updating, no profile being applied). */
  canPlay: boolean;
  /** (29.18) A profile is being applied to the game now (a Load in Settings, an add, a modpack, Kiln's install with its
   *  profile, whatever started it; shell/applying.ts): Play says so and waits. Null otherwise. */
  applying: Applying | null;
  busy: boolean;
  /** Waiting for Kiln to boot: a start this launcher made (or a play-once start) with no fresh boot.json yet. */
  starting: boolean;
  /** Seconds since the game started (while running), as of the last render of the shell. Once the game runs steadily the
   *  shell no longer renders each second (ElapsedClock ticks on its own), so this is a snapshot: never put it in a label
   *  or an aria-label, where it would be read out as the time now (33.12); show `<ElapsedClock since={startedAt} />`. */
  elapsed: number | null;
  /** Monotonic timestamp (playNow() space) when the game started, for isolated <ElapsedClock /> ticks. */
  startedAt: number | null;
  /** Kiln did not load: play-once.ini still there 120 s after our launch, or `kilnMissing`. */
  stuck: boolean;
  /** The game runs, and Kiln did not load into it: the play-once flag was not consumed (KILN_LOAD_GRACE_MS after the
   *  process started), or a non-vanilla start of this launcher has no boot.json of this run a minute in. Never for a
   *  vanilla start. The play surfaces show "No Kiln" and the Steam-setting banner instead of "Starting" forever. */
  kilnMissing: boolean;
  /** Non-null when Windows started the running game with PreferSystem32Images, causing dinput8.dll to be skipped. */
  preferSystem32: api.PreferSystem32 | null;
  /** What the start is doing (launch_progress) while it runs, from Play to the main menu; null when there is nothing to
   *  show (a start from Steam with a runtime that writes no progress.json, or the start is over). */
  timeline: StartTimeline | null;
  /** The last timeline whatever its phase (idle, failed, ended, legacy: said as what they are). */
  lastTimeline: StartTimeline | null;
  stoppedStart: api.StoppedStart | null;
  dismissStop: () => void;
  /** (29.18) Steam was asked for the game and its process does not exist yet: Play waits for it (up to STEAM_WAIT_MS).
   *  The Play page and the Deck's Home offer "Stop waiting" (stopWaiting) meanwhile, for a launch cancelled in Steam
   *  (its "Processing Vulkan shaders" dialog, say). Never while the game runs, nor before Steam was asked. */
  waitingForGame: boolean;
  /** Ends that wait at once: Play is back, and the backend's start is dropped too (launch_end), so the next
   *  launch_progress does not bring the wait back. It touches no process: a game that runs by then is left as it is
   *  (its running views take over), and a game Steam still starts later is shown as running. */
  stopWaiting: () => void;
  profileName: string | null;
  play: (mode: LaunchMode, profileId?: string) => void;
}

const tlSpoke = (tl: StartTimeline | null | undefined) =>
  !!tl && !tl.preferSystem32 && ["booting", "loading", "quiet", "ready", "idle", "failed"].includes(tl.phase);

const PlayControlContext = createContext<PlayControl | null>(null);

/** Mount once in AppShell / DeckApp so descendant pages share a single PlayControl state without duplicating hooks. */
export function PlayControlProvider({ value, children }: { value: PlayControl; children: ReactNode }) {
  return createElement(PlayControlContext.Provider, { value }, children);
}

/** Leaf elapsed timer: re-renders only this span once per second while the game runs instead of the whole shell tree. */
export function ElapsedClock({ since, format = clock }: { since: number; format?: (sec: number) => string }) {
  const now = useNow(1000);
  return createElement("span", null, format(Math.max(0, Math.round((now - since) / 1000))));
}

/** Reads the shared PlayControl from the enclosing shell when available, falling back to a local instance in unit tests. */
export function usePlayControl(): PlayControl {
  const shared = useContext(PlayControlContext);
  const local = usePlayControlSource(!shared);
  return shared ?? local;
}

export function usePlayControlSource(activeOwner = true): PlayControl {
  const qc = useQueryClient();
  const nav = useNavigate();
  const { pathname } = useLocation();
  const { game: rawGame } = useGame();
  const game = activeOwner ? rawGame : null;
  const status = useGameStatus(game?.id);
  const launchState = useLaunchState(game?.id);
  const active = useActiveProfile(game?.id);
  const profiles = useProfiles();
  const changingRuntime = useRuntimeChanges((m) => !!game && m.last[game.id]?.state === "running");
  const applying = useApplying(game?.id);
  const memo = useLaunchMemo();
  const id = game?.id ?? "";
  // a page loaded again after its web process ended: the wait for Steam goes on (no second Play meanwhile)
  useEffect(() => { if (activeOwner) seedLaunch(qc, id); }, [activeOwner, qc, id]);
  const stops = useStops();
  const evidence = activeOwner ? launchState.data?.stoppedStart : undefined;
  useEffect(() => {
    if (!activeOwner) return;
    if (evidence && stops.dismissed[id] !== stopKey(evidence)
      && (!stops.notices[id] || stopKey(stops.notices[id]) !== stopKey(evidence)))
      useStops.setState((m) => ({ notices: { ...m.notices, [id]: evidence } }));
  }, [activeOwner, id, evidence, stops.dismissed, stops.notices]);
  const savedStop = stops.notices[id] ?? null;
  const stoppedStart = stopForProcess(savedStop, status.data);
  useEffect(() => {
    if (activeOwner && savedStop && !stoppedStart) clearStop(id);
  }, [activeOwner, id, savedStop, stoppedStart]);
  const s = status.data;
  const running = !!s?.running;
  const at = memo.at[id];
  const process = running ? String(s?.pid ?? s?.started ?? "running") : null;
  const sameRun = !memo.process[id] || memo.process[id] === process;
  const known = activeOwner ? (qc.getQueryData<StartTimeline | null>(["launch_progress", id]) ?? null) : null;
  const heard = tlSpoke(known);
  const bootFresh = !!launchState.data?.boot && !launchState.data?.stale;
  const isVanillaRun = running && sameRun && memo.mode[id] === "vanilla";
  // Tick at 1s ONLY during launch/boot transitions (waiting for Steam or the 60s Kiln-load grace window). Once the game
  // is steadily running, ElapsedClock ticks in isolation so AppShell/PlayPage/MainList stay idle.
  const needsTick = activeOwner && (
    (at !== undefined && !running)
    || (running && !bootFresh && !heard && !isVanillaRun && !s?.steamUpdating)
  );
  const now = useNow(needsTick ? 1000 : 0);
  const launching = useIsMutating({ mutationKey: ["launch_play"] });
  // a start Steam was asked for and no game came: over when the backend gives it up too (start_progress STEAM_WAIT_MS)
  const pending = at !== undefined && !running && now - at < STEAM_WAIT_MS;
  const tlAt = activeOwner ? (qc.getQueryState(["launch_progress", id])?.dataUpdatedAt ?? 0) : 0;
  const tlPrefer = running && known?.preferSystem32 && (s?.pid == null || known.preferSystem32.pid === s.pid)
    && (!launchState.data || tlAt >= launchState.dataUpdatedAt)
    ? known.preferSystem32 : null;
  const launchData: api.BootState | null | undefined = tlPrefer && launchState.data && !launchState.data.preferSystem32
    ? { ...launchState.data, preferSystem32: tlPrefer }
    : tlPrefer && !launchState.data
      ? { boot: null, mods: null, native: null, stale: false, preferSystem32: tlPrefer }
      : launchState.data;
  const state = playState(game ? s : null, launchData, sameRun ? { at, mode: memo.mode[id], seen: memo.since[id] } : {}, now, !!game && status.isLoading);
  // the window's own final decisions end the following too: a vanilla game, No Kiln (with no word from Kiln so far)
  const decided = running && (state.view.phase === "vanilla" || (state.kilnMissing && !heard));
  const following = activeOwner && !!game && !decided && (running || launching > 0 || pending);
  const tlq = useStartTimeline(id, following, running);
  // an answer of a start that is not followed any more (refused, given up, decided, the game gone) is not shown
  const tl = following ? tlq.data ?? null : null;
  // the runtime says what it does (progress.json): Kiln is loaded, and "Running" waits for the main menu (ready)
  const spoke = tlSpoke(tl);
  const kilnMissing = state.kilnMissing && !spoke;
  // the states that are not a start going well win over the timeline, as before it: Steam updating, vanilla, No Kiln
  // (the proxy did not load: play-once still there, or no boot and no word from Kiln a minute in)
  const exception = !!s?.steamUpdating || (running && (state.view.phase === "vanilla" || kilnMissing));
  const shown = !stoppedStart && !exception && showsProgress(tl) ? tl : null;
  // (0.2.0-dev.31.13) a Vanilla start the backend follows holds Play while it waits for Steam, said as before without a bar
  const progress = shown && !isVanillaStart(shown) ? shown : null;
  const running_ = !!progress && running;
  const quiet = !exception && running && tl?.phase === "quiet" ? tl : null;
  // A failed refresh leaves the last boot in the cache. Only the independent progress report can still say
  // safe idle then. Discard the old warning for display without changing launch or retry decisions.
  const liveView = state.view.word === "safeIdle" && launchData && featureRead(launchState).error != null
    ? gameState(s, { ...launchData, boot: null }, false, now) : state.view;
  const view: GameStateView = stoppedStart ? { phase: running ? "running" : "stopped", label: t("shell.play.stoppedStart"), word: "stoppedStart", tone: "warn", pulse: false, detail: stoppedStart.reason } : exception ? state.view
    : running_ ? { phase: "starting", label: t("shell.gameState.starting"), word: "starting", tone: "ember", pulse: true, detail: progress!.running != null ? displayStepLabel(progress!.steps[progress!.running]) : t("shell.play.waitingForKiln") }
    : quiet ? { phase: "running", label: t("shell.play.noWord"), word: "noWord", tone: "warn", pulse: true, detail: quietText(quiet), detailKiln: quietIsKiln(quiet) }
    : tl?.phase === "idle" && running && liveView.word !== "safeIdle" ? { phase: "running", label: t("shell.gameState.safeIdle"), word: "safeIdle", tone: "warn", pulse: true, detail: tl.why ?? t("shell.play.hookedNothing"), detailKiln: tl.why == null ? true : undefined }
    : tl?.phase === "failed" && running ? { phase: "running", label: t("shell.play.kilnStopped"), word: "kilnStopped", tone: "warn", pulse: true, detail: tl.why ?? t("shell.play.couldNotGoOn"), detailKiln: tl.why == null ? true : undefined }
    : state.kilnMissing && spoke ? gameState(game ? s : null, launchState.data, false, now) : liveView;
  const launch = useMutation({
    mutationKey: ["launch_play"],
    // Mods with a cook recipe are cooked first when they need it (a start with the profile only), then the boot
    // game-data step runs (also for a single start with another profile). Neither stops the start: what could not be
    // done is said in a notice, and the game starts all the same.
    // the game travels with the request: TanStack gives a pending mutation the options of the latest render, so a
    // closure's game id may be another game's by the time the request ends (another one selected meanwhile)
    mutationFn: async ({ gameId, req, installed }: { gameId: string; req: api.LaunchRequest; installed: boolean }) => {
      // Tear down the WebGL fire synchronously before launch_begin / Steam handoff (KR-PQ84).
      const hold = beginGameFireHold(gameId);
      try {
        // the start is timed from here: its own steps (cook, profile, Steam), then what the game's Kiln says
        clearStop(gameId);
        qc.setQueryData(["launch_state", gameId], (old: api.BootState | undefined) => old ? { ...old, stoppedStart: null, preferSystem32: null } : old);
        // (0.2.0-dev.31.13) another start of the game is pending (a page loaded again while Steam was asked): refused
        await api.launchBegin(gameId, req.mode).catch((e) => { if (isAlreadyStarting(e)) throw e; });
        qc.setQueryData(["launch_progress", gameId], null);
        void qc.invalidateQueries({ queryKey: ["launch_progress", gameId] });
        await confirmProfileChoice(req, installed);
        if (await switchBackFirst(gameId, req)) invalidateGame(qc, gameId);
        if (await partsFirst(gameId, req)) invalidateGame(qc, gameId);
        await beforeStart(gameId, req, qc);
        // the warning before Play: launch_play as the prepare, its dialog, the confirm of that token
        const result = await launchWithPreflight(gameId, req);
        // Latch pending Steam wait BEFORE releasing the launch hold so gameActive stays continuously true.
        rememberLaunch(gameId, result.mode);
        return result;
      } finally {
        hold.release();
      }
    },
    onSuccess: (r, { gameId }) => {
      invalidateGame(qc, gameId);
      toast.ok(r.mode === "vanilla" ? t("shell.play.startingVanilla") : r.mode === "no-mods" ? t("shell.play.startingNoMods") : t("shell.gameState.starting"),
        r.backup ? t("shell.play.savesBackedUp") : r.via === "direct" ? t("shell.play.directly") : t("shell.play.throughSteam"));
      notifyActivation(r.activation);
      if (r.onceWarnings?.length) void notifyOnceWarnings(gameId, r.onceWarnings);
    },
    // the re-apply before the start may have kept copies even when the start then failed; a mod changed in its Library
    // folder is named, with "Use the changed files" and Play again
    onError: (e, vars) => {
      // (0.2.0-dev.31.13) refused: another start is pending. It is not this Play's to end: the window shows its wait
      if (isAlreadyStarting(e)) { seedLaunch(qc, vars.gameId, true); toast.error(e); return; }
      // Play ended before the game existed: the start the launcher was timing is over (the window as before Play)
      void api.launchEnd(vars.gameId).catch(() => {}).then(() => qc.invalidateQueries({ queryKey: ["launch_progress", vars.gameId] }));
      // Cancel in the warning before Play ended the start; the player chose it, no toast
      if (isCanceledStart(e)) return;
      notifyActivationOf(e);
      if (!notifyLibraryChanged(qc, e, () => launch.mutate(vars)) && !notifyRuntimeRepair(e, () => {
        useGameSel.getState().setGameId(vars.gameId);
        void qc.invalidateQueries({ queryKey: qk.runtimeStatus(vars.gameId) });
        const page = pathname === "/deck" || pathname.startsWith("/deck/") ? "/deck/kiln" : "/runtime";
        nav(`${page}?${new URLSearchParams({ repair: "1", game: vars.gameId })}`);
      })) toast.error(e);
    },
  });

  // Missing or skewed process timestamps fall back to when this session first saw it running. The launch request
  // can precede the actual process by minutes while Steam starts or prepares Proton.
  useEffect(() => {
    if (!id) return;
    const since = useLaunchMemo.getState().since[id];
    if (running && process && (!since || !sameRun)) {
      if (!sameRun && qc.getQueryData<StartTimeline | null>(["launch_progress", id])?.preferSystem32) {
        qc.setQueryData(["launch_progress", id], null);
      }
      useLaunchMemo.setState((m) => ({
        since: { ...m.since, [id]: playNow() }, process: { ...m.process, [id]: process },
        ...(!sameRun ? { at: Object.fromEntries(Object.entries(m.at).filter(([g]) => g !== id)), mode: Object.fromEntries(Object.entries(m.mode).filter(([g]) => g !== id)) } : {}),
      }));
    } else if (!running && !since && memo.at[id] !== undefined && !pending && launching === 0) {
      // Steam was asked and no game came within the wait (the backend gave the start up too): Play again
      forgetLaunch(id);
    } else if (!running && since) {
      // the run this launcher saw has ended: its launch (time, mode) is over too, so a later start from Steam is not
      // taken for it
      clearGameLaunchPending(id);
      useLaunchMemo.setState((m) => {
        const drop = <T,>(r: Record<string, T>) => { const n = { ...r }; delete n[id]; return n; };
        return { since: drop(m.since), at: drop(m.at), mode: drop(m.mode), process: drop(m.process) };
      });
    }
    if (!running && !pending && launching === 0) {
      if (qc.getQueryData<StartTimeline | null>(["launch_progress", id])?.preferSystem32) {
        qc.setQueryData(["launch_progress", id], null);
      }
      if (qc.getQueryData<api.BootState | undefined>(qk.launchState(id))?.preferSystem32) {
        qc.setQueryData<api.BootState | undefined>(qk.launchState(id), (old) => (old ? { ...old, preferSystem32: null } : old));
      }
    }
  }, [id, running, process, sameRun, pending, launching, memo.at, qc]);
  const since = runStarted(s, now, memo.since[id]);
  const starting = stoppedStart ? false : exception ? state.starting && !s?.steamUpdating
    : (state.starting && !(spoke && !progress)) || running_ || (!running && !s?.steamUpdating && (launching > 0 || (!!shown && pending) || (at !== undefined && now - at < 120_000)));
  const activeProfile = profiles.data?.find((p) => p.id === active.data?.profileId) ?? null;
  // Steam took the start (launch_play answered) and no game process exists yet
  const waitingForGame = !!game && starting && pending && launching === 0;
  const stopWaiting = async (gameId: string) => {
    // the game may have come since the last status: then it is left alone, and its running views take over
    const epoch = captureGameActiveEpoch(gameId);
    const fresh = await api.gameStatus(gameId).catch(() => null);
    if (fresh?.running) {
      if (noteGameRunning(gameId, true, { flush: true, ifEpoch: epoch })) {
        acceptStatus(qc, qk.gameStatus(gameId), fresh);
      }
      return;
    }
    if (!forgetLaunch(gameId, { ifEpoch: epoch })) return;
    if (fresh) acceptStatus(qc, qk.gameStatus(gameId), fresh);
    qc.setQueryData(["launch_progress", gameId], null);
    // the backend forgets the start too (its Steam step, its timings): no later launch_progress brings the wait back
    await api.launchEnd(gameId).catch(() => {});
  };
  return {
    game,
    view,
    known: !!s,
    installed: !!s?.runtime.installed,
    running,
    canPlay: !!s && !running && !s.steamUpdating && launching === 0 && !starting && !changingRuntime && !applying,
    applying,
    busy: launching > 0 || starting,
    starting,
    elapsed: running && since ? Math.max(0, Math.round((now - since) / 1000)) : null,
    startedAt: running && since ? since : null,
    stuck: kilnMissing || (!!s?.playOncePending && !running && memo.mode[id] !== "vanilla" && at !== undefined && now - at > 120_000),
    kilnMissing,
    preferSystem32: kilnMissing ? state.preferSystem32 : null,
    timeline: progress,
    lastTimeline: tl,
    stoppedStart,
    dismissStop: () => clearStop(id),
    waitingForGame,
    stopWaiting: () => void stopWaiting(id),
    profileName: activeProfile?.name ?? null,
    play: (mode, profileId) => {
      // a dialog opened before an activation began (Vanilla once, the Deck's Play once) waits for it too (29.18)
      if (applying) { toast.info(activationBusy()); return; }
      const expected = profileId ?? (mode === "profile" ? active.data?.profileId ?? s?.activeProfile ?? s?.otherFolderProfile?.id : null);
      launch.mutate({ gameId: id, req: { mode, profileId: expected ?? null }, installed: !!s?.runtime.installed });
    },
  };
}

/** (dev.29) After a switch back from a test build, the game's Kiln is the beta's and this launcher ships an older one
 *  (InstallState.switchBack): a start with Kiln (not vanilla) installs the launcher's own first, through the ordinary
 *  install (its receipt, its backup, its refusals: a running game, Steam updating, a folder that is not Kiln's). When it
 *  cannot, the start goes on with the Kiln the game has and says why. That Kiln may have to be downloaded first: it is
 *  the game's runtime change while it runs, so the Deck shows it as well, with its Cancel, which starts the game with the
 *  Kiln it has (a Cancel while it still waits for a cook of the game ends the start instead). An install that stopped halfway and could not put everything back (halfInstalled) leaves the game without a
 *  whole Kiln: then the start ends, and the failure stays on Runtime; so it does when the next try is canceled or fails,
 *  until one goes through. Resolves true when it installed. */
export async function switchBackFirst(gameId: string, req: api.LaunchRequest): Promise<boolean> {
  if (req.mode === "vanilla") return false;
  const back = await api.gameStatus(gameId).then((s) => s.runtime.switchBack ?? null).catch(() => null);
  if (!back) return false;
  if (!(await confirmRollbackVoxelSafety(gameId, back.to))) throw canceledStart();
  const { put, clear, last } = useRuntimeChanges.getState();
  const before = last[gameId]?.error; // what the game has now may be an earlier try's half
  const change: RuntimeChange = { what: t("shell.runtimeChange.rollbackTo", { version: back.to }), version: back.to, taskId: null, state: "running", error: null, at: Date.now() };
  put(gameId, change);
  let half: KilnError | null = null;
  try {
    const r = await runTask<api.InstallResult>(async () => { const taskId = await api.runtimeInstall(gameId, back.to, {}, true); put(gameId, { ...change, taskId }); return taskId; }, {
      done: t("shell.play.kilnInstalled", { version: back.to }), detail: () => t("shell.play.switchBackDetail", { from: back.from }), quiet: true,
    });
    notifyInstall(r);
    return true;
  } catch (e) {
    // a DLL Windows refused (an antivirus, inbox 92): its plain words before the raw error
    const err = api.toKilnError(e), blocked = blockedLine(err, undefined);
    const title = t("shell.play.switchBackFailed", { to: back.to, from: back.from });
    half = halfInstalled(err) ? err : before && halfInstalled(before) ? before : null;
    if (half) {
      toast.error(half, t("shell.play.halfInstalled"));
      throw canceledStart();
    }
    if (canceledWaiting(err)) throw canceledStart(); // canceled while it waited for a cook: nothing was tried, the start ends
    if (err.code === "canceled") toast.info(title); // the player's own Cancel: what it means for this start, not an error
    else toast.error(blocked ? { ...err, message: `${blocked} ${err.message}` } : e, title);
    return false;
  } finally {
    // how it ended is said in its notice, and the start goes on
    if (half) put(gameId, { ...change, state: "failed", error: half });
    else clear(gameId);
  }
}

/** (0.2.0-dev.32.37) The runtime parts a switched-on mod of the start's profile needs and the game lacks
 *  (ResolvePreview.runtimeParts: the admin part, Kiln.Admin, for Kilnwarden on a game client that hosts its world) go in
 *  first, through the ordinary install of the game's own Kiln version with InstallOptions.add (its receipt, backup and
 *  refusals; a hand copy of the part's own mod is backed up and replaced, a player's own mod in its folder refuses).
 *  The install reads the runtime zip in the launcher's data folder; it downloads one only when that zip is gone and this
 *  launcher's own runtime is the game's version. The player sees it: a notice when it starts, one when it is done, and it is
 *  the game's runtime change meanwhile, so a download has its progress and its Cancel on the Deck too. When it cannot be
 *  done, the start stops and says why (a game started without the part would run the mods that need it half set up); after
 *  the player's own Cancel it just stops. Resolves true when it installed. */
export async function partsFirst(gameId: string, req: api.LaunchRequest): Promise<boolean> {
  if (req.mode !== "profile" && req.mode !== "once") return false;
  const s = await api.gameStatus(gameId).catch(() => null);
  const receipt = s?.runtime.receipt;
  const profileId = req.profileId ?? s?.activeProfile ?? null;
  if (!receipt || !profileId) return false;
  const pre = await api.profileResolve(profileId, receipt.side, gameId).catch(() => null);
  const parts = pre?.runtimeParts ?? [];
  if (!parts.length) return false;
  const names = parts.join(", ");
  const version = receipt.runtime.version;
  // a short notice: one that stays is a dialog on the Deck, over the progress and its Cancel
  const notice = toast.info(t("shell.play.partsAdding", { parts: names }), t("shell.play.partsAddedDetail"));
  const { put, clear, last } = useRuntimeChanges.getState();
  // an earlier try that left the game half installed: this one, when it does not go through, leaves it so
  const earlier = last[gameId];
  const wasHalf = earlier?.state === "failed" && halfInstalled(earlier.error);
  const change: RuntimeChange = { what: t("shell.play.partsAdding", { parts: names }), version, taskId: null, state: "running", error: null, at: Date.now() };
  put(gameId, change);
  let half: KilnError | null = null;
  try {
    const r = await runTask<api.InstallResult>(async () => { const taskId = await api.runtimeInstall(gameId, version, { add: parts }, true); put(gameId, { ...change, taskId }); return taskId; }, {
      done: t("shell.play.partsAdded", { parts: names }), detail: () => t("shell.play.partsAddedDetail"), quiet: true,
    });
    notifyInstall(r);
    return true;
  } catch (e) {
    const got = api.toKilnError(e), err = wasHalf ? asHalfInstalled(got) : got, blocked = blockedLine(err, undefined);
    if (halfInstalled(err)) half = err;
    if (err.code !== "canceled") toast.error(blocked ? { ...err, message: `${blocked} ${err.message}` } : e, t("shell.play.partsFailed", { parts: names }));
    // the start ends here, said once (the canceled start is not toasted again)
    throw canceledStart();
  } finally {
    toast.dismiss(notice);
    // the player's Cancel of a try over a half-installed game: what Runtime said of the earlier try stays
    if (half) put(gameId, half.code === "canceled" && wasHalf ? earlier! : { ...change, state: "failed", error: half });
    else clear(gameId);
  }
}

/** What a start does before launch_play, by its mode: with the profile, its cook and then the boot game-data step
 *  (cook_run); a single start with another profile (`once`), only the boot game-data step for that profile's mods
 *  (boot_snapshot_run: it cooks nothing); vanilla and without mods, nothing. Resolves whatever happened: neither step
 *  stops a start, except a Cancel while it waits for another cook of the game (it ends as a canceled start). */
export async function beforeStart(gameId: string, req: api.LaunchRequest, qc?: QueryClient): Promise<void> {
  // what waited for the game goes in before anything reads its mods: a modpack's update, then mod updates
  if (req.mode === "profile") { await applyQueuedBeforePlay(gameId, qc); await applyModUpdates(gameId, qc); await cookBeforePlay(gameId, cookingNotice); }
  else if (req.mode === "once" && req.profileId) await bootSnapshotBeforeOnce(gameId, req.profileId);
}

/** (owner 12-06) A pack update pressed while the game ran waits for the game to close (kiln_manage pack::queue): the
 *  next Play applies it first (pack_apply_queued: the loaded profiles of this game), then cooks and starts. Nothing
 *  waits: no task. It never stops a start: a failed apply leaves the old version, which starts, and says so (one that needs
 *  a newer Kiln than this launcher brings by now names it, and waits no longer). */
export async function applyQueuedBeforePlay(gameId: string, qc?: QueryClient): Promise<void> {
  let waiting: [api.ProfileId, api.PackQueued][] = [];
  try { waiting = await api.packQueued(); } catch { return; }
  if (!waiting.length) return;
  try {
    const done = await runTask<api.PackUpdateOutcome[]>(() => api.packApplyQueued(gameId), { quiet: true });
    for (const o of done) for (const a of o.activated) void notifyActivation(a);
  } catch (e) {
    const old = kilnOldIn(e);
    toast.error(old ? { ...api.toKilnError(e), message: old } : e, t("shell.play.queuedFailed"));
  }
  // the pack's banner, its line in Settings and the waiting note follow (crucible/state.ts refreshCrucible's keys)
  for (const k of [["pack_queued"], ["pack_instances"], ["crucible_updates"], ["crucible_update_plan"], ["pack_lacking"], qk.profiles]) void qc?.invalidateQueries({ queryKey: k });
}

/** "03:12", "1:04:09". */
export function clock(sec: number): string {
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  const mm = String(m).padStart(2, "0"), ss = String(s).padStart(2, "0");
  return h ? `${h}:${mm}:${ss}` : `${mm}:${ss}`;
}

/** Re-renders every `ms` (0: never). */
export function useNow(ms: number): number {
  const [now, setNow] = useState(playNow);
  useEffect(() => {
    if (!ms) return;
    setNow(playNow());
    const timer = setInterval(() => setNow(playNow()), ms);
    return () => clearInterval(timer);
  }, [ms]);
  return now;
}
