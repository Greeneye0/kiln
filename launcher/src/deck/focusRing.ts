// The Deck's traveling focus ring (33.12 Round 3, brief §3.4). Hearth Dusk only: one `.deck-focus-ring` element follows
// `document.activeElement` and glides from the last control to the next with a FLIP `translate3d` + `scale` (140 ms,
// compositor-only). There is no rAF loop: the ring is placed on `focusin`, and placed again only when something it can
// see changes (a scroll that moves the control, a window resize, the control's own size, a DOM change around it).
// - a new screen (route change), a dialog that rises, or a control whose screen is still sliding in: the ring hides and
//   appears at the control once it stands still (never one cross-screen jump);
// - a control scrolled out of its list or with no size: no ring;
// - reduced motion, a client game starting/running, the window in the background: the ring jumps (no travel);
// - software/flat renderers: no ring element at all, the plain CSS outline instead (DeckApp decides; `ringMode`).
// The pure parts (the FLIP numbers, the clip, the guards) are exported for unit/deck-motion.test.ts.

/** A rectangle in viewport pixels. */
export interface Box { left: number; top: number; width: number; height: number }

/** Gap between a control and its ring, px (the old outline-offset). */
export const RING_GAP = 3;
/** The ring's travel. */
export const RING_MS = 140;
export const RING_EASE = "cubic-bezier(.22, 1, .36, 1)";

/** The motion envelope's inputs (brief Appendix A), read from the Deck root and the page. */
export interface DeckMotionEnv {
  /** prefers-reduced-motion: reduce. */
  reduced: boolean;
  /** `.deck[data-render]`: "software" / "flat" draw without the GPU. */
  render: string | null;
  /** `.deck[data-game-active]`: a client game is starting or running (KR-PQ84). */
  gameActive: boolean;
  /** `.deck[data-window-blurred]` or the page hidden: nobody is looking. */
  blurred: boolean;
}

/** The kinds of Deck motion and what each may do.
 * - travel: the focus ring gliding; slide: the LB/RB tab pill and the screen's slide (both decorative, finite);
 * - press: A/X/Y's scale(.97) and the disabled shake (finite feedback ≤240 ms: allowed while a game runs, the shake on
 *   a profile that cannot be switched mid-game is the point; never with reduced motion);
 * - flash: the hint glyph's opacity cue (opacity only: kept with reduced motion). */
export type DeckMotionKind = "travel" | "slide" | "press" | "flash";

export const softRender = (render: string | null | undefined) => render === "software" || render === "flat";

/** Whether Deck motion of this kind may run now. */
export function deckMotionAllowed(env: DeckMotionEnv, kind: DeckMotionKind): boolean {
  if (softRender(env.render) || env.blurred) return false;
  switch (kind) {
    case "travel":
    case "slide": return !env.reduced && !env.gameActive;
    case "press": return !env.reduced;
    case "flash": return true;
  }
}

/** The envelope as it stands for the Deck root `root` (or the page's first `.deck`). */
export function deckMotionEnv(root?: Element | null): DeckMotionEnv {
  const doc = typeof document !== "undefined" ? document : null;
  const deck = root ?? doc?.querySelector(".deck") ?? null;
  const reduced = typeof matchMedia === "function" && matchMedia("(prefers-reduced-motion: reduce)").matches;
  return {
    reduced,
    render: deck?.getAttribute("data-render") ?? null,
    gameActive: !!deck?.hasAttribute("data-game-active"),
    blurred: !!deck?.hasAttribute("data-window-blurred") || !!doc?.hidden,
  };
}

/** The floating ring or the plain CSS outline: the ring is Hearth Dusk's, and never drawn without the GPU. */
export function ringMode(newLook: boolean, render: string | null | undefined): "ring" | "outline" {
  return newLook && !softRender(render) ? "ring" : "outline";
}

/** What the focus keeper (DeckApp useKeepFocus) observes: nodes coming and going only. Text changing in place (the
 *  running game's ElapsedClock, once a second) is `characterData` and stays out: it never schedules focus work. */
export const KEEP_FOCUS_OBSERVE: MutationObserverInit = Object.freeze({ childList: true, subtree: true });

/** `r` grown by `gap` on every side. */
export function ringBox(r: Box, gap = RING_GAP): Box {
  return { left: r.left - gap, top: r.top - gap, width: r.width + gap * 2, height: r.height + gap * 2 };
}

/** `r` cut to every clip in `clips` (scrolling/clipping ancestors); null when nothing of it is left (scrolled out). */
export function clipBox(r: Box, clips: readonly Box[]): Box | null {
  let l = r.left, t = r.top, rr = r.left + r.width, b = r.top + r.height;
  for (const c of clips) {
    l = Math.max(l, c.left); t = Math.max(t, c.top);
    rr = Math.min(rr, c.left + c.width); b = Math.min(b, c.top + c.height);
  }
  return rr - l >= 1 && b - t >= 1 ? { left: l, top: t, width: rr - l, height: b - t } : null;
}

export function sameBox(a: Box | null, b: Box | null, eps = 0.5): boolean {
  if (!a || !b) return a === b;
  return Math.abs(a.left - b.left) < eps && Math.abs(a.top - b.top) < eps
    && Math.abs(a.width - b.width) < eps && Math.abs(a.height - b.height) < eps;
}

/** The ring standing at `b` (its transform-origin is its top-left corner). */
export function ringTransform(b: Box): string {
  return `translate3d(${b.left.toFixed(2)}px, ${b.top.toFixed(2)}px, 0)`;
}

/** FLIP's invert step: the transform that draws a ring laid out at `next` exactly over `prev`. */
export function flipFrom(prev: Box, next: Box): { x: number; y: number; sx: number; sy: number } {
  return {
    x: prev.left,
    y: prev.top,
    sx: next.width > 0 ? prev.width / next.width : 1,
    sy: next.height > 0 ? prev.height / next.height : 1,
  };
}

/** The keyframes of one travel: from `prev` (where the ring is drawn now) to `next` (where it is laid out). */
export function travelKeyframes(prev: Box, next: Box): Keyframe[] {
  const f = flipFrom(prev, next);
  return [
    { transform: `translate3d(${f.x.toFixed(2)}px, ${f.y.toFixed(2)}px, 0) scale(${f.sx.toFixed(6)}, ${f.sy.toFixed(6)})` },
    { transform: ringTransform(next) },
  ];
}

const TRANSFORMING = ["transform", "translate", "scale", "rotate"];

/** Animations still moving `el` on the screen: finite CSS/WAAPI animations of transform/translate on an ancestor (the
 *  screen sliding in, a dialog rising), or a CSS entrance animation on `el` itself (a list row's). The Deck's own
 *  feedback (ids "deck-…": the press, the shake) and transitions on `el` itself do not count. */
export function movingAnimations(el: Element): Animation[] {
  const doc = el.ownerDocument;
  if (!doc || typeof doc.getAnimations !== "function") return [];
  return doc.getAnimations().filter((a) => {
    if (a.playState !== "running") return false;
    if (a.id?.startsWith("deck-")) return false;
    const fx = a.effect as KeyframeEffect | null;
    const target = fx?.target;
    if (!fx || !target || !(target as Node).contains?.(el)) return false;
    if (target === el && !(typeof CSSAnimation !== "undefined" && a instanceof CSSAnimation)) return false;
    const timing = fx.getComputedTiming();
    if (!Number.isFinite(timing.endTime as number)) return false;
    return fx.getKeyframes().some((k) => TRANSFORMING.some((p) => p in k));
  });
}

const rectOf = (r: DOMRect): Box => ({ left: r.left, top: r.top, width: r.width, height: r.height });

/** What of `el` can be seen: its rect cut by every ancestor that clips (up to `root`); null if none. */
export function visibleBox(el: Element, root: Element): Box | null {
  const r = el.getBoundingClientRect();
  if (r.width < 1 || r.height < 1) return null;
  const clips: Box[] = [];
  for (let p = el.parentElement; p; p = p.parentElement) {
    const st = getComputedStyle(p);
    if (st.overflowX !== "visible" || st.overflowY !== "visible") clips.push(rectOf(p.getBoundingClientRect()));
    if (p === root) break;
  }
  return clipBox(rectOf(r), clips);
}

/** The control the ring belongs on: the focused element inside the Deck, never the root, the body, or the tab and hint
 *  bars' buttons (data-deck-skip: the pad never focuses them; a tap on one would). */
export function ringTarget(root: Element): HTMLElement | null {
  const a = root.ownerDocument.activeElement;
  if (!(a instanceof HTMLElement) || a === root || a === root.ownerDocument.body || !root.contains(a)) return null;
  if (a.closest("[data-deck-skip], [inert]") || a.classList.contains("deck-focus-ring")) return null;
  return a;
}

export interface FocusRing {
  /** The route changed: the next placement appears in place (no travel from the last screen). */
  routeChanged(): void;
  /** Place the ring now (tests, a caller that knows the layout changed). */
  update(): void;
  dispose(): void;
}

/** Drives `ring` (a child of the Deck root `root`) until dispose(). */
export function createFocusRing(root: HTMLElement, ring: HTMLElement): FocusRing {
  const doc = root.ownerDocument;
  const win = doc.defaultView ?? window;
  let cur: HTMLElement | null = null;
  let box: Box | null = null;
  let shown = false;
  let snapNext = true;
  let anim: Animation | null = null;
  let waiting = 0;
  let waitFor: Element | null = null;
  let queued = false;
  let alive = true;
  const ro = typeof ResizeObserver === "function" ? new ResizeObserver(() => place("follow")) : null;

  const hide = () => {
    anim?.cancel();
    anim = null;
    if (shown) ring.setAttribute("data-hidden", "");
    shown = false;
  };
  const show = () => {
    if (!shown) ring.removeAttribute("data-hidden");
    shown = true;
  };
  const track = (el: HTMLElement | null) => {
    if (el === cur) return;
    if (cur) ro?.unobserve(cur);
    cur = el;
    if (el) ro?.observe(el);
  };

  /** focus: a new control (travel when allowed); follow: the same control moved or resized. */
  function place(why: "focus" | "follow" | "snap") {
    if (!alive) return;
    const el = ringTarget(root);
    if (!el) { track(null); hide(); return; }
    // a control still moving into place (the screen sliding in, a dialog rising): no ring until it stands still
    if (waiting && waitFor === el) return;
    const moving = movingAnimations(el);
    if (moving.length) {
      const token = ++waiting;
      waitFor = el;
      track(el);
      hide();
      snapNext = true;
      void Promise.all(moving.map((a) => a.finished.catch(() => undefined))).then(() => {
        if (token !== waiting) return;
        waiting = 0;
        waitFor = null;
        place("snap");
      });
      return;
    }
    waiting = 0;
    waitFor = null;
    const prevEl = cur;
    track(el);
    const vis = visibleBox(el, root);
    if (!vis) { hide(); return; }
    const next = ringBox(vis);
    if (shown && sameBox(box, next) && prevEl === el) return;
    const env = deckMotionEnv(root);
    const travel = why === "focus" && shown && !snapNext && !!prevEl?.isConnected && prevEl !== el
      && deckMotionAllowed(env, "travel");
    // where the ring is drawn this instant (mid-travel included): the next travel starts there
    const from = travel ? ring.getBoundingClientRect() : null;
    anim?.cancel();
    anim = null;
    box = next;
    snapNext = false;
    const radius = getComputedStyle(el).borderTopLeftRadius || "0px";
    ring.style.width = `${next.width.toFixed(2)}px`;
    ring.style.height = `${next.height.toFixed(2)}px`;
    ring.style.borderRadius = `calc(${radius} + ${RING_GAP}px)`;
    ring.style.transform = ringTransform(next);
    show();
    if (travel && from && from.width >= 1 && from.height >= 1 && typeof ring.animate === "function") {
      const a = ring.animate(travelKeyframes(rectOf(from), next), { duration: RING_MS, easing: RING_EASE, id: "deck-ring" });
      anim = a;
      const done = () => { if (anim === a) anim = null; };
      a.addEventListener("finish", done);
      a.addEventListener("cancel", done);
    }
  }

  // focus changes after the handler that moved it has finished (focus.ts focusEl scrolls the control into view right
  // after focusing it): measured once, after the scroll
  const queue = () => {
    if (queued) return;
    queued = true;
    queueMicrotask(() => { queued = false; place("focus"); });
  };
  const onFocusOut = () => setTimeout(() => { if (!ringTarget(root)) { track(null); hide(); } }, 0);
  const onScroll = (e: Event) => {
    const t = e.target;
    // hidden included: a control scrolled out and back into its list gets its ring back
    if (!cur) return;
    if (t === doc || t === win || (t instanceof Node && t.contains(cur))) place("follow");
  };
  // after every resize listener (DeckApp useScale sets the root font in its own)
  const onResize = () => setTimeout(() => place("follow"), 0);
  // nodes coming and going around the control (a line above it appearing) can move it; text changing in place cannot
  const mo = typeof MutationObserver === "function" ? new MutationObserver(() => { if (cur && !queued) place("follow"); }) : null;

  ring.setAttribute("data-hidden", "");
  doc.addEventListener("focusin", queue, true);
  doc.addEventListener("focusout", onFocusOut, true);
  doc.addEventListener("scroll", onScroll, { capture: true, passive: true });
  win.addEventListener("resize", onResize);
  mo?.observe(root, KEEP_FOCUS_OBSERVE);
  queue();

  return {
    routeChanged() { snapNext = true; },
    update() { place("follow"); },
    dispose() {
      alive = false;
      anim?.cancel();
      ro?.disconnect();
      mo?.disconnect();
      doc.removeEventListener("focusin", queue, true);
      doc.removeEventListener("focusout", onFocusOut, true);
      doc.removeEventListener("scroll", onScroll, { capture: true } as EventListenerOptions);
      win.removeEventListener("resize", onResize);
    },
  };
}
