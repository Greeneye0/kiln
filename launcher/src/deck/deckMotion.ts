// Deck motion beyond the focus ring (33.12 Round 3, brief §3.4; the ring: focusRing.ts). Hearth Dusk's Deck only:
// - the LB/RB capsule: one pill slides behind the current tab (deck.css .deck-tab-pill, 260 ms spring-soft) and the
//   screen slides in from the side of the shoulder pressed (±24 px + opacity, 200 ms);
// - the Deck hearth: Home's KilnArch at the game's heat, warmer while Play has the focus, with a compositor-only glow
//   layer whose pose per heat is HEARTH_POSE;
// - A / X / Y: the pressed control sinks to scale(.97) in 90 ms and comes back on release, the hint glyph flashes
//   (opacity .6 → 1, 120 ms); a disabled action shakes twice by 3 px and its glyph dims.
// Every one of them is finite and goes through focusRing.ts deckMotionAllowed (reduced motion, software/flat drawing,
// the window in the background, a client game starting or running for the decorative ones).
import type { Heat } from "../shell/Stage";
import { deckMotionAllowed, deckMotionEnv, RING_EASE } from "./focusRing";

// ---------------------------------------------------------------- LB / RB

export const PILL_MS = 260;
export const PILL_EASE = "cubic-bezier(.25, 1.18, .4, 1)";
export const SLIDE_MS = 200;
export const SLIDE_PX = 24;

export type Slide = "next" | "prev";

/** Which way the screen slides in going from tab `from` to tab `to`: "next" (R1, a tab to the right: it comes in from
 *  the right), "prev" (L1), or null (the same tab, or no tab shown before: it just appears). */
export function tabSlide(from: number, to: number): Slide | null {
  if (from < 0 || to < 0 || from === to) return null;
  return to > from ? "next" : "prev";
}

/** Where a screen slid by `slide` starts. */
export const slideFrom = (slide: Slide) => `translateX(${slide === "next" ? SLIDE_PX : -SLIDE_PX}px)`;

/** The pill's place in the tab strip (`nav`: the strip's left edge, border and scroll; `tab`: the current tab's box), and
 *  the diamond's centre under it. */
export function pillPlace(nav: { left: number; clientLeft: number; scrollLeft: number }, tab: { left: number; width: number }) {
  const x = tab.left - nav.left - nav.clientLeft + nav.scrollLeft;
  return { x, w: tab.width, dx: x + tab.width / 2 };
}

/** A shoulder press to remember until its screen shows: the screen slides only when it is the one the press asked for. */
export interface SlideAsk { from: string; to: string; slide: Slide; shown?: boolean }

/** The slide the screen at `path` gets, and the ask as it stands after this render (null: forgotten). A press's slide
 *  lasts while its screen is up; anything else (B, the Start menu, a link) gets none and forgets it. */
export function slideFor(ask: SlideAsk | null, path: string): { slide: Slide | null; ask: SlideAsk | null } {
  if (!ask) return { slide: null, ask: null };
  if (ask.to === path) return { slide: ask.slide, ask: { ...ask, shown: true } };
  if (ask.shown || ask.from !== path) return { slide: null, ask: null };
  return { slide: null, ask };
}

// ---------------------------------------------------------------- the Deck hearth

/** The Deck hearth's heats: the game's, plus "hover" (idle, Play focused and ready). */
export type DeckHeat = Heat | "hover";

/** The hearth's heat: Home's own (Home.tsx), warmed to "hover" while Play has the focus and would start the game. */
export function hearthHeat(base: Heat, playFocused: boolean, playReady: boolean): DeckHeat {
  return base === "idle" && playFocused && playReady ? "hover" : base;
}

/** KilnArch's own heat for a Deck heat (its type has no "hover": the warmth is the glow layer's and a class). */
export const archHeat = (h: DeckHeat): Heat => (h === "hover" ? "idle" : h);

/** The glow layer's pose per heat (brief §3.1's table). Transitions between poses are 420 ms; idle breathes around its
 *  pose; a running game holds "embers" still. */
export const HEARTH_POSE: Readonly<Record<DeckHeat, { opacity: number; scale: number }>> = Object.freeze({
  unlit: { opacity: 0, scale: .92 },
  low: { opacity: .45, scale: .97 },
  idle: { opacity: .78, scale: 1 },
  hover: { opacity: .92, scale: 1.04 },
  flare: { opacity: .6, scale: 1 },
  embers: { opacity: .32, scale: .96 },
});

export const IGNITE_MS = 420;

/** Play pressed: one bellows breath on the glow (420 ms, finite), started in the click before the start holds the
 *  game's fire (shell/gameActive.ts) and ending at the starting pose. */
export function igniteHearth(glow: Element | null | undefined): Animation | null {
  if (!glow || typeof (glow as HTMLElement).animate !== "function") return null;
  if (!deckMotionAllowed(deckMotionEnv(glow.closest(".deck")), "slide")) return null;
  return (glow as HTMLElement).animate([
    { opacity: HEARTH_POSE.idle.opacity, transform: "scale(1)" },
    { opacity: 1, transform: "scale(1.12)", offset: .4 },
    { opacity: HEARTH_POSE.flare.opacity, transform: "scale(1)" },
  ], { duration: IGNITE_MS, easing: RING_EASE, id: "deck-ignite" });
}

// ---------------------------------------------------------------- A / X / Y

export const PRESS_MS = 90;
export const PRESS_SCALE = .97;
export const FLASH_MS = 120;
export const SHAKE_MS = 240;
export const SHAKE_PX = 3;

/** The buttons with press feedback. */
export const PRESS_BUTTONS = ["a", "x", "y"] as const;
export const pressButton = (b: string): b is typeof PRESS_BUTTONS[number] => (PRESS_BUTTONS as readonly string[]).includes(b);

/** The shake's offsets: two full cycles of ±SHAKE_PX, back to rest. */
export const SHAKE_STEPS: readonly number[] = Object.freeze([0, -SHAKE_PX, SHAKE_PX, -SHAKE_PX, SHAKE_PX, 0]);

/** A control that would not act on A: disabled, or parked (aria-disabled: Play while the game starts). */
export function inactive(el: Element): boolean {
  return (el as HTMLButtonElement).disabled === true || el.getAttribute("aria-disabled") === "true";
}

/** The element's own transform, so the feedback adds to it instead of replacing it. The Deck's own feedback still
 *  running on it (a press coming back up, a shake) ends first: it is not part of the element's transform. */
const baseTransform = (el: Element) => {
  for (const a of el.getAnimations?.() ?? []) if (a.id === "deck-press" || a.id === "deck-shake") a.cancel();
  const t = getComputedStyle(el).transform;
  return t && t !== "none" ? t + " " : "";
};

const envFor = (el: Element) => deckMotionEnv(el.closest(".deck"));

/** A press that is held: the control sinks; `release` brings it back (A held on a hold button stays down). */
export interface Held { el: HTMLElement; release: () => void }

export function pressDown(el: HTMLElement | null | undefined): Held | null {
  if (!el || typeof el.animate !== "function" || !deckMotionAllowed(envFor(el), "press")) return null;
  const base = baseTransform(el);
  const up = base ? base.trim() : "none";
  const down = `${base}scale(${PRESS_SCALE})`;
  const hold = el.animate([{ transform: up }, { transform: down }], { duration: PRESS_MS, easing: RING_EASE, fill: "forwards", id: "deck-press" });
  let done = false;
  const release = () => {
    if (done) return;
    done = true;
    hold.cancel();
    if (el.isConnected && deckMotionAllowed(envFor(el), "press")) {
      el.animate([{ transform: down }, { transform: up }], { duration: PRESS_MS, easing: RING_EASE, id: "deck-press" });
    }
  };
  // never left down: a release the page did not see (the window lost the focus mid-press)
  setTimeout(release, 2500);
  return { el, release };
}

/** The hint bar's glyph for `button` under the Deck root `root`. */
export function hintGlyph(root: ParentNode | null | undefined, button: string): HTMLElement | SVGElement | null {
  return root?.querySelector<HTMLElement | SVGElement>(`.deck-hints [data-hint="${button}"] .deck-glyph`) ?? null;
}

/** The glyph of the button pressed flashes back to full (opacity .6 → 1). */
export function flashGlyph(root: ParentNode | null | undefined, button: string): Animation | null {
  const g = hintGlyph(root, button);
  if (!g || typeof g.animate !== "function" || !deckMotionAllowed(envFor(g), "flash")) return null;
  return g.animate([{ opacity: .6 }, { opacity: 1 }], { duration: FLASH_MS, easing: "ease-out", id: "deck-glyph" });
}

/** A disabled action: the control shakes twice by 3 px (not with reduced motion) and the glyph dims for a moment. */
export function refuse(el: HTMLElement | null | undefined, root: ParentNode | null | undefined, button: string): void {
  const g = hintGlyph(root, button);
  const genv = g ? envFor(g) : null;
  if (g && genv && typeof g.animate === "function" && deckMotionAllowed(genv, "flash")) {
    // reduced motion keeps the cue (opacity only) at its shortest
    g.animate([{ opacity: 1 }, { opacity: .3, offset: .35 }, { opacity: 1 }],
      { duration: genv.reduced ? FLASH_MS : FLASH_MS * 1.5, easing: "ease-out", id: "deck-glyph" });
  }
  if (!el || typeof el.animate !== "function" || !deckMotionAllowed(envFor(el), "press")) return;
  const base = baseTransform(el);
  el.animate(SHAKE_STEPS.map((x) => ({ transform: x ? `${base}translateX(${x}px)` : (base.trim() || "none") })),
    { duration: SHAKE_MS, easing: "ease-in-out", id: "deck-shake" });
}
