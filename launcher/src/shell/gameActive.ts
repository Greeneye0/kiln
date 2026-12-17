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
  /** Synchronously holds the fire off before launch_begin / Steam handoff; release() clears the hold cleanly on cancel
   *  or error without waiting for the post-run exit grace. */
  beginLaunch: (gameId: string, opts?: { flush?: boolean }) => LaunchHold;
  /** Tracks a launch Steam was asked for (rememberLaunch / seedLaunch) until the game runs, is forgotten, or times out. */
  markPending: (gameId: string, remainingMs?: number, opts?: { flush?: boolean }) => void;
  /** Drops a pending wait (e.g. "Stop waiting" or wait timeout). */
  clearPending: (gameId: string) => void;
  /** Updates whether a client game install is currently running (from kiln://game or game_status). */
  setRunning: (gameId: string, isRunning: boolean, opts?: { flush?: boolean }) => void;
  /** Records an explicit kiln://game "stopped" event: clears running and any pending launch for that game, holding the
   *  exit grace if a game run or pending launch was active. */
  noteStopped: (gameId: string) => void;
  /** Removes running/pending entries for client installs removed from game_list. */
  syncKnownClients: (clientIds: readonly string[]) => void;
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
  let knownClients: Set<string> | null = null;
  let nextToken = 0;
  let coolingDown = false;
  let graceTimer: ReturnType<typeof setTimeout> | null = null;
  let pendingTimer: ReturnType<typeof setTimeout> | null = null;
  let active = false;
  const listeners = new Set<() => void>();

  const cancelGrace = () => {
    if (graceTimer !== null) {
      clearTimer(graceTimer);
      graceTimer = null;
    }
    coolingDown = false;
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

  const startGrace = () => {
    if (graceTimer !== null) {
      clearTimer(graceTimer);
      graceTimer = null;
    }
    if (graceMs <= 0) {
      coolingDown = false;
      sync(false);
      return;
    }
    coolingDown = true;
    graceTimer = setTimer(() => {
      graceTimer = null;
      coolingDown = false;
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
    beginLaunch: (gameId, callOpts) => {
      const token = ++nextToken;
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
      if (!gameId || running.has(gameId)) return;
      const ms = remainingMs ?? steamWaitMs;
      if (ms <= 0) return;
      cancelGrace();
      pending.set(gameId, now() + ms);
      reschedulePendingTimer();
      sync(callOpts?.flush !== false);
    },
    clearPending: (gameId) => {
      if (!pending.delete(gameId)) return;
      reschedulePendingTimer();
      sync(false);
    },
    setRunning: (gameId, isRunning, callOpts) => {
      if (!gameId) return;
      if (isRunning) {
        cancelGrace();
        running.add(gameId);
        if (pending.delete(gameId)) reschedulePendingTimer();
        sync(callOpts?.flush === true);
        return;
      }
      const wasRunning = running.delete(gameId);
      if (!wasRunning) return;
      if (pending.delete(gameId)) reschedulePendingTimer();
      pruneExpiredPending();
      reschedulePendingTimer();
      if (!rawActive()) startGrace();
      else sync(false);
    },
    noteStopped: (gameId) => {
      if (!gameId) return;
      const wasRunning = running.delete(gameId);
      const wasPending = pending.delete(gameId);
      if (wasPending) reschedulePendingTimer();
      pruneExpiredPending();
      reschedulePendingTimer();
      if (!rawActive()) {
        if (wasRunning || wasPending || coolingDown) startGrace();
        else sync(false);
      } else {
        sync(false);
      }
    },
    syncKnownClients: (clientIds) => {
      const nextSet = new Set(clientIds);
      if (knownClients !== null) {
        let droppedRunning = false;
        let droppedPending = false;
        for (const prev of knownClients) {
          if (nextSet.has(prev)) continue;
          if (running.delete(prev)) droppedRunning = true;
          if (pending.delete(prev)) droppedPending = true;
        }
        if (droppedPending) reschedulePendingTimer();
        if (droppedRunning && !rawActive()) startGrace();
        else if (droppedRunning || droppedPending) sync(false);
      }
      knownClients = nextSet;
    },
    reset: () => {
      if (graceTimer !== null) { clearTimer(graceTimer); graceTimer = null; }
      if (pendingTimer !== null) { clearTimer(pendingTimer); pendingTimer = null; }
      holds.clear();
      pending.clear();
      running.clear();
      knownClients = null;
      coolingDown = false;
      if (active) {
        active = false;
        emit(false);
      }
    },
  };
}

export const gameActive = createGameActiveController();

export const beginGameFireHold = (gameId: string) => gameActive.beginLaunch(gameId, { flush: true });
export const markGameLaunchPending = (gameId: string, remainingMs?: number) => gameActive.markPending(gameId, remainingMs);
export const clearGameLaunchPending = (gameId: string) => gameActive.clearPending(gameId);
export const noteGameRunning = (gameId: string, isRunning: boolean, opts?: { flush?: boolean }) => gameActive.setRunning(gameId, isRunning, opts);
export const noteGameStopped = (gameId: string) => gameActive.noteStopped(gameId);
export const syncKnownClientGames = (clientIds: readonly string[]) => gameActive.syncKnownClients(clientIds);
export const isGameActive = () => gameActive.isActive();

/** True while any client game is launching, pending Steam startup, running, or in its post-exit settle grace. */
export function useGameActive(): boolean {
  const storeActive = useSyncExternalStore(gameActive.subscribe, gameActive.isActive, () => false);
  const mutating = useIsMutating({ mutationKey: ["launch_play"] }) > 0;
  return storeActive || mutating;
}
