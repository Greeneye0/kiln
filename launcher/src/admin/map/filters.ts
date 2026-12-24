// Pure marker filter & count helpers for the admin map (MapView.tsx + engine.ts).
// Kept free of Leaflet and DOM APIs so unit tests can exercise every filter, slider, and count edge case directly.
import type { MarkerData, MarkerPoint } from "./engine";

export const CHEST_LV_MIN = 5;
export const CHEST_LV_MAX = 50;
export const CHEST_LV_STEP = 1;
export const DEFAULT_CHEST_LV: readonly [number, number] = [CHEST_LV_MIN, CHEST_LV_MAX];

/** Clamps and rounds any finite number to an integer chest level within `[5, 50]`. */
export function clampChestLv(value: number): number {
  if (!Number.isFinite(value) || value <= CHEST_LV_MIN) return CHEST_LV_MIN;
  if (value >= CHEST_LV_MAX) return CHEST_LV_MAX;
  return Math.round(value);
}

/** Maps a normalized horizontal slider position `ratio` in `[0, 1]` to an integer chest level in `[5, 50]`. */
export function chestLvFromRatio(ratio: number): number {
  if (!Number.isFinite(ratio) || ratio <= 0) return CHEST_LV_MIN;
  if (ratio >= 1) return CHEST_LV_MAX;
  return clampChestLv(CHEST_LV_MIN + ratio * (CHEST_LV_MAX - CHEST_LV_MIN));
}

/** Picks which slider thumb (`"min"` or `"max"`) a track press at `targetLv` should move. */
export function pickChestLvThumb(cur: readonly [number, number], targetLv: number): "min" | "max" {
  const [lo, hi] = normalizeChestLv(cur);
  const v = clampChestLv(targetLv);
  if (v < lo) return "min";
  if (v > hi) return "max";
  if (lo === hi) return lo >= CHEST_LV_MAX ? "min" : "max";
  return v - lo <= hi - v ? "min" : "max";
}

/** Validates and orders a stored or edited chest-level tuple to integer `[min, max]` bounds within `[5, 50]`. */
export function normalizeChestLv(raw: unknown): [number, number] {
  if (!Array.isArray(raw) || raw.length < 2) return [CHEST_LV_MIN, CHEST_LV_MAX];
  const [a, b] = raw;
  if (typeof a !== "number" || !Number.isFinite(a) || typeof b !== "number" || !Number.isFinite(b)) {
    return [CHEST_LV_MIN, CHEST_LV_MAX];
  }
  const s0 = clampChestLv(a);
  const s1 = clampChestLv(b);
  return s0 <= s1 ? [s0, s1] : [s1, s0];
}

/** True whenever either chest-level bound is narrowed from the full `[5, 50]` range. */
export function isChestLvNarrowed(chestLv: readonly [number, number]): boolean {
  const [lo, hi] = normalizeChestLv(chestLv);
  return lo > CHEST_LV_MIN || hi < CHEST_LV_MAX;
}

export function setChestLvMin(cur: readonly [number, number], nextMin: number): [number, number] {
  const [, hi] = normalizeChestLv(cur);
  const lo = clampChestLv(nextMin);
  return [lo, Math.max(lo, hi)];
}

export function setChestLvMax(cur: readonly [number, number], nextMax: number): [number, number] {
  const [lo] = normalizeChestLv(cur);
  const hi = clampChestLv(nextMax);
  return [Math.min(lo, hi), hi];
}

export function resetChestLv(): [number, number] {
  return [CHEST_LV_MIN, CHEST_LV_MAX];
}

/** Whether a marker or finder chest of `lv` is hidden by `chestLv`.
 *  - Unleveled points (`lv <= 0`, including POIs and `lv == 0` chests without a spawn level) are never filtered out by level.
 *  - At the minimum bound (`5`), starter chests with `0 < lv < 5` (levels 1 and 3 in Springlands) stay visible.
 *  - At the maximum bound (`50`), no upper cutoff applies. */
export function isLevelFilteredOut(lv: number | null | undefined, chestLv: readonly [number, number]): boolean {
  const [lo, hi] = normalizeChestLv(chestLv);
  return levelOutside(lv, lo, hi);
}

/** isLevelFilteredOut for bounds that are already normalized: the loops over every marker and chest call this, so one
 *  slider step does not validate the range thousands of times. */
export function levelOutside(lv: number | null | undefined, lo: number, hi: number): boolean {
  if (!lv || !Number.isFinite(lv) || lv <= 0) return false;
  if (lo > CHEST_LV_MIN && lv < lo) return true;
  if (hi < CHEST_LV_MAX && lv > hi) return true;
  return false;
}

/** Whether a marker point passes the active `hideFound` and `chestLv` filters. */
export function isMarkerPointVisible(
  point: MarkerPoint,
  index: number,
  foundSet: ReadonlySet<number>,
  hideFound: boolean,
  chestLv: readonly [number, number],
): boolean {
  if (hideFound && foundSet.has(index)) return false;
  if (isLevelFilteredOut(point[6], chestLv)) return false;
  return true;
}

export interface CategoryMarkerCount {
  /** Markers in this category that pass `hideFound` and `chestLv`. */
  shown: number;
  /** Total markers in this category. */
  total: number;
  /** True when active filters hide at least one marker in this category (`shown < total`). */
  filtered: boolean;
}

export interface MarkerFilterCounts {
  /** Per-category counts (index-aligned with `D.cats`). */
  byCat: CategoryMarkerCount[];
  /** Markers actually drawn on the map right now (enabled categories after `hideFound` and `chestLv`). */
  shown: number;
  /** Total markers across all categories (`D.points.length`). */
  total: number;
  /** Markers in enabled categories before `hideFound` and `chestLv`. */
  enabledTotal: number;
  /** Markers in enabled categories hidden by active filters (`enabledTotal - shown`). */
  hiddenTotal: number;
  /** Markers in enabled categories hidden because their level falls outside `chestLv`. */
  hiddenByLevel: number;
  /** Markers in enabled categories hidden because `hideFound` is on and they are marked found. */
  hiddenByFound: number;
}

/** Single-pass marker counts reflecting `vis`, `found`, `hideFound`, and `chestLv`. */
export function countMarkers(
  D: Pick<MarkerData, "cats" | "points"> | null,
  vis: Record<string, boolean> | null,
  found: readonly number[],
  hideFound: boolean,
  chestLv: readonly [number, number],
): MarkerFilterCounts {
  if (!D) {
    return { byCat: [], shown: 0, total: 0, enabledTotal: 0, hiddenTotal: 0, hiddenByLevel: 0, hiddenByFound: 0 };
  }
  const nCats = D.cats.length;
  const catPts = new Array<number>(nCats).fill(0);
  const catPass = new Array<number>(nCats).fill(0);
  const foundSet = new Set(found);
  const [lo, hi] = normalizeChestLv(chestLv);

  let shown = 0;
  let enabledTotal = 0;
  let hiddenByLevel = 0;
  let hiddenByFound = 0;

  for (let i = 0; i < D.points.length; i++) {
    const p = D.points[i]!;
    const ci = p[0];
    if (ci < 0 || ci >= nCats) continue;
    catPts[ci]!++;
    const byFound = hideFound && foundSet.has(i);
    const byLevel = levelOutside(p[6], lo, hi);
    const passes = !byFound && !byLevel;
    if (passes) catPass[ci]!++;
    if (vis?.[D.cats[ci]!.id]) {
      enabledTotal++;
      if (passes) shown++;
      if (byLevel) hiddenByLevel++;
      if (byFound) hiddenByFound++;
    }
  }

  const byCat: CategoryMarkerCount[] = D.cats.map((c, ci) => {
    const pts = catPts[ci]!;
    if (pts === 0 && c.count > 0) return { shown: c.count, total: c.count, filtered: false };
    const pass = catPass[ci]!;
    return { shown: pass, total: pts, filtered: pass < pts };
  });

  return {
    byCat,
    shown,
    total: D.points.length,
    enabledTotal,
    hiddenTotal: enabledTotal - shown,
    hiddenByLevel,
    hiddenByFound,
  };
}
