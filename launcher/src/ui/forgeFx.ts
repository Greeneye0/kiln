// (33.12 Round 4) The forge eggs' one particle helper (shell/forgeEggs.ts): spark puffs, the anvil-spark shower, steam
// wisps, the gilded cascade, a spark ring and the streak's glint. Every particle is an <i> from one pool of at most 24
// (FX_POOL_MAX), drawn in one fixed, inert, aria-hidden layer over the window (`.k-forge-fx`, theme/newLook-eggs.css),
// moved by WAAPI on transform and opacity only, through ui/motion.ts's gate (animateGated: nothing where motionAllowed
// says no, and a client game starting cancels them all with stopMotion). A burst cleans itself up when its animations
// end, and at the latest FX_MAX_MS after it started; the layer leaves the document when its last particle goes, so an
// idle window has none of it.
import { EASE_OUT, animateGated, motionAllowed } from "./motion";

/** At most this many particles at once (a burst takes what is left). */
export const FX_POOL_MAX = 24;
/** No particle lives longer (its delay included). */
export const FX_MAX_MS = 1600;

/** How a particle looks: a hot spark, a gold fleck, a blue-white anvil spark, a steam wisp, the streak's glint. */
export type FxKind = "spark" | "gold" | "blue" | "steam" | "glint";

export interface Fleck {
  /** Where it starts, in the window's pixels (its centre). */
  x: number;
  y: number;
  /** How far it travels (px). */
  dx: number;
  dy: number;
  /** An arc: where it is at a third of the way (px from the start); none: a straight line. */
  mid?: { dx: number; dy: number };
  duration: number;
  delay?: number;
  /** Its scale at the start and at the end. */
  scale?: [number, number];
  /** Its size (px): one number for a round particle, [w, h] for the glint. */
  size?: number | [number, number];
  kind?: FxKind;
  /** The opacity it peaks at (1). */
  peak?: number;
}

let layer: HTMLElement | null = null;
const free: HTMLElement[] = [];
let used = 0;
const bursts = new Set<() => void>();

function layerFor(doc: Document): HTMLElement {
  if (layer && layer.isConnected && layer.ownerDocument === doc) return layer;
  const el = doc.createElement("div");
  el.className = "k-forge-fx";
  el.setAttribute("aria-hidden", "true");
  el.inert = true;
  doc.body.append(el);
  layer = el;
  return el;
}

function take(doc: Document): HTMLElement | null {
  if (used >= FX_POOL_MAX) return null;
  used++;
  return free.pop() ?? doc.createElement("i");
}

function give(node: HTMLElement): void {
  node.remove();
  node.removeAttribute("style");
  node.className = "";
  used = Math.max(0, used - 1);
  if (free.length < FX_POOL_MAX) free.push(node);
  if (used === 0 && layer) {
    layer.remove();
    layer = null;
  }
}

/** Particles in use now (tests, and the pool's own bound). */
export function fxInUse(): number {
  return used;
}

/** May particles be drawn now (near `at`)? ui/motion.ts motionAllowed: not under reduced motion, a client game, the
 *  window in the background or drawing without the GPU. */
export function fxAllowed(at?: Element | null): boolean {
  return typeof document !== "undefined" && motionAllowed(at ?? null);
}

/** Draws `flecks` (as many as the pool still has); returns how many it drew (0 where motion is not allowed). */
export function forgeFlecks(flecks: readonly Fleck[], at?: Element | null): number {
  if (typeof document === "undefined" || !flecks.length || !fxAllowed(at)) return 0;
  const doc = document;
  const nodes: { node: HTMLElement; anim: Animation | null }[] = [];
  let longest = 0;
  for (const f of flecks) {
    const node = take(doc);
    if (!node) break;
    const host = layerFor(doc);
    const [w, h] = Array.isArray(f.size) ? f.size : [f.size ?? 5, f.size ?? 5];
    node.className = `k-fx k-fx-${f.kind ?? "spark"}`;
    node.style.left = `${(f.x - w / 2).toFixed(1)}px`;
    node.style.top = `${(f.y - h / 2).toFixed(1)}px`;
    node.style.width = `${w}px`;
    node.style.height = `${h}px`;
    host.append(node);
    const delay = Math.max(0, Math.min(f.delay ?? 0, FX_MAX_MS - 80));
    const duration = Math.max(60, Math.min(f.duration, FX_MAX_MS - delay));
    longest = Math.max(longest, delay + duration);
    const [s0, s1] = f.scale ?? [1, .5];
    const peak = f.peak ?? 1;
    const frames: Keyframe[] = f.mid
      ? [
        { opacity: 0, transform: `translate3d(0, 0, 0) scale(${s0})` },
        { opacity: peak, transform: `translate3d(${f.mid.dx.toFixed(1)}px, ${f.mid.dy.toFixed(1)}px, 0) scale(${((s0 + s1) / 2).toFixed(2)})`, offset: .34 },
        { opacity: 0, transform: `translate3d(${f.dx.toFixed(1)}px, ${f.dy.toFixed(1)}px, 0) scale(${s1})` },
      ]
      : [
        { opacity: 0, transform: `translate3d(0, 0, 0) scale(${s0})` },
        { opacity: peak, offset: .2 },
        { opacity: 0, transform: `translate3d(${f.dx.toFixed(1)}px, ${f.dy.toFixed(1)}px, 0) scale(${s1})` },
      ];
    const anim = animateGated(node, frames, { duration, delay, easing: EASE_OUT, fill: "both" });
    if (!anim) {
      give(node);
      continue;
    }
    nodes.push({ node, anim });
  }
  if (!nodes.length) return 0;
  // each particle goes back to the pool exactly once (its animation's end, its cancel, or the safety net, whichever is
  // first), so a node a later burst took again is never taken from it
  const live = nodes.map((n) => ({ ...n, alive: true }));
  let left = live.length;
  let timer = 0;
  const release = (p: (typeof live)[number]) => {
    if (!p.alive) return;
    p.alive = false;
    give(p.node);
    if (--left <= 0) {
      window.clearTimeout(timer);
      bursts.delete(stop);
    }
  };
  // the safety net: whatever still runs at FX_MAX_MS goes (a stalled timeline, a page that stopped painting)
  const stop = () => {
    for (const p of live) {
      if (!p.alive) continue;
      p.anim?.cancel();
      release(p);
    }
    window.clearTimeout(timer);
    bursts.delete(stop);
  };
  bursts.add(stop);
  for (const p of live) {
    const once = () => release(p);
    p.anim?.addEventListener("finish", once, { once: true });
    p.anim?.addEventListener("cancel", once, { once: true });
  }
  timer = window.setTimeout(stop, Math.min(FX_MAX_MS, longest + 60));
  return live.length;
}

/** Every burst ends now (a client game starting, an egg cancelled). */
export function clearForgeFx(): void {
  for (const stop of [...bursts]) stop();
  bursts.clear();
  if (layer && used === 0) {
    layer.remove();
    layer = null;
  }
}

// ---------------------------------------------------------------- the shapes

const rnd = (a: number, b: number) => a + Math.random() * (b - a);

/** A crisp puff of `count` (6) sparks fanned up from a point (a stoke click, a stamp). */
export function puff(x: number, y: number, count = 6, kind: FxKind = "spark"): Fleck[] {
  return Array.from({ length: count }, (_, i) => {
    const a = ((i + .5) / count - .5) * 2.2 + rnd(-.18, .18);
    const d = rnd(22, 40);
    return { x, y, dx: Math.sin(a) * d * 1.2, dy: -Math.cos(a) * d - 8, duration: rnd(340, 460), delay: i * 12, size: rnd(3.5, 5.5), kind, scale: [1, .4] };
  });
}

/** The anvil-spark shower: `count` (20) sparks arcing out and down from a point (the hearth's diamond), one shot. */
export function shower(x: number, y: number, count = 20, spread = 150): Fleck[] {
  return Array.from({ length: count }, (_, i) => {
    const side = i % 2 ? 1 : -1;
    const reach = rnd(.35, 1) * spread;
    const lift = rnd(26, 70);
    return {
      x, y, kind: i % 3 === 0 ? "gold" : "blue", size: rnd(3, 5.5), scale: [1.1, .35],
      mid: { dx: side * reach * .42, dy: -lift },
      dx: side * reach, dy: rnd(30, 90),
      duration: rnd(640, 900), delay: Math.floor(i / 2) * 14,
    };
  });
}

/** Steam: `count` (8) soft wisps rising from a band `width` wide. */
export function steam(x: number, y: number, count = 8, width = 120): Fleck[] {
  return Array.from({ length: count }, (_, i) => ({
    x: x + ((i + .5) / count - .5) * width, y, kind: "steam" as const, size: rnd(14, 22), peak: .55,
    dx: rnd(-10, 10), dy: -rnd(48, 80), scale: [.6, 1.6] as [number, number], duration: rnd(480, 600), delay: i * 14,
  }));
}

/** The gilded ember cascade: `count` (24) gold flecks drifting down from a band (the nav capsule) across the window. */
export function cascade(rect: { left: number; width: number; bottom: number }, fall: number, count = 24): Fleck[] {
  return Array.from({ length: count }, (_, i) => {
    const dx = rnd(-60, 60);
    return {
      x: rect.left + ((i + rnd(.1, .9)) / count) * rect.width, y: rect.bottom - 4, kind: "gold" as const, size: rnd(3, 6),
      mid: { dx: dx * .5 + rnd(-14, 14), dy: fall * .3 }, dx, dy: fall * rnd(.62, 1), scale: [1, .5] as [number, number],
      duration: rnd(1050, 1380), delay: rnd(0, 200),
    };
  });
}

/** A spark ring: `count` (10) sparks out from a point in every direction. */
export function ring(x: number, y: number, count = 10, radius = 26, kind: FxKind = "gold"): Fleck[] {
  return Array.from({ length: count }, (_, i) => {
    const a = (i / count) * Math.PI * 2;
    return { x, y, kind, size: 4, dx: Math.cos(a) * radius, dy: Math.sin(a) * radius, scale: [1, .3] as [number, number], duration: 420 };
  });
}

/** The streak's glint: one bar sweeping down a column (x) from `top`, `height` px, in `ms` (700). */
export function glint(x: number, top: number, height: number, ms = 700): Fleck[] {
  return [{ x, y: top + 18, kind: "glint", size: [34, 36], dx: 0, dy: Math.max(0, height - 36), duration: ms, scale: [1, 1], peak: .95 }];
}
