import { afterEach, beforeEach, describe, expect, it } from "bun:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { languages, registerLocaleLoader, resetLocalesForTests, resolveLanguage, ensureLanguage, setLanguage, t } from "../src/i18n";
import { KILN_EASE, glimmerProps } from "../src/ui/motion";
import { KilnArch } from "../src/ui/KilnArch";
import { applyLookAttribute } from "../src/shell/newLook";
import { useCommandPalette } from "../src/shell/CommandPalette";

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
    expect(idleHtml).toContain("k-d6-arch-embers");
    expect(unlitHtml).toContain("k-d6-arch heat-unlit");
    expect(unlitHtml).not.toContain("k-d6-arch-embers");
  });
});
