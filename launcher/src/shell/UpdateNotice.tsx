// The launcher update in the header: a word beside the tasks (Update, Updating, Restart, Updated) and its notice,
// which opens for a new offer or when the bar cannot show a ready or installed update. Each state is one line
// and its buttons; sources, fallbacks and failures go to launcher.log, and a failed download is a short toast.
//   available     "Kiln <version>"        Skip, Update (or Download for a .deb or development build)
//   downloading   "Updating…" and a bar
//   ready         "Ready to restart"       Later, Restart. The launcher restarts by itself after a short countdown
//                                          (closing the notice stops it; a hidden window waits until it is shown, 32.9),
//                                          unless the game runs or Pack Studio or an editor
//                                          has unsaved work: then it says why it waited and the player restarts. A start of
//                                          the game under way and a running task are waited for (shell/updateApply.ts);
//                                          Restart is held while the game starts (the backend refuses it too); a running game does not hold it.
//   just updated  "Updated to <version>"   The Kiln runtime the launcher ships goes into the game by itself while the
//                                          game is closed, once per update (the ordinary install: its backup, its
//                                          refusals; a toast says so), then the notice goes. While the game runs: Later,
//                                          Update game (held) and why. Any other runtime (a newer Library bundle, a switch
//                                          back's older Kiln) keeps Update game (and Play puts a switch back's in).
//                                          (0.2.0-dev.31.12) Play's banner offers the same Update game (updateGame).
// Only in builds that update themselves: the Nexus Mods build (app_info.distribution "nexus") has no word, no notice
// and no update feed (api/distribution.ts).
import { useIsMutating, useQuery, useQueryClient } from "@tanstack/react-query";
import { X } from "lucide-react";
import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type CSSProperties, type FocusEvent, type ReactNode, type RefObject } from "react";
import * as api from "../api/commands";
import type { UpdateStatus } from "../api/commands";
import { qk, useDistribution, useGame, useGameStatus, useRuntimeChanges } from "../api/hooks";
import { readyVersion, useUpdate, useUpdateFeed, useUpdateStore } from "../api/update";
import { buildLabel } from "../api/channel";
import { Button, IconButton, ProgressBar, displayTaskTitle, toast, useTasks, waitTask } from "../ui";
import { COOK_AHEAD } from "./cookAhead";
import { updateGame } from "./runtimeChange";
import { RuntimeFailure } from "./RuntimeFailure";
import { useRuntimeDownload } from "./runtimeDownload";
import { useLaunchMemo } from "./play";
import { useStartWarnings } from "./sfiWarnings";
import { applyKey, applyWait, autoTried, loadDecided, restartHold, runtimeToApply, saveDecided, sessionStore, type ApplyWait, type RestartDecision } from "./updateApply";
import { useUnsavedKind } from "./unsaved";
import { usePageHidden } from "./pageHidden";
import { useNewLook } from "./newLook";
import {
  ABSORB_FADE_MS,
  ABSORB_FLIGHT_MS,
  ABSORB_HOLD_MS,
  ABSORB_LAND_AT,
  REDUCED_MOTION_QUERY,
  computeFlightVector,
  decideOfferAbsorb,
  isMeasurableRect,
  isReducedMotion,
  isStripTargetShowing,
  resumeHoldDelayMs,
  useUpdateAbsorbStore,
  type FlightVector,
  type RectLike,
} from "./updateAbsorb";
import { usePendingEdits } from "../editor/kiln/pending";
import { t, useT } from "../i18n";
import "./update.css";

/** A short error toast; the detail is in launcher.log. */
const failed = (title: string) => toast.error({ code: "internal", message: title });

/** How long the notice counts down before the launcher restarts into a ready update by itself (tests in the browser
 *  mock: window.__kilnRestartDelayMs). */
const restartDelay = () => (window as unknown as { __kilnRestartDelayMs?: number }).__kilnRestartDelayMs ?? 5000;

function wordFor(s: UpdateStatus): { text: string; tone: "info" | "ember" | "ok" } | null {
  if (s.justUpdated) return { text: t("shell.updateNotice.updated"), tone: "ok" };
  if (s.phase === "ready") return { text: t("shell.updateNotice.restart"), tone: "ok" };
  if (s.phase === "downloading") return { text: t("shell.gameState.updating"), tone: "ember" };
  if (s.phase === "available" && s.available) return { text: t("common.update"), tone: "info" };
  return null;
}

/** The header's update word and notice: direct builds only (none in the Nexus build, nor before app_info answers). */
export function UpdateTray() {
  return useDistribution() === "direct" ? <SelfUpdateTray /> : null;
}

function useReducedMotion(): boolean {
  return useSyncExternalStore(
    (changed) => {
      if (typeof window === "undefined") return () => {};
      const q = window.matchMedia?.(REDUCED_MOTION_QUERY);
      q?.addEventListener?.("change", changed);
      return () => q?.removeEventListener?.("change", changed);
    },
    isReducedMotion,
    () => false,
  );
}

type FlightState =
  | { kind: "none" }
  | { kind: "flying"; version: string; vector: FlightVector; baseOffset: { x: number; y: number } }
  | { kind: "fading"; version: string };

interface OfferFrameProps {
  cardRef: RefObject<HTMLDivElement>;
  flight: FlightState;
  onMouseEnter: () => void;
  onMouseLeave: () => void;
  onFocusCapture: () => void;
  onBlurCapture: (e: FocusEvent<HTMLDivElement>) => void;
  onInteract: () => void;
}

function SelfUpdateTray() {
  const t = useT();
  useUpdateFeed();
  const s = useUpdate();
  const open = useUpdateStore((x) => x.open);
  const openMode = useUpdateStore((x) => x.openMode);
  const setOpen = useUpdateStore((x) => x.setOpen);
  const away = usePageHidden();
  const reduced = useReducedMotion();
  const stripTarget = useUpdateAbsorbStore((x) => x.stripTarget);
  const absorbedVersions = useUpdateAbsorbStore((x) => x.absorbedVersions);
  const trayRef = useRef<HTMLDivElement>(null);
  const wordRef = useRef<HTMLButtonElement>(null);
  const cardRef = useRef<HTMLDivElement>(null);
  const [flight, setFlight] = useState<FlightState>({ kind: "none" });
  const [pausedByUser, setPausedByUser] = useState(false);
  const pausedByUserRef = useRef(false);
  const hoveredRef = useRef(false);
  const focusedRef = useRef(false);
  const holdVersionRef = useRef<string | null>(null);
  const holdRemainingRef = useRef<number>(ABSORB_HOLD_MS);
  const holdStartedAtRef = useRef<number | null>(null);
  // Keep the restart clock alive when the strip takes over from the automatic card.
  const plan = useRestartAfterUpdate(s);
  const ready = readyVersion(s);
  const readyStrip = useUpdateStore((x) => x.readyStrip);
  const { left, why, blocked } = plan;
  useLayoutEffect(() => {
    useUpdateStore.setState({ restart: ready ? { version: ready, left, why, blocked } : null });
  }, [ready, left, why, blocked]);
  useEffect(() => {
    // Read the latest measurement after the bar's layout effect, including late mounts and hidden bars.
    if (ready) useUpdateStore.getState().syncReady();
  }, [ready, readyStrip]);
  const apply = useApplyAfterUpdate(s);
  const updatedTo = s?.justUpdated?.to;
  useEffect(() => {
    // The visible strip records the success in its layout effect, before this fallback can run.
    if (updatedTo) useUpdateStore.getState().announceSuccess(updatedTo, "fallback");
  }, [updatedTo]);
  useLayoutEffect(() => {
    if (updatedTo && open && openMode === "manual") {
      trayRef.current?.querySelector<HTMLButtonElement>('[role="dialog"] button')?.focus({ preventScroll: true });
    }
  }, [updatedTo, open, openMode]);
  // closing the notice while an update is ready (Escape, the header word, Later, dismiss) stops the restart by itself:
  // no countdown runs out of sight
  const stop = useRef(plan.stop);
  stop.current = plan.stop;
  const close = useCallback((focusWord = false) => {
    const st = useUpdateStore.getState();
    if (st.status?.phase === "ready") stop.current();
    if (st.open && st.status?.justUpdated && (focusWord || trayRef.current?.contains(document.activeElement))) {
      wordRef.current?.focus({ preventScroll: true });
    }
    setFlight({ kind: "none" });
    setOpen(false);
  }, [setOpen]);
  useEffect(() => {
    if (!open) return;
    const esc = (e: KeyboardEvent) => { if (e.key === "Escape") close(); };
    document.addEventListener("keydown", esc);
    return () => document.removeEventListener("keydown", esc);
  }, [open, close]);

  const isOffer = !!s && !s.justUpdated && s.phase === "available" && !!s.available;
  const offerVersion = isOffer ? s.available!.version : null;
  const stripVisible = !!offerVersion && stripTarget?.version === offerVersion && isStripTargetShowing(stripTarget.el);
  // (33.12 owner review) Hearth Dusk never shows the header's UPDATE word, or its card, beside the full-width UPDATE
  // AVAILABLE strip: while the strip shows the offer it is the one place to act on it (a reveal from the tray or a check
  // pulses its button instead of opening the card). Dismissed (its ×), or past the offer (downloading, ready, updated),
  // the word is back in the header.
  const newLook = useNewLook();
  const stripOwnsOffer = newLook && stripVisible;
  const decision = decideOfferAbsorb({
    isOffer,
    version: offerVersion,
    open,
    manualOpen: openMode === "manual",
    stripVisible,
    reducedMotion: reduced,
    absorbedVersions,
  });

  useLayoutEffect(() => {
    if (!isOffer || !open || holdVersionRef.current !== offerVersion) {
      holdVersionRef.current = isOffer && open ? offerVersion : null;
      holdRemainingRef.current = ABSORB_HOLD_MS;
      holdStartedAtRef.current = null;
      // A check can unmount the card while the notice stays open. Its hover and
      // focus handlers may never receive leave or blur in that case.
      if (!isOffer || !open) {
        hoveredRef.current = false;
        focusedRef.current = false;
        pausedByUserRef.current = false;
        setPausedByUser(false);
      }
    }

    if (stripOwnsOffer && offerVersion) {
      if (flight.kind !== "none") setFlight({ kind: "none" });
      const absorb = useUpdateAbsorbStore.getState();
      if (!absorb.absorbedVersions.has(offerVersion)) absorb.markAbsorbed(offerVersion, { pulse: open && !reduced });
      else if (open) absorb.triggerPulse(offerVersion);
      if (open) setOpen(false);
      return;
    }

    if (decision === "suppress-reduced" && offerVersion) {
      if (flight.kind !== "none") setFlight({ kind: "none" });
      useUpdateAbsorbStore.getState().clearPulse(offerVersion);
      useUpdateAbsorbStore.getState().markAbsorbed(offerVersion, { pulse: false });
      setOpen(false);
      return;
    }

    if (decision === "already-absorbed") {
      if (flight.kind !== "none") setFlight({ kind: "none" });
      if (open) setOpen(false);
      return;
    }

    if (decision === "keep-toast") {
      if (flight.kind !== "none") setFlight({ kind: "none" });
      return;
    }

    if (!offerVersion) return;

    // Flight or fallback fade already running for this offer version: let Effect 2 finish it.
    if (flight.kind !== "none") {
      if (flight.version !== offerVersion) setFlight({ kind: "none" });
      return;
    }

    if (away || pausedByUser) return;

    const delay = holdRemainingRef.current;
    const startedAt = Date.now();
    holdStartedAtRef.current = startedAt;
    const timer = setTimeout(() => {
      holdStartedAtRef.current = null;
      holdRemainingRef.current = 0;
      if (isReducedMotion()) {
        useUpdateAbsorbStore.getState().markAbsorbed(offerVersion, { pulse: false });
        setOpen(false);
        return;
      }
      const curTarget = useUpdateAbsorbStore.getState().stripTarget;
      if (!curTarget || curTarget.version !== offerVersion || !isStripTargetShowing(curTarget.el)) {
        return;
      }
      const cardEl = cardRef.current;
      const trayEl = trayRef.current;
      const fromRect = cardEl?.getBoundingClientRect();
      const toRect = curTarget.el.getBoundingClientRect();
      const vector = computeFlightVector(fromRect, toRect);
      if (!vector || !fromRect) {
        setFlight({ kind: "fading", version: offerVersion });
        return;
      }
      const parentRect = trayEl?.getBoundingClientRect();
      const baseOffset = parentRect
        ? {
            x: fromRect.left + fromRect.width / 2 - parentRect.left,
            y: fromRect.top + fromRect.height / 2 - parentRect.top,
          }
        : { x: 0, y: 0 };
      setFlight({ kind: "flying", version: offerVersion, vector, baseOffset });
    }, delay);

    return () => {
      clearTimeout(timer);
      if (holdStartedAtRef.current !== null) {
        const elapsed = Date.now() - holdStartedAtRef.current;
        holdRemainingRef.current = Math.max(0, holdRemainingRef.current - elapsed);
        holdStartedAtRef.current = null;
      }
    };
  }, [decision, isOffer, offerVersion, open, away, pausedByUser, flight, setOpen, stripOwnsOffer, reduced]);

  useEffect(() => {
    if (flight.kind === "none") return;
    if (flight.kind === "fading") {
      const { version } = flight;
      const timer = setTimeout(() => {
        useUpdateAbsorbStore.getState().markAbsorbed(version, { pulse: !isReducedMotion() });
        setOpen(false);
        setFlight({ kind: "none" });
      }, ABSORB_FADE_MS);
      return () => clearTimeout(timer);
    }

    const { version, baseOffset } = flight;
    let finished = false;
    let pulsed = false;
    const finish = () => {
      if (finished) return;
      finished = true;
      useUpdateAbsorbStore.getState().markAbsorbed(version, { pulse: !pulsed && !isReducedMotion() });
      setOpen(false);
      setFlight({ kind: "none" });
    };

    const pulseTimer = setTimeout(() => {
      if (finished) return;
      pulsed = true;
      if (!isReducedMotion()) {
        useUpdateAbsorbStore.getState().triggerPulse(version);
      }
    }, Math.round(ABSORB_FLIGHT_MS * ABSORB_LAND_AT));

    const finishTimer = setTimeout(finish, ABSORB_FLIGHT_MS);

    const retarget = () => {
      const cardEl = cardRef.current;
      const trayEl = trayRef.current;
      const target = useUpdateAbsorbStore.getState().stripTarget;
      if (!cardEl || !trayEl || !target || target.version !== version) return;
      const parentRect = trayEl.getBoundingClientRect();
      const toRect = target.el.getBoundingClientRect();
      if (!isMeasurableRect(parentRect) || !isMeasurableRect(toRect)) return;
      const fromCenter: RectLike = {
        left: parentRect.left + baseOffset.x - 1,
        top: parentRect.top + baseOffset.y - 1,
        width: 2,
        height: 2,
      };
      const next = computeFlightVector(fromCenter, toRect);
      if (!next) return;
      cardEl.style.setProperty("--bh-dx", `${next.dx}px`);
      cardEl.style.setProperty("--bh-dy", `${next.dy}px`);
      cardEl.style.setProperty("--bh-arc-x", `${next.arcX}px`);
      cardEl.style.setProperty("--bh-arc-y", `${next.arcY}px`);
      cardEl.style.setProperty("--bh-spin", `${next.spinDeg}deg`);
    };

    window.addEventListener("resize", retarget);
    const targetEl = useUpdateAbsorbStore.getState().stripTarget?.el;
    const dockEl = targetEl?.closest<HTMLElement>(".k-notice-dock") ?? targetEl ?? null;
    const ro = typeof ResizeObserver !== "undefined" && dockEl ? new ResizeObserver(retarget) : null;
    if (dockEl) ro?.observe(dockEl);

    return () => {
      clearTimeout(pulseTimer);
      clearTimeout(finishTimer);
      window.removeEventListener("resize", retarget);
      ro?.disconnect();
    };
  }, [flight, setOpen]);

  const updateUserPause = useCallback(() => {
    const engaged = hoveredRef.current || focusedRef.current;
    const wasPaused = pausedByUserRef.current;
    if (engaged === wasPaused) return;
    pausedByUserRef.current = engaged;
    if (wasPaused && !engaged) {
      holdRemainingRef.current = resumeHoldDelayMs(holdRemainingRef.current);
    }
    setPausedByUser(engaged);
  }, []);

  const offerFrame: OfferFrameProps = {
    cardRef,
    flight,
    onMouseEnter: () => {
      if (flight.kind !== "none") return;
      hoveredRef.current = true;
      updateUserPause();
    },
    onMouseLeave: () => {
      hoveredRef.current = false;
      updateUserPause();
    },
    onFocusCapture: () => {
      if (flight.kind !== "none") return;
      focusedRef.current = true;
      updateUserPause();
    },
    onBlurCapture: (e) => {
      if (e.currentTarget.contains(e.relatedTarget as Node | null)) return;
      focusedRef.current = false;
      updateUserPause();
    },
    onInteract: () => {
      setOpen(true, "manual");
    },
  };

  const word = s && wordFor(s);
  if (!s || !word || stripOwnsOffer) return null;
  const expanded = open && flight.kind === "none";
  return (
    <div ref={trayRef} className="k-upd">
      <button ref={wordRef} type="button" className={`k-upd-btn k-tone-${word.tone}`} onClick={() => (expanded ? close(true) : setOpen(true, "manual"))} aria-expanded={expanded} aria-haspopup="dialog"
        aria-label={t("shell.updateNotice.trayAria", { word: word.text })}>
        <span className="k-sc">{word.text}</span>
      </button>
      {open && <UpdateCard s={s} plan={plan} apply={apply} onClose={() => close(true)} offerFrame={offerFrame} />}
    </div>
  );
}

// ---------------------------------------------------------------- the restart, by itself

interface RestartPlan {
  /** Seconds until the launcher restarts by itself; null while it does not count down. */
  left: number | null;
  /** Why it waits, in words; null when it does not. */
  why: string | null;
  /** Why Restart is held (its tooltip): a task runs, the game starts. Null: it can restart now (also under a running game:
   *  the next launcher's own install waits for the game to close). */
  blocked: string | null;
  /** No restart by itself for this update (Later, the notice closed). */
  stop: () => void;
}

/** The ready update the player started (not a channel switch: its dialog restarts): counts down and restarts, unless the
 *  game runs or there is unsaved work, which holds it for good (the player restarts); a start of the game under way and a
 *  running task are waited for. The backend's update_restart refuses under a starting game too. */
function useRestartAfterUpdate(s: UpdateStatus | null): RestartPlan {
  const tasks = useTasks((x) => x.tasks);
  const order = useTasks((x) => x.order);
  const blocking = order.map((id) => tasks[id]).find((x) => x && (x.state === "running" || x.state === "queued") && x.kind !== "update_install" && x.kind !== "update_switch"
    // the background cook stops for whoever comes: nothing waits for it
    && x.kind !== COOK_AHEAD);
  const { game } = useGame();
  const gs = useGameStatus(game?.id);
  const unsaved = useUnsavedKind();
  // the save editor writing a save (a restore has no unsaved changes): waited for, as closing the window asks then
  const writing = usePendingEdits((x) => x.busy);
  const running = !!gs.data?.running;
  // a start under way: Play pressed (to the end of launch_play, the warning before Play included), its dialog open, or
  // Steam asked and the game not there yet (the Play control forgets that launch once Steam's wait is over)
  const playing = useIsMutating({ mutationKey: ["launch_play"] }) > 0;
  const asking = useStartWarnings((x) => x.asks.length > 0);
  const asked = useLaunchMemo((m) => (game ? m.at[game.id] !== undefined : false));
  const launching = playing || asking || (asked && !running);
  const hold = restartHold({ running, launching, writing, unsaved, task: blocking?.title ?? null });
  // a game whose status is not known yet: no countdown until it is (never a restart under a game that may run)
  const unknown = !!game && !gs.data;
  // (0.2.0-dev.32.9) no countdown out of sight: a window hidden in the tray (or minimised) never restarts by itself into
  // the update and comes back up on its own; the countdown starts once the window is shown again
  const away = usePageHidden();
  const version = readyVersion(s);
  // per ready version: held (the game or unsaved work held it: it stays with the player) or stopped (Later, a failure);
  // kept for this run of the launcher, so a page loaded again after its web process ended keeps them (updateApply.ts)
  const [decided, setDecided] = useState<Partial<Record<string, RestartDecision>>>(() => loadDecided(sessionStore()));
  useEffect(() => { saveDecided(sessionStore(), decided); }, [decided]);
  const mode = version ? decided[version] ?? "auto" : null;
  useEffect(() => {
    if (!version || typeof window === "undefined") return;
    const onLater = () => setDecided((d) => ({ ...d, [version]: "stopped" }));
    window.addEventListener("k-update-later", onLater);
    return () => window.removeEventListener("k-update-later", onLater);
  }, [version]);
  const holdKind = hold?.kind ?? null;
  useEffect(() => {
    if (version && mode === "auto" && (holdKind === "game" || holdKind === "unsaved")) setDecided((d) => ({ ...d, [version]: "held" }));
  }, [version, mode, holdKind]);
  const counting = !!version && mode === "auto" && !hold && !unknown && !away;
  const [now, setNow] = useState(() => Date.now());
  const [deadline, setDeadline] = useState<number | null>(null);
  useEffect(() => {
    const start = Date.now();
    setNow(start);
    setDeadline(counting ? start + restartDelay() : null);
  }, [counting, version]);
  useEffect(() => {
    if (deadline === null || !version || !counting) return;
    const tick = setInterval(() => setNow(Date.now()), 250);
    const go = setTimeout(() => {
      api.updateRestart().catch((e) => {
        toast.error(e, t("shell.channelSwitch.restartFailed"));
        setDecided((d) => ({ ...d, [version]: "stopped" }));
      });
    }, Math.max(0, deadline - Date.now()));
    return () => { clearInterval(tick); clearTimeout(go); };
  }, [deadline, version, counting]);
  const why = !version || mode === "stopped" ? null
    : hold?.kind === "game" ? t("shell.updateNotice.holdGame")
    : hold?.kind === "launch" ? t("shell.updateNotice.holdLaunch")
    : hold?.kind === "writing" ? t("shell.updateNotice.holdWriting")
    : hold?.kind === "unsaved" ? (hold.who === "studio" ? t("shell.updateNotice.holdStudio") : t("shell.updateNotice.holdEditor"))
    : hold?.kind === "task" ? t("shell.updateNotice.waitingFor", { task: displayTaskTitle(hold.title, t) }) : null;
  return {
    left: counting && deadline !== null ? Math.max(0, Math.ceil((deadline - now) / 1000)) : null,
    why,
    blocked: launching ? t("shell.updateNotice.holdLaunch")
      : writing ? t("shell.updateNotice.holdWriting")
      : blocking ? t("shell.updateNotice.waitingFor", { task: displayTaskTitle(blocking.title, t) }) : null,
    stop: () => { if (version) setDecided((d) => ({ ...d, [version]: "stopped" })); },
  };
}

// ---------------------------------------------------------------- the runtime the update brought, by itself

interface ApplyPlan {
  /** The Kiln that goes into the game by itself (the launcher's newer one); null: none. */
  next: string | null;
  /** Why it has not gone in yet. */
  wait: ApplyWait;
  /** A runtime change of this game runs (this one or another). */
  applying: boolean;
}

/** One automatic install per update and game in this session (updateApply.ts autoTried): a failure keeps Update game
 *  (and its toast says why), and after it no second runtime follows by itself (the cache's next offer after an install
 *  can be a Library bundle). */
const applied = autoTried;

/** After the restart into an update: the runtime it brought into the game, while the game is closed. */
function useApplyAfterUpdate(s: UpdateStatus | null): ApplyPlan {
  const qc = useQueryClient();
  const { game } = useGame();
  const to = s?.justUpdated?.to ?? null;
  const gs = useGameStatus(game?.id);
  const change = useRuntimeChanges((x) => (game ? x.last[game.id] : undefined));
  const next = to ? runtimeToApply(gs.data, s?.shippedRuntime) : null;
  const bundles = useQuery({ queryKey: qk.runtimeList, queryFn: api.runtimeList, enabled: !!next });
  const pending = !next || bundles.isError ? false : bundles.data ? bundles.data.some((b) => b.version === next && !!b.pending) : null;
  const wait = to && game ? applyWait(gs.data, pending) : null;
  const applying = change?.state === "running";
  // (0.2.0-dev.31.12) an install of this very Kiln already failed in this session (Play's Update game clicked before the
  // update status answered, which can take up to 10 s, or Runtime): that was the try, none follows by itself
  const triedNext = change?.state === "failed" && change.version === next;
  useEffect(() => {
    if (!to || !game || !next || wait || applying) return;
    const key = applyKey(to, game.id);
    if (applied.has(key)) return;
    applied.add(key);
    if (triedNext) return;
    void updateGame(qc, game, next, t("shell.updateNotice.appliedLead", { build: buildLabel(to) }))
      .then((ok) => { if (ok) api.updateAck().catch(() => {}); });
  }, [to, game, next, wait, applying, triedNext, qc]);
  return { next, wait, applying };
}

// ---------------------------------------------------------------- the notice

function Card({
  title,
  onDismiss,
  frame,
  children,
}: {
  title: string;
  onDismiss: () => void;
  frame?: OfferFrameProps;
  children?: ReactNode;
}) {
  const t = useT();
  const flight = frame?.flight;
  const animating = flight?.kind === "flying" || flight?.kind === "fading";
  const cls =
    flight?.kind === "flying"
      ? "k-upd-pop k-upd-flying"
      : flight?.kind === "fading"
        ? "k-upd-pop k-upd-fading"
        : "k-upd-pop";
  const style: CSSProperties | undefined =
    flight?.kind === "flying"
      ? ({
          "--bh-dx": `${flight.vector.dx}px`,
          "--bh-dy": `${flight.vector.dy}px`,
          "--bh-arc-x": `${flight.vector.arcX}px`,
          "--bh-arc-y": `${flight.vector.arcY}px`,
          "--bh-spin": `${flight.vector.spinDeg}deg`,
          "--bh-ms": `${ABSORB_FLIGHT_MS}ms`,
        } as CSSProperties)
      : flight?.kind === "fading"
        ? ({ "--bh-fade-ms": `${ABSORB_FADE_MS}ms` } as CSSProperties)
        : undefined;
  return (
    <div
      ref={frame?.cardRef}
      className={cls}
      style={style}
      role={animating ? undefined : "dialog"}
      aria-label={animating ? undefined : title}
      aria-hidden={animating || undefined}
      {...(animating ? { inert: "" } : {})}
      data-update-flight={animating ? flight.kind : undefined}
      onMouseEnter={frame?.onMouseEnter}
      onMouseLeave={frame?.onMouseLeave}
      onFocusCapture={frame?.onFocusCapture}
      onBlurCapture={frame?.onBlurCapture}
    >
      <div className="k-upd-head">
        <span className="k-upd-title">{title}</span>
        <IconButton label={t("common.dismiss")} size="s" icon={<X />} onClick={onDismiss} />
      </div>
      {children}
    </div>
  );
}

function UpdateCard({ s, plan, apply, onClose, offerFrame }: { s: UpdateStatus; plan: RestartPlan; apply: ApplyPlan; onClose: () => void; offerFrame?: OfferFrameProps }) {
  const t = useT();
  if (s.justUpdated) return <JustUpdated s={s} apply={apply} onClose={onClose} />;
  if (s.phase === "ready") return <ReadyCard plan={plan} onClose={onClose} />;
  if (s.phase === "downloading") {
    const p = s.progress;
    return (
      <Card title={t("shell.updateNotice.updating")} onDismiss={onClose}>
        <ProgressBar value={p?.total ? p.received / p.total : null} />
      </Card>
    );
  }
  return <Offer s={s} onClose={onClose} frame={offerFrame} />;
}

function Offer({ s, onClose, frame }: { s: UpdateStatus; onClose: () => void; frame?: OfferFrameProps }) {
  const t = useT();
  const [busy, setBusy] = useState(false);
  const a = s.available;
  if (!a) return <Card title={t("shell.updateNotice.upToDate")} onDismiss={onClose} />;
  const update = async () => {
    frame?.onInteract();
    setBusy(true);
    try {
      await waitTask(await api.updateInstall());
    } catch {
      failed(t("shell.updateNotice.updateFailed"));
    } finally {
      setBusy(false);
    }
  };
  const skip = () => api.updateSkip(a.version).then(onClose, () => failed(t("shell.updateNotice.skipFailed")));
  return (
    <Card title={t("shell.updateNotice.offerTitle", { build: buildLabel(a.version) })} onDismiss={onClose} frame={frame}>
      <div className="k-upd-actions">
        <Button variant="ghost" onClick={skip}>{t("shell.updateNotice.skip")}</Button>
        {s.install.inPlace
          ? <Button variant="primary" loading={busy} onClick={update}>{t("common.update")}</Button>
          : <Button variant="primary" data-menu-link={a.page || s.page} onClick={() => { frame?.onInteract(); void api.appOpenUrl(a.page || s.page).catch(() => failed(t("shell.channelSwitch.openPageFailed"))); }}>{t("shell.updateNotice.download")}</Button>}
      </div>
    </Card>
  );
}

function ReadyCard({ plan, onClose }: { plan: RestartPlan; onClose: () => void }) {
  const t = useT();
  const [busy, setBusy] = useState(false);
  const later = () => { plan.stop(); onClose(); };
  const restart = async () => {
    plan.stop();
    setBusy(true);
    try { await api.updateRestart(); } catch (e) { toast.error(e, t("shell.channelSwitch.restartFailed")); setBusy(false); }
  };
  return (
    <Card title={t("shell.updateNotice.readyTitle")} onDismiss={later}>
      {plan.left !== null && <span className="k-hint" role="status" data-testid="update-restart-in">{t("shell.updateNotice.restartingIn", { seconds: plan.left })}</span>}
      {plan.why && <span className="k-hint" data-testid="update-restart-why">{plan.why}</span>}
      <div className="k-upd-actions">
        <Button variant="ghost" onClick={later}>{t("shell.channelSwitch.later")}</Button>
        <Button variant="primary" loading={busy} disabled={!!plan.blocked} title={plan.blocked ?? undefined} onClick={restart}>{t("shell.updateNotice.restart")}</Button>
      </div>
    </Card>
  );
}

function JustUpdated({ s, apply, onClose }: { s: UpdateStatus; apply: ApplyPlan; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const { game } = useGame();
  const gs = useGameStatus(game?.id);
  const change = useRuntimeChanges((x) => (game ? x.last[game.id] : undefined));
  const u = s.justUpdated!;
  const rt = gs.data?.runtime;
  const running = !!gs.data?.running;
  const steamUpdating = !!gs.data?.steamUpdating;
  // the launcher ships a runtime: after an update it is in the launcher, not yet in the game; after a switch back from a
  // test build it is older than the game's, which came with the test build (InstallState.switchBack)
  const back = rt?.installed ? rt.switchBack ?? null : null;
  const next = rt?.installed ? rt.upgradeAvailable ?? back?.to ?? null : null;
  const downloading = useRuntimeDownload();
  const failed = !apply.applying && !!next && change?.state === "failed" && change.version === next;
  const holdTitle = running ? t("shell.updateNotice.closeGame") : steamUpdating ? t("play.banner.behindSteam") : undefined;
  const ack = () => {
    // Close before updateAck emits the next status so an available offer waiting behind justUpdated is not closed.
    onClose();
    void api.updateAck()
      .then((res) => {
        if (res && res.distribution !== "nexus" && useUpdateStore.getState().status?.justUpdated) {
          useUpdateStore.getState().setStatus(res);
        }
      })
      .catch((e) => toast.error(e));
  };
  const onUpdateGame = async () => {
    if (!game || !next) return;
    autoTried.add(applyKey(u.to, game.id));
    if (await updateGame(qc, game, next)) ack();
  };
  return (
    <Card title={t("shell.updateNotice.updatedTo", { build: buildLabel(u.to) })} onDismiss={ack}>
      {u.notes && <p className="k-notes-body">{u.notes}</p>}
      {game && apply.wait === "loading" && <span className="k-hint" data-testid="update-game-loading">{t("shell.updateNotice.lookingAtGame")}</span>}
      {apply.applying && next && <span className="k-hint" role="status" data-testid="update-game-applying">{t("shell.updateNotice.applying", { version: next })}</span>}
      {!apply.applying && apply.next && apply.wait === "running" && <span className="k-hint" data-testid="update-game-waiting">{t("shell.updateNotice.afterGame", { version: apply.next })}</span>}
      {!apply.applying && apply.next && apply.wait === "steam" && <span className="k-hint" data-testid="update-game-waiting">{t("shell.updateNotice.afterSteam", { version: apply.next })}</span>}
      {!apply.applying && apply.next && apply.wait === "download" && downloading && <span className="k-hint" role="status" data-testid="update-game-waiting">{t("shell.updateNotice.afterDownload", { version: apply.next })}</span>}
      {back && !rt?.upgradeAvailable && <span className="k-hint" data-testid="switch-back-runtime">{t("shell.updateNotice.switchBack", { from: back.from, to: back.to })}</span>}
      {failed && (
        <div className="k-hint k-error-text" role="alert" data-testid="update-game-failed">
          {t("play.banner.behindFailed")}{" "}
          <RuntimeFailure error={change?.error} platform={game?.platform} fallback={t("play.banner.noReason")} game={game ?? undefined} version={change?.version} />
        </div>
      )}
      {next && !apply.applying && (
        <div className="k-upd-actions">
          <Button variant="ghost" onClick={onClose}>{t("shell.channelSwitch.later")}</Button>
          <Button variant="primary" disabled={running || steamUpdating} title={holdTitle} onClick={onUpdateGame}>{t("shell.updateNotice.updateGame")}</Button>
        </div>
      )}
    </Card>
  );
}
