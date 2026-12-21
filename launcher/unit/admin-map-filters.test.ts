// Unit tests for the admin map's marker filters and counts (src/admin/map/filters.ts):
//   - chest-level bounds normalization, step snapping, narrowing detection, min/max coupling and Reset;
//   - level predicate edge cases: lv == 0 POIs and unleveled Veilwater chests, starter chests with 0 < lv < 5 at the
//     default 5..50 and narrowed 5..15 vs 10..50, single-step 15..15, and the 449 Gold Chests support case (185/449
//     shown, 264 hidden when upper bound is 15);
//   - accurate per-category and summary counts under chestLv, hideFound, and overlapping found + level-filtered points;
//   - English i18n keys for active filter pills, category counts, and hidden-marker notes.
import { describe, expect, test } from "bun:test";
import type { MarkerData, MarkerPoint } from "../src/admin/map/engine";
import {
  CHEST_LV_MAX,
  CHEST_LV_MIN,
  CHEST_LV_STEPS,
  DEFAULT_CHEST_LV,
  countMarkers,
  isChestLvNarrowed,
  isLevelFilteredOut,
  isMarkerPointVisible,
  normalizeChestLv,
  resetChestLv,
  setChestLvMax,
  setChestLvMin,
  snapChestLvStep,
} from "../src/admin/map/filters";
import { t } from "../src/i18n";

const pt = (cat: number, lv: number, name = `P${lv}`): MarkerPoint => [cat, 5000, 5000, 50, name, "", lv, ""];

describe("chest level range normalization and controls", () => {
  test("default [5, 50] is not narrowed and resetChestLv returns a fresh copy", () => {
    expect(DEFAULT_CHEST_LV).toEqual([5, 50]);
    expect(CHEST_LV_MIN).toBe(5);
    expect(CHEST_LV_MAX).toBe(50);
    expect(isChestLvNarrowed(DEFAULT_CHEST_LV)).toBe(false);
    expect(isChestLvNarrowed([5, 50])).toBe(false);

    const r = resetChestLv();
    expect(r).toEqual([5, 50]);
    r[1] = 15;
    expect(resetChestLv()).toEqual([5, 50]);
  });

  test("narrowing either bound marks the filter active", () => {
    expect(isChestLvNarrowed([5, 15])).toBe(true);
    expect(isChestLvNarrowed([10, 50])).toBe(true);
    expect(isChestLvNarrowed([15, 30])).toBe(true);
    expect(isChestLvNarrowed([20, 20])).toBe(true);
  });

  test("malformed, missing, or reversed stored values normalize cleanly to ordered valid steps", () => {
    for (const bad of [null, undefined, {}, "5-15", [], [15], ["5", "15"], [NaN, 15], [5, Infinity], [null, 20]]) {
      expect(normalizeChestLv(bad)).toEqual([5, 50]);
    }
    // Reversed tuple orders itself; arbitrary numbers snap to CHEST_LV_STEPS so <select> always matches an option.
    expect(normalizeChestLv([35, 13])).toEqual([13, 35]);
    expect(normalizeChestLv([1, 100])).toEqual([5, 50]);
    expect(normalizeChestLv([14, 28])).toEqual([13, 27]);
    expect(normalizeChestLv([14.6, 28])).toEqual([15, 27]);
    for (const s of CHEST_LV_STEPS) expect(snapChestLvStep(s)).toBe(s);
  });

  test("changing min or max pushes the opposite bound when needed", () => {
    expect(setChestLvMax([5, 50], 15)).toEqual([5, 15]);
    expect(setChestLvMin([5, 15], 27)).toEqual([27, 27]);
    expect(setChestLvMax([27, 45], 13)).toEqual([13, 13]);
    expect(setChestLvMin([13, 35], 10)).toEqual([10, 35]);
  });
});

describe("level filtering predicate (isLevelFilteredOut)", () => {
  test("unleveled markers (lv == 0) are never hidden by any chest level filter", () => {
    for (const range of [[5, 50], [5, 15], [20, 50], [30, 30]] as const) {
      expect(isLevelFilteredOut(0, range)).toBe(false);
      expect(isLevelFilteredOut(null, range)).toBe(false);
      expect(isLevelFilteredOut(undefined, range)).toBe(false);
    }
  });

  test("at default [5, 50], every chest level including Springlands lv 1 and lv 3 is shown", () => {
    for (const lv of [0, 1, 3, 5, 7, 13, 15, 18, 27, 35, 48, 50, 55]) {
      expect(isLevelFilteredOut(lv, [5, 50])).toBe(false);
    }
  });

  test("narrowing only upper bound to [5, 15] keeps lv 0 and starter lv 1..15 while hiding lv > 15", () => {
    for (const lv of [0, 1, 3, 5, 7, 11, 13, 15]) {
      expect(isLevelFilteredOut(lv, [5, 15])).toBe(false);
    }
    for (const lv of [16, 18, 20, 27, 35, 45, 48, 50]) {
      expect(isLevelFilteredOut(lv, [5, 15])).toBe(true);
    }
  });

  test("raising lower bound above 5 hides chests below the chosen minimum (including lv 1 and lv 3)", () => {
    expect(isLevelFilteredOut(0, [10, 50])).toBe(false);
    for (const lv of [1, 3, 5, 7, 9]) {
      expect(isLevelFilteredOut(lv, [10, 50])).toBe(true);
    }
    for (const lv of [10, 13, 15, 30, 48, 50]) {
      expect(isLevelFilteredOut(lv, [10, 50])).toBe(false);
    }
  });

  test("single-level selection [15, 15] keeps only lv 15 (plus unleveled lv 0)", () => {
    expect(isLevelFilteredOut(0, [15, 15])).toBe(false);
    expect(isLevelFilteredOut(13, [15, 15])).toBe(true);
    expect(isLevelFilteredOut(15, [15, 15])).toBe(false);
    expect(isLevelFilteredOut(16, [15, 15])).toBe(true);
  });
});

describe("marker counts (countMarkers)", () => {
  test("reproduces the real 449 Gold Chests distribution under [5, 15] -> 185/449 shown, 264 hidden", () => {
    // Real game/markers.json Gold Chests distribution: 46 lv=0, 27 lv in {1,3}, 112 lv in 5..15, 264 lv in 16..48.
    const points: MarkerPoint[] = [
      ...Array.from({ length: 46 }, (_, i) => pt(0, 0, `Veilwater ${i}`)),
      ...Array.from({ length: 3 }, (_, i) => pt(0, 1, `Spring1 ${i}`)),
      ...Array.from({ length: 24 }, (_, i) => pt(0, 3, `Spring3 ${i}`)),
      ...Array.from({ length: 112 }, (_, i) => pt(0, 15, `West ${i}`)),
      ...Array.from({ length: 264 }, (_, i) => pt(0, 35, `East ${i}`)),
      ...Array.from({ length: 40 }, (_, i) => pt(1, 0, `Shrine ${i}`)),
    ];
    const D: Pick<MarkerData, "cats" | "points"> = {
      cats: [
        { id: "chest-gold", group: "Loot", label: "Gold Chests", icon: "g.webp", on: true, count: 449 },
        { id: "flame-shrine", group: "POI", label: "Flame Shrines", icon: "s.webp", on: true, count: 40 },
      ],
      points,
    };
    const vis = { "chest-gold": true, "flame-shrine": true };

    const full = countMarkers(D, vis, [], false, [5, 50]);
    expect(full.byCat[0]).toEqual({ shown: 449, total: 449, filtered: false });
    expect(full.byCat[1]).toEqual({ shown: 40, total: 40, filtered: false });
    expect(full.shown).toBe(489);
    expect(full.total).toBe(489);
    expect(full.hiddenTotal).toBe(0);
    expect(full.hiddenByLevel).toBe(0);

    const narrowed = countMarkers(D, vis, [], false, [5, 15]);
    expect(narrowed.byCat[0]).toEqual({ shown: 185, total: 449, filtered: true });
    expect(narrowed.byCat[1]).toEqual({ shown: 40, total: 40, filtered: false });
    expect(narrowed.shown).toBe(225);
    expect(narrowed.enabledTotal).toBe(489);
    expect(narrowed.hiddenTotal).toBe(264);
    expect(narrowed.hiddenByLevel).toBe(264);
    expect(narrowed.hiddenByFound).toBe(0);
  });

  test("combines hideFound and chestLv without double-counting overlapping points, and respects vis per category", () => {
    const D: Pick<MarkerData, "cats" | "points"> = {
      cats: [
        { id: "chest-gold", group: "Loot", label: "Gold Chests", icon: "g.webp", on: true, count: 4 },
        { id: "chest-silver", group: "Loot", label: "Silver Chests", icon: "s.webp", on: false, count: 2 },
        { id: "village", group: "Settlements", label: "Villages", icon: "v.webp", on: true, count: 2 },
      ],
      points: [
        pt(0, 0, "Gold lv0"),     // idx 0: found
        pt(0, 10, "Gold lv10"),   // idx 1: passes both
        pt(0, 30, "Gold lv30 A"), // idx 2: both found AND lv > 15
        pt(0, 45, "Gold lv45 B"), // idx 3: lv > 15
        pt(1, 10, "Silver lv10"), // idx 4: category off, passes
        pt(1, 40, "Silver lv40"), // idx 5: category off, lv > 15
        pt(2, 0, "Village A"),    // idx 6: found
        pt(2, 0, "Village B"),    // idx 7: passes
      ],
    };
    const found = [0, 2, 6];
    const foundSet = new Set(found);
    const vis = { "chest-gold": true, "chest-silver": false, village: true };

    const c = countMarkers(D, vis, found, true, [5, 15]);
    // Per-category counts reflect filters even on disabled categories (Silver Chests shows 1/2).
    expect(c.byCat[0]).toEqual({ shown: 1, total: 4, filtered: true });
    expect(c.byCat[1]).toEqual({ shown: 1, total: 2, filtered: true });
    expect(c.byCat[2]).toEqual({ shown: 1, total: 2, filtered: true });

    // Enabled categories have 4 + 2 = 6 total points; idx 1 and idx 7 remain drawn (2 shown, 4 hidden total).
    expect(c.enabledTotal).toBe(6);
    expect(c.shown).toBe(2);
    expect(c.hiddenTotal).toBe(4);
    expect(c.hiddenByLevel).toBe(2); // idx 2 and idx 3
    expect(c.hiddenByFound).toBe(3); // idx 0, idx 2, idx 6

    // Point-level predicate agrees with countMarkers for every point.
    const drawn = D.points.filter((p, i) => vis[D.cats[p[0]]!.id as keyof typeof vis] && isMarkerPointVisible(p, i, foundSet, true, [5, 15]));
    expect(drawn.length).toBe(c.shown);
  });

  test("handles null marker data, empty points with category counts, and out-of-range category indices", () => {
    expect(countMarkers(null, null, [], false, [5, 50]).shown).toBe(0);
    const synthetic: Pick<MarkerData, "cats" | "points"> = {
      cats: [{ id: "poi", group: "POI", label: "Landmarks", icon: "x.webp", on: true, count: 12 }],
      points: [],
    };
    expect(countMarkers(synthetic, { poi: true }, [], false, [5, 15]).byCat[0]).toEqual({
      shown: 12,
      total: 12,
      filtered: false,
    });
    const stray: Pick<MarkerData, "cats" | "points"> = {
      cats: [{ id: "poi", group: "POI", label: "Landmarks", icon: "x.webp", on: true, count: 1 }],
      points: [pt(0, 0), pt(99, 20)],
    };
    expect(countMarkers(stray, { poi: true }, [], false, [5, 15]).shown).toBe(1);
  });
});

describe("filter UX English strings", () => {
  test("formats range, single level, category fraction, and plural hidden counts", () => {
    expect(t("admin.map.filterChestLevelRange", { min: 5, max: 15 })).toBe("Chest level 5–15");
    expect(t("admin.map.filterChestLevelSingle", { level: 20 })).toBe("Chest level 20");
    expect(t("admin.map.filterHiddenCount", { n: "264" })).toBe("264 hidden");
    expect(t("admin.map.catCountFiltered", { shown: "185", total: "449" })).toBe("185/449");
    expect(t("admin.map.filterFoundHidden", { count: 1 })).toBe("1 found hidden");
    expect(t("admin.map.filterFoundHidden", { count: 12 })).toBe("12 found hidden");
    expect(t("admin.map.markersHiddenNote", { count: 1 })).toBe("1 marker in enabled categories hidden by active filters.");
    expect(t("admin.map.markersHiddenNote", { count: 264 })).toBe("264 markers in enabled categories hidden by active filters.");
  });
});
