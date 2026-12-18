// Lightweight WAAPI motion system modeled on frostdev.io/kiln (kiln-motion.js):
// zero-idle animations, GPU-composited transforms/opacity, strict prefers-reduced-motion compliance,
// and short-lived ember glimmers ([data-glimmer]) on hover/focus without any continuous RAF loop.
// (33.12 R3) One gate for all of it: motionAllowed() (Appendix A of the refresh plan). Every WAAPI call below asks it; the
// CSS side has the same list as one kill-switch block in theme/newLook-motion.css.
import { Component, useEffect, useLayoutEffect, useRef, type CSSProperties, type FocusEvent, type PointerEvent, type ReactNode, type RefObject } from "react";

export const KILN_EASE = "cubic-bezier(.2, .78, .2, 1)";
/** The refresh's curves (the same as newLook-motion.css's tokens), for WAAPI. */
export const EASE_OUT = "cubic-bezier(.22, 1, .36, 1)";
export const EASE_IN = "cubic-bezier(.55, 0, .78, .3)";
export const EASE_SPRING = "cubic-bezier(.22, 1.36, .36, 1)";

/** A 12-point spring (~6% overshoot) for engines that know CSS `linear()`; the cubic stays the fallback. */
export const LINEAR_SPRING = "linear(0, .218 5%, .6 12%, .875 20%, 1.03 30%, 1.06 38%, 1.045 48%, 1.018 60%, 1.002 72%, .997 84%, 1)";

/** What stops decorative motion, on an element or any ancestor (the shell's root carries them: shell/AppShell.tsx,
 *  deck/DeckApp.tsx): a client game starting or running (KR-PQ84), the window in the background, drawing without the GPU. */
export const MOTION_STOPS = '[data-game-active], [data-window-blurred], [data-render="software"], [data-render="flat"]';

const media = typeof window !== "undefined" && typeof window.matchMedia === "function"
  ? window.matchMedia("(prefers-reduced-motion: reduce)")
  : null;

const running = new Set<Animation>();

export function prefersReducedMotion(): boolean {
  if (media) return media.matches;
  // no window at load (a unit test's own stand-in may come later): ask whatever matchMedia there is now
  const mm = (globalThis as { matchMedia?: (q: string) => { matches: boolean } | null }).matchMedia;
  return typeof mm === "function" && !!mm("(prefers-reduced-motion: reduce)")?.matches;
}

/** The single source of truth for "may this move now?". False under prefers-reduced-motion, on (or inside) an element
 *  with data-render software/flat, data-game-active or data-window-blurred, while the page is hidden, or while the
 *  window has no focus. Without `el`, the shell's root decides. Portalled layers (menus, the palette) live outside the
 *  shell's root: a game starting anywhere in the document stops them too. */
export function motionAllowed(el?: Element | null): boolean {
  if (typeof document === "undefined") return false;
  if (prefersReducedMotion()) return false;
  if (document.hidden) return false;
  if (typeof document.hasFocus === "function" && !document.hasFocus()) return false;
  if (el?.closest?.(MOTION_STOPS)) return false;
  if (document.querySelector(":is(.k-app, .deck):is(" + MOTION_STOPS + ")")) return false;
  return true;
}

/** No new motion now (kept for callers from before motionAllowed). */
export function motionOff(): boolean {
  return !motionAllowed();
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
 *  shell/gameActive.ts, KR-PQ84). The hearth's one-shot ignition is not in this set: it is finite (420 ms) and ends
 *  static, so it may finish behind the game start it announces. */
export function stopMotion(): void {
  for (const a of running) a.cancel();
  running.clear();
  if (typeof document !== "undefined") document.querySelectorAll(".k-glimmer, .k-ghost").forEach((g) => g.remove());
}

/** (33.12 R3) Marks the root when this engine knows CSS `linear()`, so newLook-motion.css can swap --k-spring for the
 *  12-point spring. Once, at load. */
export function detectLinearEasing(doc: Document | undefined = typeof document !== "undefined" ? document : undefined): boolean {
  const ok = typeof CSS !== "undefined" && typeof CSS.supports === "function" && CSS.supports("animation-timing-function", "linear(0, 1)");
  if (ok && doc) doc.documentElement.dataset.spring = "linear";
  return ok;
}
detectLinearEasing();

export function animateIn(el: Element | null | undefined, from: Keyframe, duration: number, delay = 0): Animation | null {
  if (!el || typeof el.animate !== "function" || !motionAllowed(el)) return null;
  return track(el.animate([from, { opacity: 1, transform: "none" }], { duration, delay, fill: "backwards", easing: KILN_EASE }));
}

/** A WAAPI animation that went through the gate (and is cancelled with the rest when a game starts). */
export function animateGated(el: Element | null | undefined, keyframes: Keyframe[], options: KeyframeAnimationOptions): Animation | null {
  if (!el || typeof el.animate !== "function" || !motionAllowed(el)) return null;
  return track(el.animate(keyframes, options));
}

/** Spawns `count` (6) lightweight ember flecks over `el` on hover/keyboard focus; self-removes after 425ms. */
export function sparkGlimmer(el: HTMLElement | null | undefined, opts: { count?: number } = {}): void {
  if (!el || typeof Element.prototype.animate !== "function" || !motionAllowed(el)) return;
  const count = Math.max(1, Math.min(6, opts.count ?? 6));
  const host = document.createElement("i");
  host.className = "k-glimmer";
  host.setAttribute("aria-hidden", "true");
  el.append(host);
  for (let i = 0; i < count; i++) {
    const fleck = document.createElement("i");
    host.append(fleck);
    // fewer flecks: spread them over the same fan (two flecks rise left and right of the middle)
    const lane = count === 6 ? i : (i + .5) * (6 / count) - .5;
    track(fleck.animate(
      [
        { opacity: 0, transform: "translate(0, 0)" },
        { opacity: 1, offset: 0.28 },
        { opacity: 0, transform: `translate(${(lane - 2.7) * 10}px, ${-24 - (i % 3) * 13}px) scale(.45)` },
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
  if (!motionAllowed()) return;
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
    if (!enabled || !el || !motionAllowed(el)) return;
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

/** Hearth Dusk is on (the root's data-look). */
function hearthDusk(): boolean {
  return typeof document !== "undefined" && document.documentElement.dataset.look === "new";
}

/** (33.12 R3 §3.2) A mod's switch was flipped (a click, or Space/Enter, which click a button too): on, the medallion
 *  ignites (a micro-bounce, an ember ring, two flecks); off, it quenches (a small steam wisp). CSS draws both
 *  (newLook-motion.css `.k-mod-switch[data-fx]`); this marks the switch for one run and clears the mark after. Hearth
 *  Dusk only, and only where motion is allowed. */
export function switchFx(el: HTMLElement | null | undefined, on: boolean): void {
  if (!el || !hearthDusk() || !motionAllowed(el)) return;
  const fx = on ? "ignite" : "quench";
  // a second flip before the first ends: start over (the attribute's old animations end with it)
  if (el.dataset.fx) {
    delete el.dataset.fx;
    void el.offsetWidth;
  }
  el.dataset.fx = fx;
  const clear = () => { if (el.dataset.fx === fx) delete el.dataset.fx; };
  window.setTimeout(clear, on ? 460 : 340);
  if (on) sparkGlimmer(el, { count: 2 });
}

const GHOST_SCRUB = "[id], [data-testid], [role], [aria-modal], [aria-live], [tabindex], [autofocus]";

/** (33.12 R3) A popover's exit: a still copy of the element that just went (aria-hidden, inert, no ids or roles, no pointer
 *  events) plays its `[data-leaving]` animation (newLook-motion.css) where the original was, then removes itself on
 *  `animationend` or after `ms` + 40. The real element is gone at once, so focus, inertness and the keyboard are never
 *  held up by an exit. Nothing is copied where motion is not allowed. */
export function exitGhost(el: Element | null | undefined, parent: Node | null | undefined, next: Node | null | undefined, ms = 110): HTMLElement | null {
  if (!el || !parent || !(parent instanceof Element || parent instanceof DocumentFragment) || !motionAllowed(parent instanceof Element ? parent : null)) return null;
  if (!hearthDusk()) return null;
  const ghost = el.cloneNode(true) as HTMLElement;
  ghost.querySelectorAll(GHOST_SCRUB).forEach((n) => {
    for (const a of ["id", "data-testid", "role", "aria-modal", "aria-live", "tabindex", "autofocus"]) n.removeAttribute(a);
  });
  for (const a of ["id", "data-testid", "role", "aria-modal", "aria-live", "aria-label", "aria-labelledby"]) ghost.removeAttribute(a);
  ghost.setAttribute("aria-hidden", "true");
  ghost.inert = true;
  ghost.classList.add("k-ghost");
  ghost.dataset.leaving = "";
  parent.insertBefore(ghost, next && next.parentNode === parent ? next : null);
  let gone = false;
  const remove = () => { if (gone) return; gone = true; ghost.remove(); };
  ghost.addEventListener("animationend", (e) => { if (e.target === ghost) remove(); });
  window.setTimeout(remove, ms + 40);
  return ghost;
}

/** Keeps where the element of a popover is while it is open, and leaves its exit ghost (exitGhost) the moment `open`
 *  turns false: inserted before the next paint, so the popover never blinks out. */
export function useExitGhost(ref: RefObject<HTMLElement | null>, open: boolean, ms = 110): void {
  const last = useRef<{ el: HTMLElement; parent: Node | null; next: Node | null } | null>(null);
  useLayoutEffect(() => {
    const el = ref.current;
    if (open && el) last.current = { el, parent: el.parentNode, next: el.nextSibling };
  });
  useLayoutEffect(() => {
    if (open) return;
    const l = last.current;
    last.current = null;
    if (l) exitGhost(l.el, l.parent, l.next, ms);
  }, [open, ms]);
}

/** The items of a popover enter one after another (14 ms apart, the first 8 only): their index as `--i` for the CSS
 *  (`.k-pop-item`). */
export function staggerStyle(i: number): CSSProperties {
  return { "--i": Math.min(i, 7) } as CSSProperties;
}

interface SwapFadeProps {
  /** What is shown: a change crossfades the old view out over the new one. */
  swapKey: string;
  /** The element that shows it. */
  target: RefObject<HTMLElement | null>;
  outMs?: number;
  inMs?: number;
  children?: ReactNode;
}

/** (33.12 R3 §3.2) Crossfades an element's content when `swapKey` changes (the Mods inspector switching mods): the old
 *  view, copied just before React changes it (getSnapshotBeforeUpdate), fades out over 140 ms on top while the new one
 *  rises 6 px into place over 180 ms. The copy is a still, inert, aria-hidden ghost (exitGhost's rules); nothing is copied
 *  where motion is not allowed. */
export class SwapFade extends Component<SwapFadeProps> {
  getSnapshotBeforeUpdate(prev: SwapFadeProps): { ghost: HTMLElement; el: HTMLElement; top: number } | null {
    if (prev.swapKey === this.props.swapKey) return null;
    const el = this.props.target.current;
    if (!el || !el.isConnected || !hearthDusk() || !motionAllowed(el)) return null;
    return { ghost: el.cloneNode(true) as HTMLElement, el, top: el.scrollTop };
  }

  componentDidUpdate(_p: SwapFadeProps, _s: unknown, snap: { ghost: HTMLElement; el: HTMLElement; top: number } | null): void {
    if (!snap) return;
    const { ghost, el, top } = snap;
    const host = el.offsetParent;
    if (!(host instanceof HTMLElement) || typeof el.animate !== "function") return;
    const outMs = this.props.outMs ?? 140;
    const inMs = this.props.inMs ?? 180;
    ghost.querySelectorAll(GHOST_SCRUB).forEach((n) => {
      for (const a of ["id", "data-testid", "role", "aria-modal", "aria-live", "tabindex", "autofocus"]) n.removeAttribute(a);
    });
    for (const a of ["id", "data-testid", "role", "aria-label", "aria-labelledby"]) ghost.removeAttribute(a);
    ghost.setAttribute("aria-hidden", "true");
    ghost.inert = true;
    ghost.classList.add("k-ghost", "k-swap-ghost");
    Object.assign(ghost.style, {
      position: "absolute", top: `${el.offsetTop}px`, left: `${el.offsetLeft}px`, width: `${el.offsetWidth}px`,
      height: `${el.offsetHeight}px`, margin: "0", pointerEvents: "none", zIndex: "3", animation: "none",
    });
    host.append(ghost);
    ghost.scrollTop = top;
    const out = track(ghost.animate([{ opacity: 1 }, { opacity: 0 }], { duration: outMs, easing: EASE_IN, fill: "forwards" }));
    const gone = () => ghost.remove();
    out.addEventListener("finish", gone, { once: true });
    out.addEventListener("cancel", gone, { once: true });
    const kids = Array.from(el.children).slice(0, 12);
    kids.forEach((k) => track(k.animate([{ opacity: 0, transform: "translateY(6px)" }, { opacity: 1, transform: "none" }],
      { duration: inMs, delay: 40, easing: EASE_OUT, fill: "backwards" })));
  }

  render(): ReactNode {
    return this.props.children ?? null;
  }
}
