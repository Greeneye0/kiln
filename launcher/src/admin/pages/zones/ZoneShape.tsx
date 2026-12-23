// A zone's shape (KILNWARDEN ONLY; 0.2.0-dev.32.3, AlphaNovaLight): a Sphere / Box pair of tiles, and the box's size
// editor: the box seen from above with a handle on each side and corner (pages: the Zones form; the map has its own
// handles, map/engine.ts), a value chip per side that scrolls or drags (never a bare text box: the owner's slider rule),
// the height on a vertical slider with presets from a low wall to "ground to sky", and the size in words. The math is in
// map/zonebox.ts. Mounted only where useProtectFeatures() says so; the Box tile is off (with the Kiln it needs) where
// the server does not list "box" in gameplay_status.zoneShapes.
import { Box, Circle } from "lucide-react";
import { useEffect, useRef, useState, type KeyboardEvent, type PointerEvent as ReactPointerEvent, type ReactNode } from "react";
import { useAdminQuery } from "../../../api/admin";
import { formatLocale, useT } from "../../../i18n";
import type { GameplayStatus } from "../../types";
import { cx } from "../../ui";
import { zoneShapesOf } from "../../zones";
import { GRIPS, HEIGHT_PRESETS, HEIGHT_STEPS, SIDE_MAX, SIDE_MIN, boxArea, boxText, dragGrip, gripAt, heightToSlider, planScale, sliderToHeight, type BoxSize, type Grip, type Plan } from "../../map/zonebox";

export type ZoneShapeName = "sphere" | "box";

/** The zone shapes the server takes (gameplay_status.zoneShapes), read while a zone form is open. */
export function useZoneShapes(): string[] {
  const g = useAdminQuery<GameplayStatus>("gameplay_status", {}, { refetchInterval: 10_000 });
  return zoneShapesOf(g.data);
}

/** Sphere or Box: two tiles in a radio group (the arrows move the choice). `boxes`: the server takes boxes; without
 *  it the Box tile is off and says which Kiln it needs. */
export function ZoneShapeTiles({ value, onChange, boxes }: { value: ZoneShapeName; onChange: (s: ZoneShapeName) => void; boxes: boolean }) {
  const t = useT();
  const box = useRef<HTMLDivElement>(null);
  const key = (e: KeyboardEvent) => {
    if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(e.key) || !boxes) return;
    e.preventDefault();
    const next: ZoneShapeName = value === "box" ? "sphere" : "box";
    onChange(next);
    requestAnimationFrame(() => box.current?.querySelector<HTMLElement>(`[data-shape="${next}"]`)?.focus());
  };
  const tile = (s: ZoneShapeName, icon: ReactNode, title: string, text: string, off = false) => (
    <button type="button" role="radio" aria-checked={value === s} data-shape={s} data-testid={`zone-shape-${s}`} tabIndex={value === s ? 0 : -1} disabled={off}
      className={cx("ka-zshape", value === s && "on")} onClick={() => onChange(s)} title={off ? t("admin.zones.shape.needsKiln") : undefined}>
      <span className="ka-zshape-icon" aria-hidden>{icon}</span>
      <span className="ka-zshape-text"><b>{title}</b><small>{off ? t("admin.zones.shape.needsKiln") : text}</small></span>
    </button>
  );
  return (
    <div ref={box} className="ka-zshapes" role="radiogroup" aria-label={t("admin.zones.shape.label")} onKeyDown={key}>
      {tile("sphere", <Circle />, t("admin.zones.shape.sphere"), t("admin.zones.shape.sphereText"))}
      {tile("box", <Box />, t("admin.zones.shape.box"), t("admin.zones.shape.boxText"), !boxes)}
    </div>
  );
}

const fmt = (v: number) => (Number.isInteger(v) ? String(v) : v.toFixed(1));
const clampTo = (v: number, min: number, max: number) => Math.max(min, Math.min(max, Math.round(v * 10) / 10));
/** The step a wheel notch, an arrow key or 4 px of drag gives: 1 m, Shift 10 m, Alt a tenth. */
const stepOf = (e: { shiftKey: boolean; altKey: boolean }) => (e.shiftKey ? 10 : e.altKey ? 0.1 : 1);

/** A size in metres on a chip: scroll over it or drag it sideways to change it (Shift: 10 m steps, Alt: tenths); the
 *  arrow keys, Page Up/Down, Home and End too. Never a text box. Every change is sent at once (the map's box follows). */
export function SizeChip({ label, value, onChange, min = SIDE_MIN, max = SIDE_MAX, testid }: {
  label: string; value: number; onChange: (v: number) => void; min?: number; max?: number; testid?: string;
}) {
  const t = useT();
  const ref = useRef<HTMLDivElement>(null);
  const drag = useRef<{ x: number; v: number } | null>(null);
  const [dragging, setDragging] = useState(false);
  // the latest value and handler for the wheel listener (added once, not passive, so the page does not scroll)
  const live = useRef({ value, onChange, min, max });
  live.current = { value, onChange, min, max };
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const wheel = (e: WheelEvent) => {
      const d = e.deltaY || e.deltaX;
      if (!d) return;
      e.preventDefault();
      const { value: v, onChange: set, min: lo, max: hi } = live.current;
      const n = clampTo(v + (d < 0 ? 1 : -1) * stepOf(e), lo, hi);
      if (n !== v) set(n);
    };
    el.addEventListener("wheel", wheel, { passive: false });
    return () => el.removeEventListener("wheel", wheel);
  }, []);
  const set = (v: number) => { const n = clampTo(v, min, max); if (n !== value) onChange(n); };
  const down = (e: ReactPointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    e.currentTarget.setPointerCapture(e.pointerId);
    drag.current = { x: e.clientX, v: value };
    setDragging(true);
  };
  const move = (e: ReactPointerEvent<HTMLDivElement>) => {
    const d = drag.current;
    if (!d) return;
    set(d.v + Math.trunc((e.clientX - d.x) / 4) * stepOf(e));
  };
  const up = () => { drag.current = null; setDragging(false); };
  const key = (e: KeyboardEvent<HTMLDivElement>) => {
    const s = stepOf(e);
    const next = e.key === "ArrowUp" || e.key === "ArrowRight" ? value + s : e.key === "ArrowDown" || e.key === "ArrowLeft" ? value - s
      : e.key === "PageUp" ? value + 10 : e.key === "PageDown" ? value - 10 : e.key === "Home" ? min : e.key === "End" ? max : null;
    if (next === null) return;
    e.preventDefault();
    set(next);
  };
  return (
    <div ref={ref} className={cx("ka-chip", dragging && "drag")} role="spinbutton" tabIndex={0} aria-label={label} aria-valuenow={value} aria-valuemin={min} aria-valuemax={max}
      aria-valuetext={t("admin.zones.metres", { n: fmt(value) })} title={t("admin.zones.shape.chipHint")} data-testid={testid}
      onPointerDown={down} onPointerMove={move} onPointerUp={up} onPointerCancel={up} onKeyDown={key}>
      <small>{label}</small>
      <b><span key={value} className="ka-chip-n">{fmt(value)}</span> m</b>
    </div>
  );
}

/** A box's height: a vertical slider (log scale, 1 m at the bottom to 4000 m at the top), its chip, and presets from a
 *  low wall to "ground to sky". */
export function HeightControl({ value, onChange }: { value: number; onChange: (h: number) => void }) {
  const t = useT();
  return (
    <div className="ka-zheight" data-testid="zone-height">
      <input type="range" className="ka-zheight-range" min={0} max={HEIGHT_STEPS} step={1} value={heightToSlider(value)} aria-label={t("admin.zones.shape.height")}
        aria-valuetext={t("admin.zones.metres", { n: fmt(value) })} onChange={(e) => { const h = sliderToHeight(Number(e.target.value)); if (h !== value) onChange(h); }} />
      <div className="ka-zheight-side">
        <SizeChip label={t("admin.zones.shape.height")} value={value} onChange={onChange} testid="zone-size-y" />
        <div className="ka-zheight-presets">
          {HEIGHT_PRESETS.map((p) => (
            <button key={p.key} type="button" className={cx("ka-zpreset", value === p.h && "on")} aria-pressed={value === p.h} onClick={() => onChange(p.h)}
              title={p.key === "sky" ? t("admin.zones.shape.skyHint") : undefined} data-testid={`zone-height-${p.key}`}>
              {t(`admin.zones.shape.preset.${p.key}`)}
            </button>
          ))}
        </div>
        <span className="k-hint">{t("admin.zones.shape.heightHint")}</span>
      </div>
    </div>
  );
}

const W = 280, H = 176;
/** How far (px) a thin box's side handles stay from its centre in the plan view: their hit circles (r 11) never meet. */
const PLAN_MIN = 14;
const CURSOR: Record<Grip, string> = { e: "ew-resize", w: "ew-resize", n: "ns-resize", s: "ns-resize", ne: "nesw-resize", sw: "nesw-resize", nw: "nwse-resize", se: "nwse-resize", move: "move" };

/** The box seen from above (north up): drag a side or a corner (Shift keeps it square, Alt leaves the 1 m steps), or
 *  the box itself to move it. `onChange` gets the new floor sides and how far the centre moved since the last call (a
 *  side moves alone: the opposite side stays, so the centre follows). The view keeps its scale while a drag lasts, then
 *  fits the box again. */
export function BoxPlan({ size, onChange }: { size: Pick<BoxSize, "x" | "z">; onChange: (p: { sx: number; sz: number; dx: number; dz: number }) => void }) {
  const t = useT();
  const svg = useRef<SVGSVGElement>(null);
  const drag = useRef<{ grip: Grip; start: Plan; scale: number; from: { x: number; z: number }; last: Plan } | null>(null);
  const [cur, setCur] = useState<{ plan: Plan; scale: number } | null>(null);
  const scale = cur?.scale ?? planScale(size.x, size.z, W, H);
  const plan: Plan = cur?.plan ?? { cx: 0, cz: 0, sx: size.x, sz: size.z };
  const px = (x: number) => W / 2 + x * scale, py = (z: number) => H / 2 - z * scale;
  const metres = (e: { clientX: number; clientY: number }, s: number) => {
    const r = svg.current!.getBoundingClientRect();
    return { x: (((e.clientX - r.left) * W) / r.width - W / 2) / s, z: -(((e.clientY - r.top) * H) / r.height - H / 2) / s };
  };
  const down = (grip: Grip) => (e: ReactPointerEvent<SVGElement>) => {
    if (e.button !== 0) return;
    e.preventDefault();
    e.stopPropagation();
    svg.current!.setPointerCapture(e.pointerId);
    const start = { cx: 0, cz: 0, sx: size.x, sz: size.z };
    drag.current = { grip, start, scale, from: metres(e, scale), last: start };
    setCur({ plan: start, scale });
  };
  const move = (e: ReactPointerEvent<SVGSVGElement>) => {
    const d = drag.current;
    if (!d) return;
    // a side or corner moves by as much as the pointer moved since it was taken (as on the map): taken off its centre,
    // or held clear of a thin box's edge, it never jumps to the pointer
    const p = metres(e, d.scale), g0 = gripAt(d.start, d.grip);
    const at = d.grip === "move" ? p : { x: g0.x + p.x - d.from.x, z: g0.z + p.z - d.from.z };
    const next = dragGrip(d.start, d.grip, at, { square: e.shiftKey, free: e.altKey, from: d.from });
    const { last } = d;
    if (next.cx === last.cx && next.cz === last.cz && next.sx === last.sx && next.sz === last.sz) return;
    d.last = next;
    setCur({ plan: next, scale: d.scale });
    onChange({ sx: next.sx, sz: next.sz, dx: next.cx - last.cx, dz: next.cz - last.cz });
  };
  const up = () => { drag.current = null; setCur(null); };
  const x0 = px(plan.cx - plan.sx / 2), x1 = px(plan.cx + plan.sx / 2), z0 = py(plan.cz + plan.sz / 2), z1 = py(plan.cz - plan.sz / 2);
  // a faint 10 m grid (100 m when the box is large) under the box
  const cell = scale * (Math.max(plan.sx, plan.sz) > 300 ? 100 : 10);
  // a thin box (a wall: one side only a few pixels here) keeps its side handles PLAN_MIN px from its centre and hides
  // its corners, so no two handles sit on each other (as the map does for a box a few pixels wide)
  const cxp = px(plan.cx), czp = py(plan.cz);
  const thin = x1 - x0 < 2 * PLAN_MIN || z1 - z0 < 2 * PLAN_MIN;
  return (
    <figure className="ka-zplan" data-testid="zone-plan">
      <svg ref={svg} viewBox={`0 0 ${W} ${H}`} className={cx(cur && "drag")} onPointerMove={move} onPointerUp={up} onPointerCancel={up} role="img" aria-label={t("admin.zones.shape.plan")}>
        <defs>
          <pattern id="ka-zplan-grid" width={cell} height={cell} patternUnits="userSpaceOnUse" x={W / 2} y={H / 2}>
            <path d={`M ${cell} 0 L 0 0 0 ${cell}`} className="ka-zplan-gridline" />
          </pattern>
        </defs>
        {cell >= 6 ? <rect width={W} height={H} fill="url(#ka-zplan-grid)" /> : null}
        <g className="ka-zplan-north" transform={`translate(${W - 18} 20)`} aria-hidden><path d="M0 -10 L5 4 L0 1 L-5 4 Z" /><text y="16">{t("admin.zones.shape.north")}</text></g>
        <rect className="ka-zplan-box" style={{ transform: `translate(${x0}px, ${z0}px)`, width: Math.max(1, x1 - x0), height: Math.max(1, z1 - z0) }} rx={3}
          onPointerDown={down("move")} />
        <text className="ka-zplan-dim" x={(x0 + x1) / 2} y={Math.min(H - 4, z1 + 15)} textAnchor="middle">{t("admin.zones.metres", { n: fmt(plan.sx) })}</text>
        <text className="ka-zplan-dim" x={Math.min(W - 4, x1 + 8)} y={(z0 + z1) / 2 + 5} textAnchor="start">{t("admin.zones.metres", { n: fmt(plan.sz) })}</text>
        {GRIPS.map((g) => {
          const side = g.length === 1;
          if (thin && !side) return null;
          const at = gripAt(plan, g);
          let gx = px(at.x), gy = py(at.z);
          if (g === "e") gx = Math.max(gx, cxp + PLAN_MIN);
          else if (g === "w") gx = Math.min(gx, cxp - PLAN_MIN);
          else if (g === "n") gy = Math.min(gy, czp - PLAN_MIN);
          else if (g === "s") gy = Math.max(gy, czp + PLAN_MIN);
          return (
            <g key={g} className={cx("ka-zplan-grip", side ? "side" : "corner")} style={{ transform: `translate(${gx}px, ${gy}px)`, cursor: CURSOR[g] }} onPointerDown={down(g)} data-grip={g}>
              <title>{t(`admin.zones.shape.grip.${g}`)}</title>
              <circle r={11} className="ka-zplan-hit" />
              {side ? <rect x={g === "n" || g === "s" ? -8 : -3.5} y={g === "n" || g === "s" ? -3.5 : -8} width={g === "n" || g === "s" ? 16 : 7} height={g === "n" || g === "s" ? 7 : 16} rx={3.5} /> : <circle r={5} />}
            </g>
          );
        })}
      </svg>
    </figure>
  );
}

/** The box's size in words: "24 × 40 m, 30 m high · 960 m² of ground". */
export function BoxReadout({ size }: { size: BoxSize }) {
  const t = useT();
  return <p className="ka-zreadout" data-testid="zone-size-readout" aria-live="polite"><b>{boxText(size)}</b><span>{t("admin.zones.shape.area", { n: boxArea(size).toLocaleString(formatLocale()) })}</span></p>;
}

/** A box's size editor: its size in words, the plan view (the Zones page; the map has its own handles), a chip for each
 *  floor side and the height control. Chips keep the centre; the plan's handles move the centre with the side they
 *  drag (`shift`: how far, in metres, east and north). */
export function BoxEditor({ size, onSize, plan = true }: { size: BoxSize; onSize: (s: BoxSize, shift?: { dx: number; dz: number }) => void; plan?: boolean }) {
  const t = useT();
  return (
    <div className="ka-zbox" data-testid="zone-box-editor">
      <BoxReadout size={size} />
      {plan ? <BoxPlan size={size} onChange={(p) => onSize({ ...size, x: p.sx, z: p.sz }, p.dx || p.dz ? { dx: p.dx, dz: p.dz } : undefined)} /> : null}
      <div className="ka-zbox-sides">
        <SizeChip label={t("admin.zones.shape.ew")} value={size.x} onChange={(x) => onSize({ ...size, x })} testid="zone-size-x" />
        <span className="ka-zbox-times" aria-hidden>×</span>
        <SizeChip label={t("admin.zones.shape.ns")} value={size.z} onChange={(z) => onSize({ ...size, z })} testid="zone-size-z" />
      </div>
      <HeightControl value={size.y} onChange={(y) => onSize({ ...size, y })} />
    </div>
  );
}
