// Coordinates the Kiln update offer toast ("SelfUpdateTray") flying into the top live notice strip's orange Update
// button ("DirectUpdateStrip") like a black hole, so both never stay up side by side.
// Pure geometry and state-decision helpers live here alongside the tiny store bridging UpdateNotice, LiveNoticeDock
// and TrayHost.
import { create } from "zustand";
import type { UpdateStatus } from "../api/commands";
import { useUpdateStore } from "../api/update";

/** How long the offer toast stays visible before flying into the strip's Update button (ms). */
export const ABSORB_HOLD_MS = 2000;
/** Clamped resume delay after hover/focus leaves the toast before flight starts (ms). */
export const ABSORB_RESUME_MIN_MS = 450;
export const ABSORB_RESUME_MAX_MS = 900;
/** Duration of the black-hole flight into the strip button (ms). */
export const ABSORB_FLIGHT_MS = 750;
/** Fraction of flight elapsed when the strip button begins its landing catch pulse. */
export const ABSORB_LAND_AT = 0.88;
/** Duration of the plain-fade fallback when the target rect cannot be measured (ms). */
export const ABSORB_FADE_MS = 260;
/** Duration of the strip button's landing pulse animation (ms). */
export const ABSORB_PULSE_MS = 720;

export const REDUCED_MOTION_QUERY = "(prefers-reduced-motion: reduce)";

export interface RectLike {
  left: number;
  top: number;
  width: number;
  height: number;
}

export interface FlightVector {
  /** Horizontal and vertical translation in px from the toast's centre to the strip button's centre. */
  dx: number;
  dy: number;
  /** Perpendicular arc offset in px so the toast curves into the vortex instead of sliding on a straight line. */
  arcX: number;
  arcY: number;
  /** Swirl rotation in degrees (signed by horizontal travel direction). */
  spinDeg: number;
  /** Straight-line distance between centres in px. */
  distance: number;
}

/** True when a DOMRect has finite, strictly positive dimensions that can anchor a FLIP flight. */
export function isMeasurableRect(r: RectLike | null | undefined): r is RectLike {
  if (!r) return false;
  return (
    Number.isFinite(r.left) &&
    Number.isFinite(r.top) &&
    Number.isFinite(r.width) &&
    Number.isFinite(r.height) &&
    r.width > 0 &&
    r.height > 0
  );
}

const round1 = (n: number) => Math.round(n * 10) / 10;

/** Computes the FLIP transform vector from the toast rect to the strip Update button rect; null if either cannot be measured. */
export function computeFlightVector(
  from: RectLike | null | undefined,
  to: RectLike | null | undefined,
): FlightVector | null {
  if (!isMeasurableRect(from) || !isMeasurableRect(to)) return null;
  const fromCx = from.left + from.width / 2;
  const fromCy = from.top + from.height / 2;
  const toCx = to.left + to.width / 2;
  const toCy = to.top + to.height / 2;
  const dx = toCx - fromCx;
  const dy = toCy - fromCy;
  const distance = Math.hypot(dx, dy);
  const dir = dx >= 0 ? 1 : -1;
  const arcMag = distance > 8 ? Math.min(18, Math.max(6, distance * 0.055)) : 0;
  let arcX = 0;
  let arcY = 0;
  if (distance > 1) {
    // Unit perpendicular biased downward (+y) when horizontal so the toast dips gently into the button.
    let px = -dy / distance;
    let py = dx / distance;
    if (py < 0) {
      px = -px;
      py = -py;
    }
    arcX = px * arcMag;
    arcY = py * arcMag;
  }
  const spinMag = distance < 24 ? 90 : Math.min(165, 105 + distance * 0.16);
  return {
    dx: round1(dx),
    dy: round1(dy),
    arcX: round1(arcX),
    arcY: round1(arcY),
    spinDeg: dir * Math.round(spinMag),
    distance: round1(distance),
  };
}

/** Clamped hold delay after the pointer or keyboard focus leaves the toast prior to flight. */
export function resumeHoldDelayMs(remainingMs: number): number {
  if (!Number.isFinite(remainingMs)) return ABSORB_RESUME_MIN_MS;
  return Math.max(ABSORB_RESUME_MIN_MS, Math.min(ABSORB_RESUME_MAX_MS, Math.round(remainingMs)));
}

export type OfferAbsorbAction =
  /** Keep today's toast open as-is (no visible strip button, another phase, or manual header toggle). */
  | "keep-toast"
  /** Reduced motion + visible strip button: suppress the toast with no flight and statically highlight the button. */
  | "suppress-reduced"
  /** Normal motion + visible strip button: show briefly, then animate into the strip button. */
  | "schedule-flight"
  /** Already absorbed for this offer while the strip button is visible: keep the toast closed. */
  | "already-absorbed";

export interface DecideOfferAbsorbInput {
  isOffer: boolean;
  version: string | null;
  open: boolean;
  manualOpen: boolean;
  stripVisible: boolean;
  reducedMotion: boolean;
  absorbedVersions: ReadonlySet<string>;
}

/** Pure policy deciding how the offer toast behaves alongside (or without) the top strip's Update button. */
export function decideOfferAbsorb(input: DecideOfferAbsorbInput): OfferAbsorbAction {
  if (!input.isOffer || !input.version) return "keep-toast";
  if (!input.stripVisible) return "keep-toast";
  if (input.manualOpen) return "keep-toast";
  if (input.absorbedVersions.has(input.version)) return "already-absorbed";
  if (!input.open) return "keep-toast";
  return input.reducedMotion ? "suppress-reduced" : "schedule-flight";
}

export function isReducedMotion(): boolean {
  return typeof window !== "undefined" && !!window.matchMedia?.(REDUCED_MOTION_QUERY).matches;
}

/** True when the registered strip Update button is connected and not hidden or collapsed by CSS/attributes.
 *  Note: deliberately ignores transient entrance opacity so the strip's 160 ms fade-in never looks hidden. */
export function isStripTargetShowing(btn: HTMLElement | null | undefined): boolean {
  if (!btn || !btn.isConnected) return false;
  if (btn.hidden || btn.closest("[hidden], [aria-hidden='true']")) return false;
  if (typeof window === "undefined" || typeof window.getComputedStyle !== "function") return true;
  let cur: HTMLElement | null = btn;
  while (cur && cur !== document.body && cur !== document.documentElement) {
    const cs = window.getComputedStyle(cur);
    if (cs.display === "none" || cs.visibility === "hidden" || cs.visibility === "collapse") return false;
    const clipped =
      cs.overflowY === "hidden" || cs.overflowY === "clip" || cs.overflow === "hidden" || cs.overflow === "clip";
    if (clipped && (cs.height === "0px" || cs.maxHeight === "0px" || cs.width === "0px" || cs.maxWidth === "0px")) {
      return false;
    }
    if (cur.classList.contains("k-notice-dock")) break;
    cur = cur.parentElement;
  }
  return true;
}

export interface StripTarget {
  el: HTMLButtonElement;
  version: string;
}

interface UpdateAbsorbState {
  stripTarget: StripTarget | null;
  absorbedVersions: ReadonlySet<string>;
  pulsingVersion: string | null;
  pulseSeq: number;
  setStripTarget: (target: StripTarget | null) => void;
  markAbsorbed: (version: string, opts?: { pulse?: boolean }) => void;
  triggerPulse: (version: string) => void;
  clearPulse: (version: string, seq?: number) => void;
  reset: () => void;
}

export const useUpdateAbsorbStore = create<UpdateAbsorbState>((set, get) => ({
  stripTarget: null,
  absorbedVersions: new Set<string>(),
  pulsingVersion: null,
  pulseSeq: 0,
  setStripTarget: (stripTarget) => set({ stripTarget }),
  markAbsorbed: (version, opts) => {
    const cur = get();
    const next = cur.absorbedVersions.has(version) ? cur.absorbedVersions : new Set(cur.absorbedVersions).add(version);
    if (opts?.pulse) {
      set({ absorbedVersions: next, pulsingVersion: version, pulseSeq: cur.pulseSeq + 1 });
    } else {
      set({ absorbedVersions: next });
    }
  },
  triggerPulse: (version) => {
    const cur = get();
    set({ pulsingVersion: version, pulseSeq: cur.pulseSeq + 1 });
  },
  clearPulse: (version, seq) => {
    const cur = get();
    if (cur.pulsingVersion !== version) return;
    if (seq !== undefined && cur.pulseSeq !== seq) return;
    set({ pulsingVersion: null });
  },
  reset: () => set({ stripTarget: null, absorbedVersions: new Set<string>(), pulsingVersion: null, pulseSeq: 0 }),
}));

/** Opens the update offer from tray notifications or manual update checks without leaving the toast stuck up beside
 *  the top strip's Update button. */
export function revealUpdateOffer(nextStatus?: UpdateStatus): void {
  const updateStore = useUpdateStore.getState();
  const s = nextStatus ?? updateStore.status;
  if (!s || s.justUpdated || s.phase !== "available" || !s.available) {
    updateStore.setOpen(true, "manual");
    return;
  }
  const version = s.available.version;
  const absorb = useUpdateAbsorbStore.getState();
  const stripVisible = absorb.stripTarget?.version === version && isStripTargetShowing(absorb.stripTarget.el);
  if (!stripVisible) {
    // Open in "auto" mode so if the strip mounts on the same check commit (e.g. manual Check now), SelfUpdateTray
    // still absorbs into it; if no strip mounts, it stays open as today's toast.
    updateStore.setOpen(true, "auto");
    return;
  }
  if (isReducedMotion()) {
    absorb.markAbsorbed(version, { pulse: false });
    updateStore.setOpen(false);
    return;
  }
  if (absorb.absorbedVersions.has(version)) {
    updateStore.setOpen(false);
    absorb.triggerPulse(version);
    return;
  }
  updateStore.setOpen(true, "auto");
}
