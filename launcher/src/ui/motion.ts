// Lightweight WAAPI motion system modeled on frostdev.io/kiln (kiln-motion.js):
// zero-idle animations, GPU-composited transforms/opacity, strict prefers-reduced-motion compliance,
// and short-lived ember glimmers ([data-glimmer]) on hover/focus without any continuous RAF loop.
import { useEffect, useRef, type FocusEvent, type PointerEvent } from "react";

export const KILN_EASE = "cubic-bezier(.2, .78, .2, 1)";

const media = typeof window !== "undefined" && typeof window.matchMedia === "function"
  ? window.matchMedia("(prefers-reduced-motion: reduce)")
  : null;

const running = new Set<Animation>();

export function prefersReducedMotion(): boolean {
  return !!media?.matches;
}

/** A client game is starting or running: the shell's root carries data-game-active (shell/gameActive.ts, KR-PQ84), and
 *  no decorative motion starts behind the game. Read from the DOM so portalled dialogs are covered too. */
function gameActive(): boolean {
  return typeof document !== "undefined" && !!document.querySelector("[data-game-active]");
}

/** No new motion now: reduced motion, or a client game starting/running. */
export function motionOff(): boolean {
  return prefersReducedMotion() || gameActive();
}

function track(anim: Animation): Animation {
  running.add(anim);
  const done = () => running.delete(anim);
  anim.addEventListener("finish", done, { once: true });
  anim.addEventListener("cancel", done, { once: true });
  return anim;
}

media?.addEventListener?.("change", () => {
  if (!media.matches) return;
  for (const a of running) a.cancel();
  running.clear();
});

/** Cancels every running entrance and ember glimmer at once and drops the glimmers' flecks (a client game starting:
 *  shell/gameActive.ts, KR-PQ84). */
export function stopMotion(): void {
  for (const a of running) a.cancel();
  running.clear();
  if (typeof document !== "undefined") document.querySelectorAll(".k-glimmer").forEach((g) => g.remove());
}

export function animateIn(el: Element | null | undefined, from: Keyframe, duration: number, delay = 0): Animation | null {
  if (!el || motionOff() || typeof el.animate !== "function") return null;
  return track(el.animate([from, { opacity: 1, transform: "none" }], { duration, delay, fill: "backwards", easing: KILN_EASE }));
}

/** Spawns 6 lightweight ember flecks over `el` on hover/keyboard focus; self-removes after 425ms. */
export function sparkGlimmer(el: HTMLElement | null | undefined): void {
  if (!el || motionOff() || typeof Element.prototype.animate !== "function") return;
  // Skip on software/flat renderers where small box-shadows trigger CPU repaints.
  const app = el.closest<HTMLElement>("[data-render]");
  if (app?.dataset.render === "software" || app?.dataset.render === "flat") return;
  const host = document.createElement("i");
  host.className = "k-glimmer";
  host.setAttribute("aria-hidden", "true");
  el.append(host);
  for (let i = 0; i < 6; i++) {
    const fleck = document.createElement("i");
    host.append(fleck);
    track(fleck.animate(
      [
        { opacity: 0, transform: "translate(0, 0)" },
        { opacity: 1, offset: 0.28 },
        { opacity: 0, transform: `translate(${(i - 2.7) * 10}px, ${-24 - (i % 3) * 13}px) scale(.45)` },
      ],
      { duration: 330, delay: i * 15, easing: KILN_EASE },
    ));
  }
  window.setTimeout(() => host.remove(), 425);
}

/** Event handlers to attach WAAPI ember glimmers to any primary button or featured card. */
export function glimmerProps(enabled = true) {
  if (!enabled) return {};
  return {
    "data-glimmer": "",
    onPointerEnter: (e: PointerEvent<HTMLElement>) => sparkGlimmer(e.currentTarget),
    onFocus: (e: FocusEvent<HTMLElement>) => {
      if (e.currentTarget.matches?.(":focus-visible")) sparkGlimmer(e.currentTarget);
    },
  };
}

/** Smoothly slides/fades a list of elements in a directional tab or route switch. */
export function animateSwitch(
  elements: Iterable<Element>,
  direction: -1 | 0 | 1 = 0,
  opts: { duration?: number; stagger?: number; distance?: number; maxStaggerIndex?: number } = {},
): void {
  if (motionOff()) return;
  const { duration = 210, stagger = 20, distance = 22, maxStaggerIndex = 10 } = opts;
  const transform = direction === 0 ? "translateY(10px)" : `translateX(${direction * distance}px)`;
  let idx = 0;
  for (const el of elements) {
    if (typeof el.getAnimations === "function") el.getAnimations().forEach((a) => a.cancel());
    animateIn(el, { opacity: 0, transform }, duration, Math.min(idx++, maxStaggerIndex) * stagger);
  }
}

/** Staggered entrance for direct children when a view mounts (only active in new look). */
export function useRevealGroup<T extends HTMLElement>(key: unknown, enabled = true, opts?: { y?: number; duration?: number; stagger?: number }) {
  const ref = useRef<T>(null);
  useEffect(() => {
    const el = ref.current;
    if (!enabled || !el || motionOff()) return;
    const kids = Array.from(el.children);
    const y = opts?.y ?? 12;
    const duration = opts?.duration ?? 230;
    const stagger = opts?.stagger ?? 24;
    kids.forEach((child, i) => {
      animateIn(child, { opacity: 0, transform: `translateY(${y}px)` }, duration, Math.min(i, 10) * stagger);
    });
  }, [key, enabled, opts?.y, opts?.duration, opts?.stagger]);
  return ref;
}
