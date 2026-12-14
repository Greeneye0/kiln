// The Deck's fire heat (src/deck/Fire.tsx fireHeat / fireTarget), 0.2.0-dev.33.4: the top bar and Home both rendered into
// deckFire.heat, so whichever had rendered last set the fire's heat for both (the fire that flickered on the way back to
// Home, Deck checklist item 7). Now the bar owns `heat` and Home owns `home`; while Home is up its value is the one used.
import { describe, expect, test } from "bun:test";
import { fireHeat, fireTarget, deckFire } from "../src/deck/Fire";

type In = Pick<typeof deckFire, "play" | "heat" | "home">;
const away: In = { play: false, heat: "idle", home: null };

describe("fireHeat: one owner at a time", () => {
  test("away from Home the top bar's heat is the fire's", () => {
    expect(fireHeat({ ...away, heat: "embers" })).toBe("embers");
    expect(fireHeat({ ...away, heat: "unlit" })).toBe("unlit");
  });

  test("on Home Home's own heat wins over the bar's (the bar knows less: a profile being applied, Kiln installing)", () => {
    expect(fireHeat({ play: true, heat: "idle", home: "low" })).toBe("low");
    expect(fireHeat({ play: true, heat: "embers", home: "flare" })).toBe("flare");
  });

  test("the bar rendering alone while Home is up does not change the fire's heat", () => {
    const i: In = { play: true, heat: "idle", home: "low" };
    const before = fireHeat(i);
    // what the top bar's render does (DeckApp.tsx TopBar): it writes its own field, whatever the value
    for (const h of ["unlit", "flare", "embers", "idle", "low"] as const) {
      i.heat = h;
      expect(fireHeat(i)).toBe(before);
    }
  });

  test("Home still mounting or gone (no heat of its own, or play off): the bar's heat", () => {
    expect(fireHeat({ play: true, heat: "embers", home: null })).toBe("embers");
    expect(fireHeat({ play: false, heat: "embers", home: "low" })).toBe("embers");
  });
});

describe("fireTarget: the heat each word aims at", () => {
  const t = (heat: In["heat"], play: boolean, hot = false, home: In["home"] = null) =>
    fireTarget({ play, heat, home, hot, game: false });

  test("the words", () => {
    expect(t("flare", true)).toBe(1.75);
    expect(t("embers", false)).toBe(0.85);
    expect(t("low", true)).toBe(0.45);
    expect(t("unlit", true)).toBe(0.1);
    expect(t("unlit", false)).toBe(0.22);
  });

  test("idle: hotter while Play is focused, cooler on Home than away", () => {
    expect(t("idle", false)).toBe(0.8);
    expect(t("idle", true)).toBe(0.64);
    expect(t("idle", true, true)).toBe(0.98);
  });

  test("Home's word aims the fire while Home is up", () => {
    expect(t("idle", true, false, "low")).toBe(0.45);
    expect(t("idle", true, false, "flare")).toBe(1.75);
    expect(t("idle", false, false, "flare")).toBe(0.8);
  });
});
