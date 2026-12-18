// 0.2.0-dev.33.12 Launcher Refresh, Round 2 Lane B: the Command Palette's matching, Recent and shortcut hygiene (O4,
// O5), Hearth Dusk's row density (R16) and the profile switch ask (R12/O4).
import { beforeEach, describe, expect, test } from "bun:test";

const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};

const { fold, matchTitle, queryTokens, splitHits } = await import("../src/shell/paletteMatch");
const { clearRecent, pushRecent, readRecent, RECENT_KEY } = await import("../src/shell/paletteRecent");
const { isEditableTarget, paletteShortcut } = await import("../src/shell/hotkeys");
const { COMPACT_BELOW, DENSITY_KEY, densityFor, setDensity, storedDensity } = await import("../src/pages/mods/density");
const { savesSwap, swapQuestion, swapResult } = await import("../src/shell/profileSwap");

const marked = (title: string, q: string) => {
  const m = matchTitle(title, "", queryTokens(q));
  return m ? splitHits(title, m.ranges).filter((p) => p.hit).map((p) => p.text) : null;
};

describe("palette matching", () => {
  test("accents and case fold both ways", () => {
    expect(matchTitle("Café Mods", "", queryTokens("cafe"))).not.toBeNull();
    expect(matchTitle("Cafe Mods", "", queryTokens("CAFÉ"))).not.toBeNull();
    expect(marked("Über Loot", "uber")).toEqual(["Über"]);
  });

  test("fold keeps where each unit came from", () => {
    const f = fold("Ⅻé");
    // Ⅻ (one unit) folds to "xii" (three); é to "e"
    expect(f.text).toBe("xiie");
    expect(f.from).toEqual([[0, 1], [0, 1], [0, 1], [1, 2]]);
  });

  test("prefix beats word start beats substring beats subsequence", () => {
    const score = (title: string, q: string) => matchTitle(title, "", queryTokens(q))?.score ?? 0;
    expect(score("Logs", "log")).toBeGreaterThan(score("Open logs folder", "log"));
    expect(score("Open logs folder", "log")).toBeGreaterThan(score("Catalog", "log"));
    expect(score("Catalog", "log")).toBeGreaterThan(score("Load order glow", "log"));
  });

  test("word initials and subsequence", () => {
    expect(marked("Check for updates", "cfu")).toEqual(["C", "f", "u"]);
    expect(marked("Doctor", "dtr")).toEqual(["D", "t", "r"]);
    expect(marked("Doctor", "xyz")).toBeNull();
  });

  test("every token must match; extra words come from the haystack", () => {
    expect(matchTitle("Ledger", "Turn on", queryTokens("turn on ledger"))).not.toBeNull();
    expect(matchTitle("Ledger", "kiln · ledger", queryTokens("turn ledger"))).toBeNull();
    // haystack-only hits never mark the title
    expect(matchTitle("Ledger", "Turn on", queryTokens("turn"))?.ranges).toEqual([]);
  });

  test("CJK matches by substring only, never as a subsequence", () => {
    expect(marked("モッドを更新", "更新")).toEqual(["更新"]);
    expect(marked("モッドを更新", "モ更")).toBeNull();
    expect(marked("设置 页面", "页面")).toEqual(["页面"]);
  });

  test("an empty query matches everything with no marks", () => {
    expect(matchTitle("Anything", "", queryTokens("   "))).toEqual({ score: 1, ranges: [] });
  });

  test("ranges merge and map back through folding", () => {
    expect(marked("Ééé update", "eee")).toEqual(["Ééé"]);
    expect(splitHits("abcdef", [[1, 3], [3, 4]])).toEqual([
      { text: "a", hit: false }, { text: "bc", hit: true }, { text: "d", hit: true }, { text: "ef", hit: false },
    ]);
  });
});

describe("palette Recent", () => {
  beforeEach(() => clearRecent());

  test("keeps the last five ids, newest first, without repeats", () => {
    for (const id of ["a", "b", "c", "d", "e", "f"]) pushRecent(id);
    expect(readRecent()).toEqual(["f", "e", "d", "c", "b"]);
    pushRecent("c");
    expect(readRecent()).toEqual(["c", "f", "e", "d", "b"]);
  });

  test("stores ids only and survives junk", () => {
    pushRecent("page:logs");
    expect(JSON.parse(localStorage.getItem(RECENT_KEY)!)).toEqual(["page:logs"]);
    localStorage.setItem(RECENT_KEY, "{not json");
    expect(readRecent()).toEqual([]);
    localStorage.setItem(RECENT_KEY, JSON.stringify(["ok", 3, null, "fine"]));
    expect(readRecent()).toEqual(["ok", "fine"]);
    clearRecent();
    expect(localStorage.getItem(RECENT_KEY)).toBeNull();
  });
});

describe("palette shortcuts (O5)", () => {
  const el = (tagName: string, extra: Record<string, unknown> = {}) => ({ tagName, isContentEditable: false, closest: () => null, ...extra });
  const key = (k: Partial<Parameters<typeof paletteShortcut>[0]>) => ({
    key: "k", code: "KeyK", ctrlKey: true, metaKey: false, altKey: false, shiftKey: false,
    isComposing: false, repeat: false, defaultPrevented: false, target: el("BODY") as unknown as EventTarget, ...k,
  });

  test("Ctrl+K or ⌘K alone opens; extra modifiers never do", () => {
    expect(paletteShortcut(key({}), false)).toBe("mod-k");
    expect(paletteShortcut(key({ ctrlKey: false, metaKey: true }), false)).toBe("mod-k");
    expect(paletteShortcut(key({ shiftKey: true }), false)).toBeNull();
    expect(paletteShortcut(key({ altKey: true }), false)).toBeNull();
    expect(paletteShortcut(key({ metaKey: true }), false)).toBeNull();
    // a non-Latin layout still has the K key
    expect(paletteShortcut(key({ key: "л" }), false)).toBe("mod-k");
  });

  test("never while composing, on auto-repeat or after a handler took the key", () => {
    expect(paletteShortcut(key({ isComposing: true }), true)).toBeNull();
    expect(paletteShortcut(key({ repeat: true }), true)).toBeNull();
    expect(paletteShortcut(key({ defaultPrevented: true }), true)).toBeNull();
    expect(paletteShortcut(key({ key: "Process" }), true)).toBeNull();
  });

  test("never in text fields, selects or contenteditable outside the palette", () => {
    for (const t of [el("INPUT"), el("TEXTAREA"), el("SELECT"), el("DIV", { isContentEditable: true })]) {
      expect(paletteShortcut(key({ target: t as unknown as EventTarget }), true)).toBeNull();
      expect(paletteShortcut(key({ key: "/", code: "Slash", ctrlKey: false, target: t as unknown as EventTarget }), true)).toBeNull();
    }
    expect(isEditableTarget(el("BUTTON") as unknown as EventTarget)).toBe(false);
    expect(isEditableTarget(null)).toBe(false);
  });

  test("Ctrl+K inside the palette's own field closes it; / there is just typing", () => {
    const inPalette = el("INPUT", { closest: (s: string) => (s.includes("command-palette") ? {} : null) }) as unknown as EventTarget;
    expect(paletteShortcut(key({ target: inPalette }), true)).toBe("mod-k");
    expect(paletteShortcut(key({ key: "/", code: "Slash", ctrlKey: false, target: inPalette }), true)).toBeNull();
  });

  test("/ opens only in Hearth Dusk and only bare (Shift allowed for layouts that need it)", () => {
    const slash = (k: Partial<Parameters<typeof paletteShortcut>[0]> = {}) => key({ key: "/", code: "Slash", ctrlKey: false, ...k });
    expect(paletteShortcut(slash(), true)).toBe("slash");
    expect(paletteShortcut(slash({ shiftKey: true, code: "Digit7" }), true)).toBe("slash");
    expect(paletteShortcut(slash(), false)).toBeNull();
    expect(paletteShortcut(slash({ ctrlKey: true }), true)).toBeNull();
    expect(paletteShortcut(slash({ altKey: true }), true)).toBeNull();
  });
});

describe("mod row density (R16)", () => {
  beforeEach(() => setDensity(null));

  test("a pick wins; without one a short window gets compact rows", () => {
    expect(densityFor(null, COMPACT_BELOW - 1)).toBe("compact");
    expect(densityFor(null, COMPACT_BELOW)).toBe("comfortable");
    expect(densityFor("comfortable", 500)).toBe("comfortable");
    expect(densityFor("compact", 1400)).toBe("compact");
  });

  test("the pick is kept, and cleared back to following the window", () => {
    expect(storedDensity()).toBeNull();
    setDensity("compact");
    expect(localStorage.getItem(DENSITY_KEY)).toBe("compact");
    expect(storedDensity()).toBe("compact");
    localStorage.setItem(DENSITY_KEY, "huge");
    expect(storedDensity()).toBeNull();
    setDensity(null);
    expect(localStorage.getItem(DENSITY_KEY)).toBeNull();
  });
});

describe("profile switch ask (R12/O4)", () => {
  const t = ((k: string, a?: Record<string, unknown>) => (a ? `${k}${JSON.stringify(a)}` : k)) as unknown as Parameters<typeof swapQuestion>[0];

  test("asks when the target or the current profile has its own saves", () => {
    expect(savesSwap({ isolatedSaves: true }, { isolatedSaves: false })).toBe("own");
    expect(savesSwap({ isolatedSaves: true }, { isolatedSaves: true })).toBe("own");
    expect(savesSwap({ isolatedSaves: false }, { isolatedSaves: true })).toBe("shared");
    expect(savesSwap({}, null)).toBeNull();
    expect(savesSwap({ isolatedSaves: false }, { isolatedSaves: false })).toBeNull();
  });

  test("the question and the result say what moves and that a backup comes first", () => {
    expect(swapQuestion(t, "own", "Ember run")).toBe("newLook.profiles.askOwn");
    expect(swapQuestion(t, "shared", "Ember run")).toBe('newLook.profiles.askShared{"current":"Ember run"}');
    expect(swapQuestion(t, "shared", null)).toBe("newLook.profiles.askSharedNone");
    expect(swapResult(t, "own", "Hardcore", "Ember run")).toBe('newLook.profiles.swappedOwn{"name":"Hardcore"}');
    expect(swapResult(t, "shared", "Default", "Hardcore")).toBe('newLook.profiles.swappedShared{"previous":"Hardcore"}');
    expect(swapResult(t, "shared", "Default", null)).toBe("newLook.profiles.swappedSharedNone");
  });
});
