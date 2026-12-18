// Hearth Dusk's hearth, the same on the desktop's Play and the Deck's Home (33.12 Round 3 §3.1): four stacked layers, and
// only the last three ever move.
//   1. Body: the forged rings, the dial, the stone grain (a baked tile over the glow, never a live filter) and the
//      diamond. Static SVG, memoized apart: a heat change never redraws it. Heat only flips attributes on the wrapper.
//   2. Glow: an HTML radial gradient inside the mouth (a mask of the inner arch), posed by opacity and scale only. It
//      breathes while idle; a pose change crossfades over 420 ms. A hidden blue-white masterwork core sits on it (Round 4
//      E1 turns it on).
//   3. Ember convection: two pre-rendered ember fields (near and far, each a data-URI tile), drifting up by transform
//      (9 s and 14 s), faded towards the crown. They replace 98 live SVG sparks.
//   4. Rim sheen: a narrow highlight that sweeps the outer ring once (-60° to +60°, 2 s) when the hearth kindles and when
//      Play is hovered or focused.
// (33.12 owner review, WebKitGTK) No mask over a moving layer: the mouth is a clip (its exact arch), the embers fade into
// the crown under a still smoke layer (the mouth's ::after, below the inner rings, which are drawn over it), and the
// arch dissolves into the card under a still vignette painted in the hearth's colours (.k-arch-vignette) instead of a
// mask on the whole arch. The moving tiles stay plain compositor layers; nothing re-composites them through a mask.
// Infinite motion: at most three layers (the breath and the two ember fields), and none while a client game starts or
// runs, the window is in the background, motion is reduced or the page draws without the GPU (theme/newLook-motion.css,
// ui/motion.ts motionAllowed). Play's press draws the bellows; its launch click ignites the hearth once (420 ms, finite,
// started before the game hold flushes) and leaves it standing in its flare-hold pose.
import { forwardRef, memo, useEffect, useId, useImperativeHandle, useLayoutEffect, useRef, useState, type CSSProperties, type FocusEvent, type KeyboardEvent, type MouseEvent, type PointerEvent, type RefObject } from "react";
import type { Heat } from "../shell/Stage";
import { EASE_OUT, motionAllowed, sparkGlimmer } from "./motion";

/** The stone's grain: a 64×64 noise tile baked once (1.8 KB PNG). It replaces a live `feTurbulence` filter, which the
 *  renderer re-ran over the whole arch on every repaint (any glow, ember or heat change): the costliest thing the
 *  launcher drew without the GPU (33.12 brief B2). */
export const KILN_ARCH_GRAIN = "data:image/png;base64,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";

/** The hearth's poses. A pose is what the layers show; the wrapper's `data-pose` picks it (newLook-motion.css holds the
 *  same numbers as custom properties, and unit/kiln-arch.test.ts keeps the two in step). `glow` is the glow's resting
 *  opacity (the outer pose × the flame's own resting opacity), `scale` its scale, `embers` which convection planes run,
 *  `gem` the lit diamond's opacity, `sheen` whether the rim sweep may play. */
export type ArchPose = "unlit" | "low" | "idle" | "hover" | "flare-hold" | "embers";
export interface ArchPoseSpec { glow: number; scale: number; embers: "none" | "far" | "both"; gem: number; sheen: boolean; breathes: boolean }
export const ARCH_POSES: Readonly<Record<ArchPose, ArchPoseSpec>> = {
  unlit: { glow: 0, scale: .92, embers: "none", gem: 0, sheen: false, breathes: false },
  low: { glow: .45, scale: .97, embers: "far", gem: .6, sheen: false, breathes: false },
  idle: { glow: .78, scale: 1, embers: "both", gem: 1, sheen: true, breathes: true },
  hover: { glow: .92, scale: 1.04, embers: "both", gem: 1, sheen: true, breathes: true },
  "flare-hold": { glow: .6, scale: 1, embers: "none", gem: 1, sheen: false, breathes: false },
  embers: { glow: .32, scale: .96, embers: "none", gem: .7, sheen: false, breathes: false },
};
/** While a client game starts or runs (`[data-game-active]` on the shell), every pose but unlit and flare-hold eases to
 *  this, static, over 600 ms; after the game's exit grace the glow rekindles (900 ms). */
export const ARCH_GAME_ACTIVE: Pick<ArchPoseSpec, "glow" | "scale"> = { glow: .32, scale: .96 };
/** The rekindle after a game's exit grace (ms). */
export const ARCH_REKINDLE_MS = 900;
/** The breath while idle or hovered: 5.6 s, scale 1 ↔ 1.03, opacity .72 ↔ .82 (idle). */
export const ARCH_BREATH = { ms: 5600, scale: [1, 1.03], opacity: [.72, .82] } as const;
/** The ignition (Play's launch click): one shot, then the flare-hold pose. */
export const ARCH_IGNITION = { ms: 420, opacity: [.78, 1, .6], scale: [1, 1.12, 1], sparks: 16, rise: 40 } as const;

/** Which pose a heat shows: `hot` (Play hovered or keyboard-focused) leans an idle hearth in; `ignited` (the launch click,
 *  until the start's own heat arrives) holds the flare. */
export function archPose(heat: Heat, opts: { hot?: boolean; ignited?: boolean } = {}): ArchPose {
  switch (heat) {
    case "unlit": return "unlit";
    case "flare": return "flare-hold";
    case "embers": return "embers";
    case "low": return "low";
    default: return opts.ignited ? "flare-hold" : opts.hot ? "hover" : "idle";
  }
}

// ---------------------------------------------------------------- pre-rendered layers (built once, at load)

/** A small SVG as a CSS url(): `#`, `%`, `<`, `>` encoded, quotes single. */
function svgUrl(svg: string): string {
  const body = svg.replace(/"/g, "'").replace(/%/g, "%25").replace(/#/g, "%23").replace(/</g, "%3C").replace(/>/g, "%3E");
  return `url("data:image/svg+xml,${body}")`;
}

function seeded(seed: number) {
  let s = seed;
  return () => (s = (s * 16807) % 2147483647) / 2147483647;
}

const f1 = (n: number) => Number(n.toFixed(1));
const f2 = (n: number) => Number(n.toFixed(2));

/** The mouth: the inner arch (r 162) inside the hearth's 480×350 view, where the glow and the embers live. */
export const ARCH_MOUTH = { x: 78, y: 67, w: 324, h: 283 } as const;

/** One ember field tile (the mouth's size), seamless top to bottom: a spark near an edge is drawn again one tile up or
 *  down. The near plane has fewer, larger, hotter sparks (some with a soft coal halo); the far plane many small dim ones.
 *  Seeded, so every start draws the same field (the 98-spark field of 33.11, split by depth). */
function emberTile(plane: "near" | "far"): { url: string; sparks: number } {
  const rand = seeded(plane === "near" ? 840 : 1907);
  const { w: W, h: H } = ARCH_MOUTH;
  const n = plane === "near" ? 26 : 72;
  let body = "";
  for (let i = 0; i < n; i++) {
    const y = rand() * H;
    // wider towards the floor, as the mouth is
    const spread = W * (.5 + .38 * (y / H));
    const x = W / 2 + (rand() - .5) * spread;
    const radius = plane === "near" ? .8 + rand() ** 2 * 1.05 : .35 + rand() ** 3 * .5;
    const opacity = f2(plane === "near" ? .42 + rand() * .54 : .18 + rand() * .5);
    const hot = plane === "near" && radius > 1.2;
    const halo = plane === "near" && radius > 1.05 ? radius * 6.5 : 0;
    const reach = Math.max(halo, radius * 1.6);
    for (const dy of [0, -H, H]) {
      const cy = y + dy;
      if (cy + reach < 0 || cy - reach > H) continue;
      const cx = f1(x), yy = f1(cy);
      if (halo) body += `<circle cx="${cx}" cy="${yy}" r="${f1(halo)}" fill="url(#c)" fill-opacity="${opacity}"/>`;
      body += `<ellipse transform="rotate(22 ${cx} ${yy})" cx="${cx}" cy="${yy}" rx="${f2(radius * .75)}" ry="${f2(radius * 1.5)}" fill="${hot ? "#ffcf76" : "#ff8e32"}" fill-opacity="${opacity}"/>`;
    }
  }
  const defs = plane === "near"
    ? `<defs><radialGradient id="c"><stop stop-color="#ff7820" stop-opacity=".35"/><stop offset="1" stop-color="#ff5c18" stop-opacity="0"/></radialGradient></defs>`
    : "";
  return { url: svgUrl(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none">${defs}${body}</svg>`), sparks: n };
}

/** The ignition's spark burst: 16 sparks fanned up from the floor of the mouth, one sprite. */
function sparkSprite(): string {
  const rand = seeded(1607);
  let body = "";
  for (let i = 0; i < ARCH_IGNITION.sparks; i++) {
    const a = ((i + .5) / ARCH_IGNITION.sparks - .5) * 2.4 + (rand() - .5) * .22;
    const d = 16 + rand() * 60;
    const x = f1(60 + Math.sin(a) * d * 1.15), y = f1(88 - Math.cos(a) * d);
    const r = f2(.7 + rand() * 1.1);
    const deg = f1((a * 180) / Math.PI);
    body += `<ellipse transform="rotate(${deg} ${x} ${y})" cx="${x}" cy="${y}" rx="${r}" ry="${f2(Number(r) * 2.4)}" fill="${rand() > .45 ? "#ffd98a" : "#ff9a3c"}" fill-opacity="${f2(.6 + rand() * .4)}"/>`;
  }
  return svgUrl(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 120 92">${body}</svg>`);
}

const arch = (r: number) => `M${240 - r} 360V229a${r} ${r} 0 0 1 ${r * 2} 0V360`;

/** The mouth's shape as a mask (the glow, the masterwork core and the embers stay inside the inner arch). */
const MOUTH_MASK = svgUrl(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="${ARCH_MOUTH.x} ${ARCH_MOUTH.y} ${ARCH_MOUTH.w} ${ARCH_MOUTH.h}" preserveAspectRatio="none"><path d="${arch(162)}Z" fill="#fff"/></svg>`);
/** The outer forged ring as a mask (the rim sheen sweeps only the metal). */
const RING_MASK = svgUrl(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 480 350" preserveAspectRatio="none"><path d="${arch(195)}" fill="none" stroke="#fff" stroke-width="13"/></svg>`);

export const KILN_ARCH_EMBER_TILES = { near: emberTile("near"), far: emberTile("far") };
export const KILN_ARCH_SPARKS = sparkSprite();
export const KILN_ARCH_MASKS = { mouth: MOUTH_MASK, ring: RING_MASK };
// the mouth is a clip now (newLook-motion.css); the ring mask stays on the rim sheen alone (a still, finite layer)
const ARCH_MASK_VARS = { "--k-arch-ring": RING_MASK } as CSSProperties;

// ---------------------------------------------------------------- layer 1: the body (static, memoized)

/** The rings' paths, in drawing order; `fill` paths are part of the body only (the warm overlay strokes them alone). */
const RINGS: { r: number; fill?: string; stroke?: string; width?: number; opacity?: number; dash?: string; inner?: true }[] = [
  { r: 226, opacity: .19 },
  { r: 215, opacity: .25 },
  { r: 202, fill: "#100d0b", stroke: "#100e0c", width: 6 },
  { r: 200, fill: "steel" },
  { r: 192, opacity: .42 },
  { r: 188, dash: "1 6.38", width: 4, opacity: .65 },
  { r: 182, stroke: "#130e0b", width: 3 },
  { r: 180, fill: "#100d0c", width: 1.5 },
  { r: 169, fill: "steel", opacity: .6 },
  { r: 162, fill: "#100d0c", width: 2, inner: true },
  { r: 153, opacity: .55, inner: true },
];
/** The rings at and inside the mouth's edge: their lines are drawn over the mouth (ArchInner), so the smoke that fades the
 *  embers into the crown never dims them; the frame keeps only r 162's dark fill. */
const INNER = RINGS.filter((p) => p.inner);
const TICKS = [-60, -30, 0, 30, 60];

/** The forged rings and the dial. `warm`: only the bevelled strokes, lit from below by the fire (laid over the cold body
 *  and faded in with the heat, so neither redraws). */
const ArchFrame = memo(function ArchFrame({ id, warm }: { id: string; warm?: boolean }) {
  const bevel = `url(#${id}-bevel)`;
  return (
    <svg className={warm ? "k-arch-frame warm" : "k-arch-frame"} viewBox="0 0 480 350" preserveAspectRatio="xMidYMax meet" aria-hidden="true" focusable="false">
      <defs>
        {!warm && (
          <linearGradient id={id + "-steel"} x2="0" y2="1">
            <stop stopColor="#3a3029" />
            <stop offset=".28" stopColor="#211d1a" />
            <stop offset=".7" stopColor="#120f0e" />
            <stop offset="1" stopColor="#3b2116" />
          </linearGradient>
        )}
        <linearGradient id={id + "-bevel"} x2="0" y2="1">
          <stop stopColor="#97735a" />
          <stop offset=".26" stopColor="#49372e" />
          <stop offset=".58" stopColor="#54311f" />
          <stop offset="1" stopColor={warm ? "#ff9a44" : "#483e36"} />
        </linearGradient>
      </defs>
      <g fill="none" stroke={bevel}>
        {RINGS.map((p) => {
          // the warm overlay has no fills, and no strokes of fixed colour (they do not take the fire's light)
          if (warm && p.stroke) return null;
          // the inner rings' lines are ArchInner's; the cold body keeps r 162's fill (the mouth's dark back)
          if (p.inner) return warm || !p.fill ? null : <path key={p.r} d={arch(p.r)} fill={p.fill} stroke="none" />;
          const fill = warm || !p.fill ? undefined : p.fill === "steel" ? `url(#${id}-steel)` : p.fill;
          return <path key={p.r} d={arch(p.r)} fill={fill} stroke={p.stroke} strokeWidth={p.width} strokeDasharray={p.dash} opacity={p.opacity} />;
        })}
        {TICKS.map((angle) => (
          <path key={angle} transform={`rotate(${angle} 240 229)`} d="M240 31l4 10-4 9-4-9Z" fill={warm ? undefined : "#201812"} />
        ))}
      </g>
    </svg>
  );
});

/** The mouth's edge (r 162) and the inner hairline (r 153), over the mouth: cold, or `warm` (faded in with the heat as
 *  the frame's warm strokes are). Static, memoized. */
const ArchInner = memo(function ArchInner({ id, warm }: { id: string; warm?: boolean }) {
  return (
    <svg className={warm ? "k-arch-frame warm k-arch-inner" : "k-arch-frame k-arch-inner"} viewBox="0 0 480 350" preserveAspectRatio="xMidYMax meet" aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={id + "-bevel"} x2="0" y2="1">
          <stop stopColor="#97735a" />
          <stop offset=".26" stopColor="#49372e" />
          <stop offset=".58" stopColor="#54311f" />
          <stop offset="1" stopColor={warm ? "#ff9a44" : "#483e36"} />
        </linearGradient>
      </defs>
      <g fill="none" stroke={`url(#${id}-bevel)`}>
        {INNER.map((p) => <path key={p.r} d={arch(p.r)} strokeWidth={p.width} opacity={p.opacity} />)}
      </g>
    </svg>
  );
});

/** Kiln's diamond, suspended inside its arch: cold (unlit) or lit brass with its coal halo. */
const ArchGem = memo(function ArchGem({ id, lit }: { id: string; lit: boolean }) {
  const brass = `url(#${id}-brass)`;
  const ink = lit ? brass : "#685748";
  return (
    <svg className={lit ? "k-arch-gem-art lit" : "k-arch-gem-art cold"} viewBox="0 0 480 350" preserveAspectRatio="xMidYMax meet" aria-hidden="true" focusable="false">
      {lit && (
        <defs>
          <linearGradient id={id + "-brass"} x2="0" y2="1">
            <stop stopColor="#ffd893" />
            <stop offset=".5" stopColor="#f49443" />
            <stop offset="1" stopColor="#ab4a22" />
          </linearGradient>
          <radialGradient id={id + "-halo"}>
            <stop stopColor="#ff7820" stopOpacity=".35" />
            <stop offset="1" stopColor="#ff5c18" stopOpacity="0" />
          </radialGradient>
        </defs>
      )}
      <g transform="translate(240 181)">
        {lit && <circle r="72" fill={`url(#${id}-halo)`} />}
        <g stroke={ink} fill="none">
          <path d="M0-77v31m0 92v13M-81 0h37m88 0h37" opacity=".4" />
          <path d="M-37 0 0-46 37 0 0 39Z" opacity=".48" />
          <path d="M-26 0 0-33 26 0 0 27Z" />
          <path d="M-45-3l3 3-3 3-3-3ZM45-3l3 3-3 3-3-3Z" />
        </g>
        <path d="M0-23 18 0 0 18-18 0Z" fill={ink} />
        <path d="M0-23V0h-18Z" fill="#ffedb6" opacity={lit ? .74 : .2} />
        <path d="M0 18V0h18Z" fill="#85340e" opacity=".55" />
      </g>
    </svg>
  );
});

// ---------------------------------------------------------------- the hearth

export interface KilnArchHandle {
  /** The wrapper (`.k-d6-arch`), for Round 4's eggs. */
  readonly el: HTMLDivElement | null;
  /** Play pressed (pointer down, Enter or Space down): the bellows draw (the glow sinks to .97 for 120 ms). */
  draw(on: boolean): void;
  /** Play hovered or keyboard-focused: an idle hearth leans in (the hover pose), the embers rise faster (×1.4), the rim
   *  sweeps at once. */
  hot(on: boolean): void;
  /** The launch click: one-shot ignition (glow flare and a 16-spark burst, 420 ms), then the flare-hold pose until the
   *  start's heat takes over. Call it before the launch's game hold flushes. */
  ignite(): void;
  /** Round 4 E1: the blue-white masterwork core crossfades in (or out). */
  masterwork(on: boolean): void;
  /** Round 4 E1/E6: stoke steps 0–4, each +6% glow. */
  stoke(step: number): void;
}

export interface KilnArchProps {
  heat?: Heat;
  /** Hot from the outside (the Deck: Play has the focus); the desktop's Play drives it through the handle. */
  hot?: boolean;
  masterwork?: boolean;
  stoke?: number;
  className?: string;
}

const useIsoLayoutEffect = typeof window !== "undefined" ? useLayoutEffect : useEffect;

/** The same hearth on desktop and Deck. Its lip meets the launch control. Memoized, and its body memoized apart: the Play
 *  page renders often (its status, timers, the list), the hearth only changes with its heat, and then only its wrapper's
 *  attributes. */
export const KilnArch = memo(forwardRef<KilnArchHandle, KilnArchProps>(function KilnArch({ heat = "idle", hot = false, masterwork = false, stoke = 0, className }, ref) {
  const id = useId().replace(/[^a-zA-Z0-9_-]/g, "");
  const root = useRef<HTMLDivElement>(null);
  const live = useRef({ heat, hotProp: hot, hot: false, ignited: false, igniteTimer: 0 });
  live.current.heat = heat;
  live.current.hotProp = hot;

  const pose = () => archPose(live.current.heat, { hot: live.current.hot || live.current.hotProp, ignited: live.current.ignited });
  const applyPose = () => {
    const el = root.current;
    if (!el) return;
    const p = pose();
    if (el.dataset.pose !== p) el.dataset.pose = p;
    el.toggleAttribute("data-hot", p === "hover");
  };

  useIsoLayoutEffect(() => {
    // the start's own heat has come (or the hearth went elsewhere): the click's ignition hold is over
    if (heat !== "idle") live.current.ignited = false;
    applyPose();
  }, [heat, hot]);
  useEffect(() => () => window.clearTimeout(live.current.igniteTimer), []);
  // After a client game (its exit grace over, the shell drops data-game-active) the glow rekindles over 900 ms instead
  // of its usual 420 ms crossfade. The mark is set in the same frame as the drop (a MutationObserver's callback runs
  // before the next style update), so the longer transition is the one that runs.
  useEffect(() => {
    const el = root.current;
    const shell = el?.closest(".k-app, .deck");
    if (!el || !shell || typeof MutationObserver === "undefined") return;
    let was = shell.hasAttribute("data-game-active");
    let timer = 0;
    const mo = new MutationObserver(() => {
      const now = shell.hasAttribute("data-game-active");
      if (was && !now) {
        el.dataset.rekindle = "";
        window.clearTimeout(timer);
        timer = window.setTimeout(() => { delete el.dataset.rekindle; }, ARCH_REKINDLE_MS + 60);
      }
      was = now;
    });
    mo.observe(shell, { attributes: true, attributeFilter: ["data-game-active"] });
    return () => { mo.disconnect(); window.clearTimeout(timer); };
  }, []);
  useIsoLayoutEffect(() => { root.current?.toggleAttribute("data-masterwork", masterwork); }, [masterwork]);
  useIsoLayoutEffect(() => { root.current?.style.setProperty("--k-arch-stoke", String(Math.max(0, Math.min(4, stoke | 0)))); }, [stoke]);

  useImperativeHandle(ref, () => ({
    get el() { return root.current; },
    draw(on) { root.current?.toggleAttribute("data-draw", on); },
    hot(on) {
      const el = root.current;
      if (!el || live.current.hot === on) return;
      live.current.hot = on;
      applyPose();
      // the convection quickens without a jump (a playback rate keeps each field where it is)
      for (const f of el.querySelectorAll<HTMLElement>(".k-arch-embers > i")) {
        for (const a of f.getAnimations?.() ?? []) a.updatePlaybackRate?.(on && el.dataset.pose === "hover" ? 1.4 : 1);
      }
    },
    ignite() {
      const el = root.current;
      if (!el) return;
      const glow = el.querySelector<HTMLElement>(".k-arch-glow");
      const burst = el.querySelector<HTMLElement>(".k-arch-burst");
      // where the glow stands now (a hover may be under way): the flare starts from there, not from a jump
      let from = { opacity: ARCH_IGNITION.opacity[0] as number, scale: ARCH_IGNITION.scale[0] as number };
      const calm = document.documentElement.dataset.hearthMotion === "off" || !motionAllowed(el);
      if (glow && !calm && typeof getComputedStyle === "function") {
        const cs = getComputedStyle(glow);
        const o = Number(cs.opacity);
        const m = /matrix\(([-\d.e]+)/.exec(cs.transform);
        from = { opacity: Number.isFinite(o) && o > 0 ? Math.max(o, ARCH_IGNITION.opacity[0]) : ARCH_IGNITION.opacity[0], scale: m ? Number(m[1]) || 1 : 1 };
      }
      live.current.ignited = true;
      applyPose();
      window.clearTimeout(live.current.igniteTimer);
      // a start held up (a warning asked first, a refusal): back to the heat's own pose, eased
      live.current.igniteTimer = window.setTimeout(() => {
        live.current.ignited = false;
        applyPose();
      }, 2600);
      if (calm || !glow || typeof glow.animate !== "function") return;
      // while the flare runs the glow takes no transition (a transition would outrank it); it ends on the flare-hold
      // pose's own numbers, so dropping the mark after it changes nothing on screen
      el.dataset.ignite = "";
      const [, peak, end] = ARCH_IGNITION.opacity;
      const flare = glow.animate([
        { opacity: from.opacity, transform: `scale(${from.scale})` },
        { opacity: peak, transform: `scale(${ARCH_IGNITION.scale[1]})`, offset: .36 },
        { opacity: end, transform: `scale(${ARCH_IGNITION.scale[2]})` },
      ], { duration: ARCH_IGNITION.ms, easing: EASE_OUT });
      const settle = () => { if (flare.playState !== "running") delete el.dataset.ignite; };
      flare.addEventListener("finish", settle, { once: true });
      flare.addEventListener("cancel", settle, { once: true });
      burst?.animate([
        { opacity: 1, transform: "translate3d(0, 0, 0) scale(.9)" },
        { opacity: .9, offset: .4 },
        { opacity: 0, transform: `translate3d(0, -${ARCH_IGNITION.rise}px, 0) scale(1.06)` },
      ], { duration: ARCH_IGNITION.ms, easing: EASE_OUT });
    },
    masterwork(on) { root.current?.toggleAttribute("data-masterwork", on); },
    stoke(step) { root.current?.style.setProperty("--k-arch-stoke", String(Math.max(0, Math.min(4, step | 0)))); },
  }), []); // eslint-disable-line react-hooks/exhaustive-deps

  const lit = heat !== "unlit";
  return (
    <div ref={root} className={`k-d6-arch heat-${heat}${className ? " " + className : ""}`} data-heat={heat}
      data-pose={archPose(heat, { hot })} style={ARCH_MASK_VARS} aria-hidden="true">
      <div className="k-arch-stage">
        <ArchFrame id={id} />
        <ArchFrame id={id + "w"} warm />
        <i className="k-arch-coal" />
        <div className="k-arch-mouth">
          <div className="k-arch-glow"><i className="k-arch-fire" /></div>
          <i className="k-arch-masterwork" />
          <div className="k-arch-embers">
            <i className="far" style={{ backgroundImage: KILN_ARCH_EMBER_TILES.far.url }} />
            <i className="near" style={{ backgroundImage: KILN_ARCH_EMBER_TILES.near.url }} />
          </div>
          <i className="k-arch-burst" style={{ backgroundImage: KILN_ARCH_SPARKS }} />
        </div>
        <ArchInner id={id + "i"} />
        <ArchInner id={id + "iw"} warm />
        <i className="k-d6-arch-grain" style={{ backgroundImage: `url("${KILN_ARCH_GRAIN}")` }} />
        <div className="k-arch-sheen"><i /></div>
        <div className="k-d6-arch-stone k-arch-gem" data-lit={lit || undefined}>
          <ArchGem id={id + "c"} lit={false} />
          <ArchGem id={id + "l"} lit />
          <i className="k-arch-gem-glint" />
        </div>
        {/* the arch dissolves into the card: a still layer in the hearth's own colours, over everything (no mask) */}
        <i className="k-arch-vignette" />
      </div>
    </div>
  );
}));

// ---------------------------------------------------------------- Round 4: what lies over the hearth

/** Thanksgiving's leaf drifts past the hearth once per start of the launcher (in memory, never kept). */
let leafDrifted = false;

/** The leaf: shown once, where motion is allowed; it goes when its drift ends. */
function HearthLeaf() {
  const [show, setShow] = useState(false);
  useEffect(() => {
    if (leafDrifted || !motionAllowed(document.querySelector(".k-d6-hero"))) return;
    leafDrifted = true;
    setShow(true);
  }, []);
  useEffect(() => {
    if (!show) return;
    const timer = window.setTimeout(() => setShow(false), 3400);
    return () => window.clearTimeout(timer);
  }, [show]);
  return show ? <i className="k-arch-leaf" data-testid="hearth-leaf" onAnimationEnd={() => setShow(false)} /> : null;
}

export interface ArchOverlayProps {
  /** Round 4 E1: a click on the hearth's mouth (window px). None: no hit area. */
  onStoke?: (at: { x: number; y: number }) => void;
  /** Round 4 E7: three snowflakes settled on the arch's crown (they fall once as they mount). */
  snow?: boolean;
  /** Round 4 E7: Thanksgiving's leaf (once per start). */
  leaf?: boolean;
}

/** Laid over the hearth in the same 480 × 350 frame, but outside its fading mask: E1's hit area over the mouth (invisible,
 *  no tab stop, aria-hidden; under the title, which stays on top), E7's snow on the crown and Thanksgiving's leaf. */
export function ArchOverlay({ onStoke, snow = false, leaf = false }: ArchOverlayProps) {
  if (!onStoke && !snow && !leaf) return null;
  return (
    <div className="k-arch-over" aria-hidden="true">
      <div className="k-arch-over-stage">
        {onStoke && <i className="k-arch-hit" data-testid="hearth-hit" onClick={(e: MouseEvent<HTMLElement>) => onStoke({ x: e.clientX, y: e.clientY })} />}
        {snow && <span className="k-arch-snow" data-testid="hearth-snow"><i /><i /><i /></span>}
        {leaf && <HearthLeaf />}
      </div>
    </div>
  );
}

/** Play's handlers for the hearth (desktop): hovering or keyboard-focusing Play makes the hearth hot, pressing it (a
 *  pointer, Enter or Space) draws the bellows and sinks the button (`data-draw`), and Play's own primary glimmer rides
 *  along. The launch click itself calls `ignite()` before it starts the game. */
export function hearthPlayProps(arch: RefObject<KilnArchHandle | null>, glimmer = true) {
  const press = (btn: HTMLElement, on: boolean) => {
    btn.toggleAttribute("data-draw", on);
    arch.current?.draw(on);
  };
  const isPress = (e: KeyboardEvent<HTMLElement>) => (e.key === "Enter" || e.key === " ") && !e.repeat;
  return {
    ...(glimmer ? { "data-glimmer": "" } : {}),
    onPointerEnter: (e: PointerEvent<HTMLElement>) => {
      arch.current?.hot(true);
      if (glimmer) sparkGlimmer(e.currentTarget);
    },
    onPointerLeave: (e: PointerEvent<HTMLElement>) => {
      press(e.currentTarget, false);
      if (!e.currentTarget.matches?.(":focus-visible")) arch.current?.hot(false);
    },
    onFocus: (e: FocusEvent<HTMLElement>) => {
      if (!e.currentTarget.matches?.(":focus-visible")) return;
      arch.current?.hot(true);
      if (glimmer) sparkGlimmer(e.currentTarget);
    },
    onBlur: (e: FocusEvent<HTMLElement>) => {
      press(e.currentTarget, false);
      if (!e.currentTarget.matches?.(":hover")) arch.current?.hot(false);
    },
    onPointerDown: (e: PointerEvent<HTMLElement>) => { if (e.button === 0) press(e.currentTarget, true); },
    onPointerUp: (e: PointerEvent<HTMLElement>) => press(e.currentTarget, false),
    onPointerCancel: (e: PointerEvent<HTMLElement>) => press(e.currentTarget, false),
    onKeyDown: (e: KeyboardEvent<HTMLElement>) => { if (isPress(e)) press(e.currentTarget, true); },
    onKeyUp: (e: KeyboardEvent<HTMLElement>) => { if (e.key === "Enter" || e.key === " ") press(e.currentTarget, false); },
  };
}
