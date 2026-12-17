// Single "a client game is active" signal for tearing down the launcher's WebGL hearth fire (KR-PQ84).
// On Windows hybrid-GPU (Optimus) laptops, leaving the launcher's ANGLE/D3D11 WebGL context alive while Enshrouded
// starts or runs causes severe ~0.5 s freezes about once a second. Every signal that a client game is starting or
// running funnels here so both the desktop Stage and DeckFire drop their WebGL context completely (loseContext + 1x1
// canvas + unmount) before Steam launches the game and stay off until a short grace period after the last client game
// exits.
import { useIsMutating } from "@tanstack/react-query";
import { useSyncExternalStore } from "react";
import { flushSync } from "react-dom";
import { STEAM_WAIT_MS } from "./startProgress";

/** How long the fire stays off after a running client game stops before remounting WebGL, so brief status re-polls or
 *  a quick restart never thrash context creation. */
export const GAME_EXIT_GRACE_MS = 3_000;

export interface GameActiveOptions {
  graceMs?: number;
  steamWaitMs?: number;
  now?: () => number;
  setTimer?: (fn: () => void, ms: number) => ReturnType<typeof setTimeout>;
  clearTimer?: (id: ReturnType<typeof setTimeout>) => void;
  flush?: (fn: () => void) => void;
}

export interface LaunchHold {
  release: () => void;
}

const monoEpoch = Date.now();
const monoTick = typeof performance !== "undefined" ? performance.now() : 0;
const defaultNow = () => (typeof performance !== "undefined" ? monoEpoch + performance.now() - monoTick : Date.now());

function flushReactSync(fn: () => void) {
  let ran = false;
  const run = () => {
    if (ran) return;
    ran = true;
    fn();
  };
  try {
    flushSync(run);
  } catch {
    run();
  }
}

export interface GameActiveController {
  isActive: () => boolean;
  subscribe: (listener: () => void) => () => void;
  /** Captures a per-game ordering epoch before an async status/progress IPC so stale replies cannot overwrite newer
   *  authoritative kiln://game events or install removals. */
  captureEpoch: (gameId: string) => number;
  /** Synchronously holds the fire off before launch_begin / Steam handoff; release() clears the hold cleanly on cancel
   *  or error without waiting for the post-run exit grace. */
  beginLaunch: (gameId: string, opts?: { flush?: boolean }) => LaunchHold;
  /** Tracks a launch Steam was asked for (rememberLaunch / seedLaunch) until the game runs, is forgotten, or times out.
   *  Returns true if the pending wait was accepted, false if ignored (stale ifEpoch, already running, or non-client). */
  markPending: (gameId: string, remainingMs?: number, opts?: { flush?: boolean; ifEpoch?: number }) => boolean;
  /** Drops a pending wait (e.g. "Stop waiting" or wait timeout). Returns true if accepted, false if stale or non-client. */
  clearPending: (gameId: string, opts?: { ifEpoch?: number }) => boolean;
  /** Updates whether a client game install is currently running (from kiln://game or game_status). Returns true if
   *  accepted, false if ignored (stale ifEpoch or non-client). */
  setRunning: (gameId: string, isRunning: boolean, opts?: { flush?: boolean; ifEpoch?: number }) => boolean;
  /** Records an explicit kiln://game "stopped" event: clears running and any pending launch for that game, holding the
   *  exit grace if a game run or pending launch was active. */
  noteStopped: (gameId: string) => void;
  /** Syncs known client installs (pruning removed ones) and non-client installs (e.g. dedicated servers, which never
   *  tear down the hearth fire and are immediately purged if seen before game_list resolved). */
  syncKnownClients: (clientIds: readonly string[], nonClientIds?: readonly string[]) => void;
  /** Clears all state and timers (for tests). */
  reset: () => void;
}

export function createGameActiveController(opts: GameActiveOptions = {}): GameActiveController {
  const graceMs = opts.graceMs ?? GAME_EXIT_GRACE_MS;
  const steamWaitMs = opts.steamWaitMs ?? STEAM_WAIT_MS;
  const now = opts.now ?? defaultNow;
  const setTimer = opts.setTimer ?? ((fn, ms) => setTimeout(fn, ms));
  const clearTimer = opts.clearTimer ?? ((id) => clearTimeout(id));
  const flush = opts.flush ?? flushReactSync;

  const holds = new Map<number, string>();
  const pending = new Map<string, number>();
  const running = new Set<string>();
  // Independent per-game ordering watermarks driven by a single monotonic sequence:
  // - runEpochs tracks running/stopped/install-removal/non-client transitions (guards setRunning).
  // - launchEpochs tracks launch/pending/clearPending transitions as well as running/stop/removal transitions
  //   (guards markPending / clearPending), so a concurrent seedLaunch or rememberLaunch never blocks an in-flight
  //   game_status poll from advancing pending -> running, and an authoritative running:false status when not running
  //   never aborts an in-flight seedLaunch.
  let epochSeq = 0;
  const runEpochs = new Map<string, number>();
  const launchEpochs = new Map<string, number>();
  let knownClients: Set<string> | null = null;
  const knownNonClients = new Set<string>();
  let nextToken = 0;
  let coolingDown = false;
  let graceOwner: string | null = null;
  let graceTimer: ReturnType<typeof setTimeout> | null = null;
  let pendingTimer: ReturnType<typeof setTimeout> | null = null;
  let active = false;
  const listeners = new Set<() => void>();

  const getRunEpoch = (gameId: string) => runEpochs.get(gameId) ?? 0;
  const getLaunchEpoch = (gameId: string) => launchEpochs.get(gameId) ?? 0;
  const bumpRun = (gameId: string) => {
    if (!gameId) return;
    runEpochs.set(gameId, ++epochSeq);
  };
  const bumpLaunch = (gameId: string) => {
    if (!gameId) return;
    launchEpochs.set(gameId, ++epochSeq);
  };
  const bumpBoth = (gameId: string) => {
    if (!gameId) return;
    const next = ++epochSeq;
    runEpochs.set(gameId, next);
    launchEpochs.set(gameId, next);
  };

  const cancelGrace = () => {
    if (graceTimer !== null) {
      clearTimer(graceTimer);
      graceTimer = null;
    }
    coolingDown = false;
    graceOwner = null;
  };

  const pruneExpiredPending = () => {
    const t = now();
    for (const [gid, exp] of pending) {
      if (exp <= t) pending.delete(gid);
    }
  };

  const reschedulePendingTimer = () => {
    if (pendingTimer !== null) {
      clearTimer(pendingTimer);
      pendingTimer = null;
    }
    if (!pending.size) return;
    let soonest = Infinity;
    for (const exp of pending.values()) {
      if (exp < soonest) soonest = exp;
    }
    const delay = Math.max(0, soonest - now());
    pendingTimer = setTimer(() => {
      pendingTimer = null;
      pruneExpiredPending();
      reschedulePendingTimer();
      sync(false);
    }, delay);
  };

  const rawActive = () => holds.size > 0 || pending.size > 0 || running.size > 0;

  const emit = (wantFlush: boolean) => {
    const run = () => {
      for (const l of [...listeners]) l();
    };
    if (wantFlush) flush(run);
    else run();
  };

  const sync = (wantFlush: boolean) => {
    const next = rawActive() || coolingDown;
    if (next === active) return;
    const rising = next && !active;
    active = next;
    emit(wantFlush && rising);
  };

  const startGrace = (owner: string | null) => {
    if (graceTimer !== null) {
      clearTimer(graceTimer);
      graceTimer = null;
    }
    if (graceMs <= 0) {
      coolingDown = false;
      graceOwner = null;
      sync(false);
      return;
    }
    coolingDown = true;
    graceOwner = owner;
    graceTimer = setTimer(() => {
      graceTimer = null;
      coolingDown = false;
      graceOwner = null;
      sync(false);
    }, graceMs);
    sync(false);
  };

  return {
    isActive: () => active,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    captureEpoch: (gameId) => (gameId ? epochSeq : 0),
    beginLaunch: (gameId, callOpts) => {
      if (gameId && knownNonClients.has(gameId)) {
        return { release: () => {} };
      }
      const token = ++nextToken;
      if (gameId) bumpLaunch(gameId);
      holds.set(token, gameId);
      cancelGrace();
      sync(callOpts?.flush !== false);
      let released = false;
      return {
        release: () => {
          if (released) return;
          released = true;
          if (!holds.delete(token)) return;
          pruneExpiredPending();
          reschedulePendingTimer();
          sync(false);
        },
      };
    },
    markPending: (gameId, remainingMs, callOpts) => {
      if (!gameId || knownNonClients.has(gameId)) return false;
      if (callOpts?.ifEpoch !== undefined && getLaunchEpoch(gameId) > callOpts.ifEpoch) return false;
      if (running.has(gameId)) return false;
      const ms = remainingMs ?? steamWaitMs;
      if (ms <= 0) return false;
      bumpLaunch(gameId);
      cancelGrace();
      pending.set(gameId, now() + ms);
      reschedulePendingTimer();
      sync(callOpts?.flush !== false);
      return true;
    },
    clearPending: (gameId, callOpts) => {
      if (!gameId || knownNonClients.has(gameId)) return false;
      if (callOpts?.ifEpoch !== undefined && (getLaunchEpoch(gameId) > callOpts.ifEpoch || running.has(gameId))) return false;
      bumpLaunch(gameId);
      if (!pending.delete(gameId)) return true;
      reschedulePendingTimer();
      sync(false);
      return true;
    },
    setRunning: (gameId, isRunning, callOpts) => {
      if (!gameId || knownNonClients.has(gameId)) return false;
      if (callOpts?.ifEpoch !== undefined && getRunEpoch(gameId) > callOpts.ifEpoch) return false;
      if (isRunning) {
        if (!running.has(gameId) || callOpts?.ifEpoch === undefined) bumpBoth(gameId);
        cancelGrace();
        running.add(gameId);
        if (pending.delete(gameId)) reschedulePendingTimer();
        sync(callOpts?.flush === true);
        return true;
      }
      const wasRunning = running.delete(gameId);
      if (wasRunning) bumpBoth(gameId);
      else if (callOpts?.ifEpoch === undefined) bumpRun(gameId);
      if (!wasRunning) return true;
      pending.delete(gameId);
      pruneExpiredPending();
      reschedulePendingTimer();
      if (!rawActive()) startGrace(gameId);
      else sync(false);
      return true;
    },
    noteStopped: (gameId) => {
      if (!gameId || knownNonClients.has(gameId)) return;
      bumpBoth(gameId);
      const wasRunning = running.delete(gameId);
      const wasPending = pending.delete(gameId);
      pruneExpiredPending();
      reschedulePendingTimer();
      if (!rawActive()) {
        if (wasRunning || wasPending || coolingDown) startGrace(wasRunning || wasPending ? gameId : graceOwner);
        else sync(false);
      } else {
        sync(false);
      }
    },
    syncKnownClients: (clientIds, nonClientIds) => {
      const nextSet = new Set(clientIds);
      for (const cid of nextSet) knownNonClients.delete(cid);
      let droppedNonClient = false;
      if (nonClientIds) {
        for (const nid of nonClientIds) {
          if (!nid || nextSet.has(nid)) continue;
          let changed = false;
          if (!knownNonClients.has(nid)) {
            knownNonClients.add(nid);
            changed = true;
          }
          for (const [tok, gid] of holds) {
            if (gid === nid) {
              holds.delete(tok);
              droppedNonClient = true;
              changed = true;
            }
          }
          if (running.delete(nid)) {
            droppedNonClient = true;
            changed = true;
          }
          if (pending.delete(nid)) {
            droppedNonClient = true;
            changed = true;
          }
          if (changed) bumpBoth(nid);
        }
        if (coolingDown && graceOwner && knownNonClients.has(graceOwner) && !rawActive()) {
          cancelGrace();
          droppedNonClient = true;
        }
      }
      let droppedRunning = false;
      let droppedPending = false;
      let lastDroppedRunning: string | null = null;
      if (knownClients !== null) {
        for (const prev of knownClients) {
          if (nextSet.has(prev)) continue;
          bumpBoth(prev);
          if (running.delete(prev)) {
            droppedRunning = true;
            lastDroppedRunning = prev;
          }
          if (pending.delete(prev)) droppedPending = true;
        }
      }
      knownClients = nextSet;
      if (droppedNonClient || droppedPending) {
        pruneExpiredPending();
        reschedulePendingTimer();
      }
      if (droppedRunning && !rawActive()) startGrace(lastDroppedRunning);
      else if (droppedRunning || droppedPending || droppedNonClient) sync(false);
    },
    reset: () => {
      if (graceTimer !== null) { clearTimer(graceTimer); graceTimer = null; }
      if (pendingTimer !== null) { clearTimer(pendingTimer); pendingTimer = null; }
      holds.clear();
      pending.clear();
      running.clear();
      epochSeq = 0;
      runEpochs.clear();
      launchEpochs.clear();
      knownNonClients.clear();
      knownClients = null;
      coolingDown = false;
      graceOwner = null;
      if (active) {
        active = false;
        emit(false);
      }
    },
  };
}

export const gameActive = createGameActiveController();

export const captureGameActiveEpoch = (gameId: string) => gameActive.captureEpoch(gameId);
export const beginGameFireHold = (gameId: string) => gameActive.beginLaunch(gameId, { flush: true });
export const markGameLaunchPending = (gameId: string, remainingMs?: number, opts?: { flush?: boolean; ifEpoch?: number }) => gameActive.markPending(gameId, remainingMs, opts);
export const clearGameLaunchPending = (gameId: string, opts?: { ifEpoch?: number }) => gameActive.clearPending(gameId, opts);
export const noteGameRunning = (gameId: string, isRunning: boolean, opts?: { flush?: boolean; ifEpoch?: number }) => gameActive.setRunning(gameId, isRunning, opts);
export const noteGameStopped = (gameId: string) => gameActive.noteStopped(gameId);
export const syncKnownClientGames = (clientIds: readonly string[], nonClientIds?: readonly string[]) => gameActive.syncKnownClients(clientIds, nonClientIds);
export const isGameActive = () => gameActive.isActive();

/** True while any client game is launching, pending Steam startup, running, or in its post-exit settle grace. */
export function useGameActive(): boolean {
  const storeActive = useSyncExternalStore(gameActive.subscribe, gameActive.isActive, () => false);
  const mutating = useIsMutating({ mutationKey: ["launch_play"] }) > 0;
  return storeActive || mutating;
}
