import { afterEach, beforeEach, describe, expect, it } from "bun:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { languages, registerLocaleLoader, resetLocalesForTests, resolveLanguage, ensureLanguage, setLanguage, t } from "../src/i18n";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { readFileSync } from "node:fs";
import type { ReactElement } from "react";
import { KILN_EASE, glimmerProps } from "../src/ui/motion";
import { KILN_ARCH_GRAIN, KilnArch } from "../src/ui/KilnArch";
import {
  NEW_LOOK_DEFAULT, applyLookAttribute, hearthMotionOf, lookChoice, lookOf, mirrorValue, parseMirror, storedNewLook,
} from "../src/shell/newLook";
import { useCommandPalette } from "../src/shell/CommandPalette";
import { LookPicker } from "../src/components/LookPicker";
import { NewLookWelcome } from "../src/components/NewLookWelcome";
import type { LauncherSettings } from "../src/api/commands";

beforeEach(() => {
  resetLocalesForTests();
  setLanguage("en");
  useCommandPalette.setState({ open: false });
});

afterEach(() => {
  resetLocalesForTests();
  setLanguage("en");
  useCommandPalette.setState({ open: false });
});

describe("lazy locale loading", () => {
  it("lists lazy locales before loading and loads only the requested locale on demand", async () => {
    let loadedDe = 0;
    let loadedJa = 0;
    registerLocaleLoader("de", async () => {
      loadedDe++;
      return { default: { language: { name: "Deutsch" }, nav: { play: "Spielen" } } };
    });
    registerLocaleLoader("ja", async () => {
      loadedJa++;
      return { default: { language: { name: "日本語" }, nav: { play: "プレイ" } } };
    });

    expect(languages().map((l) => [l.tag, l.name])).toContainEqual(["de", "Deutsch"]);
    expect(languages().map((l) => [l.tag, l.name])).toContainEqual(["ja", "日本語"]);
    expect(resolveLanguage("system", ["de-DE", "en-US"])).toBe("de-de");
    expect(loadedDe).toBe(0);
    expect(loadedJa).toBe(0);

    await ensureLanguage("de");
    setLanguage("de");
    expect(loadedDe).toBe(1);
    expect(loadedJa).toBe(0);
    expect(t("nav.play")).toBe("Spielen");
  });
});

describe("new look opt-in & motion", () => {
  it("uses the frostdev.io/kiln easing curve and glimmer attributes", () => {
    expect(KILN_EASE).toBe("cubic-bezier(.2, .78, .2, 1)");
    expect(glimmerProps(true)).toHaveProperty("data-glimmer", "");
    expect(glimmerProps(false)).toEqual({});
  });

  it("toggles command palette state cleanly", () => {
    expect(useCommandPalette.getState().open).toBe(false);
    useCommandPalette.getState().toggle();
    expect(useCommandPalette.getState().open).toBe(true);
    useCommandPalette.getState().setOpen(false);
    expect(useCommandPalette.getState().open).toBe(false);
  });

  it("sets and removes data-look attribute safely when document is absent or present", () => {
    expect(() => applyLookAttribute(true)).not.toThrow();
    expect(() => applyLookAttribute(false)).not.toThrow();
  });

  it("renders KilnArch cleanly across lit and unlit heat states without WebGL", () => {
    const idleHtml = renderToStaticMarkup(createElement(KilnArch, { heat: "idle" }));
    const unlitHtml = renderToStaticMarkup(createElement(KilnArch, { heat: "unlit" }));
    expect(idleHtml).toContain("k-d6-arch heat-idle");
    expect(idleHtml).toContain('data-pose="idle"');
    expect(unlitHtml).toContain("k-d6-arch heat-unlit");
    // (33.12 R3) the embers are always there, shown by the pose (unit/kiln-arch.test.ts holds the poses)
    expect(unlitHtml).toContain('data-pose="unlit"');
  });
});

// (0.2.0-dev.33.12) Hearth Dusk is the default for a player who never chose; an explicit Classic is kept.
describe("the look: never chose, Hearth Dusk, Classic", () => {
  const base: LauncherSettings = { steamRoots: [], defaultGameId: null, allowHttpModpacks: false, savesKeep: 10, updateCheck: true };

  it("defaults to Hearth Dusk only for a player who never chose", () => {
    expect(NEW_LOOK_DEFAULT).toBe(true);
    expect(lookChoice(base)).toBeNull();
    expect(lookChoice({ ...base, newLook: null })).toBeNull();
    expect(lookChoice({ ...base, newLook: "yes" as never })).toBeNull();
    expect(lookChoice({ ...base, newLook: false })).toBe(false);
    expect(lookChoice({ ...base, newLook: true })).toBe(true);
    expect(lookOf(null)).toBe(true);
    expect(lookOf(false)).toBe(false);
    expect(lookOf(true)).toBe(true);
  });

  it("mirrors the choice for the first paint as 1 / 0 / absent, so Classic never flashes and never chose follows the default", () => {
    expect(mirrorValue(true)).toBe("1");
    expect(mirrorValue(false)).toBe("0");
    expect(mirrorValue(null)).toBeNull();
    expect(parseMirror("1")).toBe(true);
    expect(parseMirror("0")).toBe(false);
    expect(parseMirror(null)).toBeNull();
    expect(parseMirror("true")).toBeNull();
    // no window, no storage: the release default. Bun runs every file in one process, in an order that differs between
    // machines, and other files leave a fake localStorage (holding a choice) or location behind: hide them here.
    const g = globalThis as { localStorage?: unknown; location?: unknown };
    const left = (["localStorage", "location"] as const).map((k) => [k, Object.getOwnPropertyDescriptor(g, k)] as const);
    for (const [k] of left) Object.defineProperty(g, k, { configurable: true, writable: true, value: undefined });
    try {
      expect(storedNewLook()).toBe(NEW_LOOK_DEFAULT);
    } finally {
      for (const [k, d] of left) if (d) Object.defineProperty(g, k, d); else delete g[k];
    }
  });

  it("keeps Animated hearth on unless the player turned it off", () => {
    expect(hearthMotionOf(undefined)).toBe(true);
    expect(hearthMotionOf(base)).toBe(true);
    expect(hearthMotionOf({ ...base, hearthMotion: null })).toBe(true);
    expect(hearthMotionOf({ ...base, hearthMotion: false })).toBe(false);
  });

  it("never asks Hearth Dusk for WebGL: the fire switch is Classic's alone", () => {
    const src = readFileSync(new URL("../src/shell/newLook.ts", import.meta.url), "utf8");
    expect(src).toContain("if (newLook || !info.isFetched");
    expect(src).not.toContain("newLookWebgl");
  });
});

const withSettings = (settings: LauncherSettings | null, el: ReactElement) => {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  if (settings) qc.setQueryData(["app_settings"], settings);
  return renderToStaticMarkup(createElement(QueryClientProvider, { client: qc }, el));
};

describe("the look picker and the welcome card", () => {
  const base: LauncherSettings = { steamRoots: [], defaultGameId: null, allowHttpModpacks: false, savesKeep: 10, updateCheck: true };

  it("shows the two looks as a radio group with drawings, the current one checked", () => {
    const classic = withSettings({ ...base, newLook: false }, createElement(LookPicker));
    expect(classic).toContain('role="radiogroup"');
    expect(classic).toContain('aria-label="Look"');
    expect(classic.match(/role="radio"/g)).toHaveLength(2);
    expect(classic).toContain("Hearth Dusk");
    expect(classic).toContain("Classic Hearth");
    expect(classic.match(/<svg class="k-look-art"/g)).toHaveLength(2);
    expect(classic).toMatch(/aria-checked="true"[^>]*data-look-card="classic"/);
    expect(classic).toMatch(/aria-checked="false"[^>]*data-look-card="dusk"/);
    // the desktop: one tab stop, the checked card
    expect(classic).toMatch(/data-look-card="classic" tabindex="0"/);
    expect(classic).toMatch(/data-look-card="dusk" tabindex="-1"/);
    // never chose: Hearth Dusk, the default, is the checked one
    const fresh = withSettings(base, createElement(LookPicker));
    expect(fresh).toMatch(/aria-checked="true"[^>]*data-look-card="dusk"/);
  });

  it("on the Deck both cards are D-pad stops with an A hint", () => {
    const deck = withSettings({ ...base, newLook: true }, createElement(LookPicker, { variant: "deck" }));
    expect(deck).toContain('data-deck-id="set-look-dusk"');
    expect(deck).toContain('data-deck-id="set-look-classic"');
    expect(deck).not.toContain('tabindex="-1"');
    expect(deck).toContain('data-deck-a="Use"');
    // a bare "deck" class would pick up the Deck root's position: fixed; inset: 0 (deck.css)
    expect(deck).toContain('class="k-look-picker k-look-picker-deck"');
    expect(deck).not.toMatch(/class="(?:[^"]*\s)?deck[\s"]/);
  });

  it("welcomes only a player who never chose and has not answered", () => {
    const card = withSettings(base, createElement(NewLookWelcome));
    expect(card).toContain("Kiln has a new look.");
    expect(card).toContain("Keep it");
    expect(card).toContain("Use Classic");
    expect(withSettings({ ...base, newLookIntroSeen: true }, createElement(NewLookWelcome))).toBe("");
    expect(withSettings({ ...base, newLook: true }, createElement(NewLookWelcome))).toBe("");
    expect(withSettings({ ...base, newLook: false }, createElement(NewLookWelcome))).toBe("");
    // settings not loaded yet: nothing (no card that vanishes a moment later)
    expect(withSettings(null, createElement(NewLookWelcome))).toBe("");
  });
});

// 33.12 B2 and the CPU runners' slow Play page: no live SVG filter, no group layers per spark, no re-render per Play render.
// (33.12 R3: the embers became two pre-drawn tiles; unit/kiln-arch.test.ts covers the rest.)
describe("KilnArch draws cheaply", () => {
  it("has no feTurbulence or SVG filter, only a baked grain tile", () => {
    const html = renderToStaticMarkup(createElement(KilnArch, { heat: "idle" }));
    expect(html).not.toContain("feTurbulence");
    expect(html).not.toContain("<filter");
    expect(html).not.toMatch(/ filter="/);
    expect(html).toContain("k-d6-arch-grain");
    expect(KILN_ARCH_GRAIN.startsWith("data:image/png;base64,")).toBe(true);
    expect(KILN_ARCH_GRAIN.length).toBeLessThan(4096);
  });

  it("is memoized: a parent re-render with the same heat does not redraw it", () => {
    expect((KilnArch as unknown as { $$typeof: symbol }).$$typeof).toBe(Symbol.for("react.memo"));
  });
});
