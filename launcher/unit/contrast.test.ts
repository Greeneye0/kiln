// R15 (0.2.0-dev.33.12): Hearth Dusk's colours meet WCAG AA. The tokens are read from the stylesheets themselves
// (theme/tokens.css and ui/ui.css as the base, theme/newLook.css's `:root[data-look="new"]` block over them), so a later
// edit to a token is checked as it is written:
//   - every text token keeps 4.5:1 on every surface token and on the surfaces Hearth Dusk paints in its own rules
//     (cards, dialogs, menus, toasts, notices), WCAG 1.4.3;
//   - text on Hearth Dusk's filled buttons and selected pills keeps 4.5:1 over its whole gradient;
//   - what identifies a control or its state without words (the focus ring, status dots, the active underline, an empty
//     field's or an off switch's edge, a waiting step's edge) keeps 3:1 on every surface, WCAG 1.4.11.
// The hairlines (--k-line, --k-line-strong) only divide and decorate: not checked.
import { describe, expect, it } from "bun:test";
import { readFileSync } from "node:fs";

const read = (path: string) => readFileSync(new URL(path, import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
const NEW_LOOK = read("../src/theme/newLook.css");
const TOKENS = read("../src/theme/tokens.css");
const UI = read("../src/ui/ui.css");

type RGBA = [number, number, number, number];

/** A CSS colour (#rgb, #rgba, #rrggbb, #rrggbbaa, rgb(), rgba()) as 0-255 channels and 0-1 alpha; null: not a colour. */
export function parseColor(raw: string): RGBA | null {
  const v = raw.trim().toLowerCase();
  const hex = /^#([0-9a-f]{3,8})$/.exec(v)?.[1];
  if (hex) {
    const full = hex.length <= 4 ? [...hex].map((c) => c + c).join("") : hex;
    if (full.length !== 6 && full.length !== 8) return null;
    const n = (i: number) => parseInt(full.slice(i, i + 2), 16);
    return [n(0), n(2), n(4), full.length === 8 ? n(6) / 255 : 1];
  }
  const fn = /^rgba?\(([^)]*)\)$/.exec(v)?.[1];
  if (fn) {
    const parts = fn.split(/[\s,/]+/).filter(Boolean);
    if (parts.length < 3) return null;
    const channel = (p: string) => (p.endsWith("%") ? parseFloat(p) * 2.55 : parseFloat(p));
    const alpha = parts[3] === undefined ? 1 : parts[3].endsWith("%") ? parseFloat(parts[3]) / 100 : parseFloat(parts[3]);
    const out: RGBA = [channel(parts[0]), channel(parts[1]), channel(parts[2]), alpha];
    return out.some(Number.isNaN) ? null : out;
  }
  return null;
}

/** Every colour written in a declaration's value (a gradient's stops), in order. */
function colorsIn(value: string): RGBA[] {
  return [...value.matchAll(/#[0-9a-fA-F]{3,8}\b|rgba?\([^)]*\)/g)].map((m) => parseColor(m[0])).filter((c): c is RGBA => !!c);
}

/** `fg` (with its alpha) laid over the opaque `bg`. */
function over(fg: RGBA, bg: RGBA): RGBA {
  const a = fg[3];
  return [fg[0] * a + bg[0] * (1 - a), fg[1] * a + bg[1] * (1 - a), fg[2] * a + bg[2] * (1 - a), 1];
}

function luminance([r, g, b]: RGBA): number {
  const lin = (c: number) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
}

/** WCAG 2 contrast ratio of two opaque colours. */
export function contrast(a: RGBA, b: RGBA): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

/** The custom properties of the first rule whose selector is exactly `selector`. */
function customProps(css: string, selector: string): Map<string, string> {
  const rule = rules(css).find((r) => r.selectors.includes(selector));
  if (!rule) throw new Error(`no rule ${selector}`);
  return new Map([...rule.body.matchAll(/(--[\w-]+)\s*:\s*([^;]+);/g)].map((m) => [m[1], m[2].trim()]));
}

/** A selector list split at its top-level commas (not those inside :is(), :not(), ...), whitespace collapsed. */
function selectorList(list: string): string[] {
  const out: string[] = [];
  let depth = 0, cur = "";
  for (const ch of list) {
    if (ch === "(") depth++;
    else if (ch === ")") depth--;
    if (ch === "," && depth === 0) { out.push(cur); cur = ""; } else cur += ch;
  }
  out.push(cur);
  return out.map((x) => x.replace(/\s+/g, " ").trim()).filter(Boolean);
}

/** Every innermost rule: its selectors and its declarations. */
function rules(css: string): { selectors: string[]; body: string }[] {
  return [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].map((m) => ({ selectors: selectorList(m[1]), body: m[2] }));
}

/** A declaration of the first rule that has `selector` (and declares `prop`). */
function decl(css: string, selector: string, prop: string): string {
  for (const r of rules(css)) {
    if (!r.selectors.includes(selector)) continue;
    const m = new RegExp(`(?:^|[;\\s])${prop}\\s*:\\s*([^;]+);`).exec(r.body);
    if (m) return m[1].trim();
  }
  throw new Error(`no ${prop} in ${selector}`);
}

// Hearth Dusk's tokens: the base (tokens.css, ui.css's :root) with the look's own block over it
const base = new Map([...customProps(TOKENS, ":root"), ...customProps(UI, ":root")]);
const dusk = new Map([...base, ...customProps(NEW_LOOK, ':root[data-look="new"]')]);
const token = (name: string): RGBA => {
  const c = parseColor(dusk.get(name) ?? "");
  if (!c) throw new Error(`${name} is not a colour: ${dusk.get(name)}`);
  return c;
};

const BG0 = token("--k-bg-0");
/** Hearth Dusk's surfaces: the surface tokens and the backgrounds its own rules paint (a translucent one over bg-0,
 *  and over the darkest gradient stop of the card it sits on where that is what is behind it). */
const SURFACES: Record<string, RGBA> = (() => {
  const out: Record<string, RGBA> = {};
  for (const t of ["--k-bg-0", "--k-bg-1", "--k-bg-2", "--k-bg-3", "--k-well"]) out[t] = token(t);
  const paint = (label: string, selector: string, prop = "background") => {
    colorsIn(decl(NEW_LOOK, selector, prop)).forEach((c, i) => { out[`${label}[${i}]`] = over(c, BG0); });
  };
  paint("hearth card", ".k-d6-card");
  paint("card", ':root[data-look="new"] .k-card');
  paint("dialog", ':root[data-look="new"] .k-modal');
  paint("popover", ':root[data-look="new"] .k-popover');
  paint("toast", ':root[data-look="new"] .k-toast');
  paint("notice", ':root[data-look="new"] .k-strip');
  paint("banner", ':root[data-look="new"] .k-banner');
  paint("tools menu", ".k-nl-tools-menu");
  paint("palette", ".k-palette-dialog");
  paint("table", ':root[data-look="new"] .k-table');
  return out;
})();

/** Tokens used for words (`color: var(--k-…)` across the launcher's styles). */
const TEXT_TOKENS = [
  "--k-text-0", "--k-text-1", "--k-text-2", "--k-text-3",
  "--k-ember-300", "--k-ember-400", "--k-ember-500", "--k-gold-300", "--k-gold-400",
  "--k-ok", "--k-warn", "--k-err", "--k-info",
  "--k-ash-1h", "--k-bright", "--k-name", "--k-say", "--k-head",
];

/** Tokens that carry a control's identity or state without words. */
const NON_TEXT_TOKENS = ["--k-gold-400", "--k-ember-400", "--k-ember-500", "--k-ok", "--k-warn", "--k-err", "--k-info", "--k-rim-control"];

const ratio = (fg: RGBA, bg: RGBA) => contrast(over(fg, bg), bg);

describe("colour parsing", () => {
  it("reads hex and rgba colours, and lays a translucent one over its surface", () => {
    expect(parseColor("#fff")).toEqual([255, 255, 255, 1]);
    expect(parseColor("#ffbe8c42")).toEqual([255, 190, 140, 0x42 / 255]);
    expect(parseColor("rgba(255, 220, 187, 0.46)")).toEqual([255, 220, 187, 0.46]);
    expect(parseColor("linear-gradient(#000, #fff)")).toBeNull();
    expect(contrast([0, 0, 0, 1], [255, 255, 255, 1])).toBeCloseTo(21, 5);
    expect(over([255, 255, 255, 0.5], [0, 0, 0, 1])).toEqual([127.5, 127.5, 127.5, 1]);
  });

  it("finds Hearth Dusk's own surfaces in its stylesheet", () => {
    expect(Object.keys(SURFACES).length).toBeGreaterThanOrEqual(15);
    expect(dusk.get("--k-text-3")).toBe("#9d8c7f");
  });
});

describe("Hearth Dusk contrast (WCAG AA)", () => {
  it("every text token keeps 4.5:1 on every surface", () => {
    const fails: string[] = [];
    for (const t of TEXT_TOKENS) {
      for (const [name, bg] of Object.entries(SURFACES)) {
        const r = ratio(token(t), bg);
        if (r < 4.5) fails.push(`${t} on ${name}: ${r.toFixed(2)}:1`);
      }
    }
    expect(fails).toEqual([]);
  });

  it("text on filled buttons and selected pills keeps 4.5:1 over the whole fill", () => {
    const fills: [string, string][] = [
      [':root[data-look="new"] .k-btn-danger-fill', "background"],
      [':root[data-look="new"] .k-btn-primary', "background"],
      [".k-d6-play", "background"],
      [".k-nl-head-play", "background"],
      [':root[data-look="new"] .k-navb.on', "background"],
      [".k-nl-tools-btn.on", "background"],
      [".k-d6-profile-seg.on", "background"],
      [':root[data-look="new"] .k-st-sec.on', "background"],
      [':root[data-look="new"] .k-stab-sub.on', "background"],
    ];
    const fails: string[] = [];
    for (const [selector, prop] of fills) {
      const raw = decl(NEW_LOOK, selector, "color");
      const text = /^var\((--[\w-]+)\)$/.exec(raw) ? token(/^var\((--[\w-]+)\)$/.exec(raw)![1]) : parseColor(raw);
      if (!text) throw new Error(`${selector}: color ${raw}`);
      const stops = colorsIn(decl(NEW_LOOK, selector, prop));
      expect(stops.length, selector).toBeGreaterThan(0);
      for (const stop of stops) {
        const bg = over(stop, BG0);
        const r = contrast(over(text, bg), bg);
        if (r < 4.5) fails.push(`${selector}: ${raw} on ${stop.join(",")}: ${r.toFixed(2)}:1`);
      }
    }
    expect(fails).toEqual([]);
    // the brief's numbers for the danger fill: 4.89:1 and 6.49:1 at its two ends
    const danger = colorsIn(decl(NEW_LOOK, ':root[data-look="new"] .k-btn-danger-fill', "background")).map((c) => contrast(parseColor("#fff6f2")!, c));
    expect(danger).toHaveLength(2);
    expect(danger[0]).toBeCloseTo(4.89, 1);
    expect(danger[1]).toBeCloseTo(6.49, 1);
  });

  it("Add on the mods card (33.16 HTR): its dark words keep 4.5:1 on every ember stop, at rest, hovered and pressed", () => {
    // the fill names the ember tokens, so a stop is a token's colour or one written out
    const stopsOf = (value: string): RGBA[] => [...value.matchAll(/var\((--[\w-]+)\)|#[0-9a-fA-F]{3,8}\b|rgba?\([^)]*\)/g)]
      .map((m) => (m[1] ? token(m[1]) : parseColor(m[0]))).filter((c): c is RGBA => !!c);
    const ADD = ':root[data-look="new"] .k-d6-tool-btn.k-d6-add';
    // at rest and hovered (the tool buttons' own hover turns words ivory: Add's keeps them dark; a press is hovered too)
    expect(decl(NEW_LOOK, ADD, "color")).toBe("var(--k-text-on-ember)");
    expect(decl(NEW_LOOK, ADD + ":hover:not(:disabled)", "color")).toBe("var(--k-text-on-ember)");
    const ink = token("--k-text-on-ember");
    const seen: Record<string, number[]> = {};
    for (const [name, state] of [["rest", ""], ["hover", ":hover:not(:disabled)"], ["active", ":active:not(:disabled)"]]) {
      const stops = stopsOf(decl(NEW_LOOK, ADD + state, "background"));
      expect(stops.length, name).toBeGreaterThan(0);
      seen[name] = stops.map((s) => contrast(ink, over(s, BG0)));
    }
    const fails = Object.entries(seen).flatMap(([name, rs]) => rs.filter((r) => r < 4.5).map((r) => `${name}: ${r.toFixed(2)}:1`));
    expect(fails).toEqual([]);
    // newLook.css's numbers: 8.65:1 on --k-ember-400, 6.66:1 on --k-ember-500; ivory words there would be 2.0:1
    expect(seen.rest[0]).toBeCloseTo(8.65, 1);
    expect(seen.rest[1]).toBeCloseTo(6.66, 1);
    expect(contrast(parseColor("#fff7eb")!, token("--k-ember-400"))).toBeLessThan(4.5);
    // the keyboard's ring is the launcher's gold (3:1 on every surface, checked below)
    expect(decl(NEW_LOOK, ADD + ":focus-visible", "outline")).toContain("var(--k-gold-400)");
    // Classic's Add mods: an ember link (base.css), its words 7.5:1 and more on every Classic surface, hovered brighter
    const BASE_CSS = read("../src/theme/base.css");
    const classic = (name: string) => parseColor(base.get(name) ?? "")!;
    expect(decl(BASE_CSS, ".k-mods-bar .k-link.k-mods-add", "color")).toBe("var(--k-ember-400)");
    expect(decl(BASE_CSS, ".k-mods-bar .k-link.k-mods-add:hover:not(:disabled)", "color")).toBe("var(--k-ember-300)");
    const low = Math.min(...["--k-bg-0", "--k-bg-1", "--k-bg-2", "--k-bg-3", "--k-well"].map((s) => contrast(classic("--k-ember-400"), classic(s))));
    expect(low).toBeCloseTo(7.49, 1);
    // the festive season's accent (festive.css on .k-app, to 7 January) deepens --k-ember-400/500 in both looks: Add's dark
    // words keep 4.5:1 on every stop of every state there too (5.38:1 at the lowest), and so does Classic's ember link
    const fest = customProps(read("../src/theme/festive.css"), '.k-app[data-theme="festive"]');
    const festive = (look: Map<string, string>, name: string) => parseColor(fest.get(name) ?? look.get(name) ?? "")!;
    const festFails: string[] = [];
    let festLow = Infinity;
    for (const [name, state] of [["rest", ""], ["hover", ":hover:not(:disabled)"], ["active", ":active:not(:disabled)"]]) {
      const stops = [...decl(NEW_LOOK, ADD + state, "background").matchAll(/var\((--[\w-]+)\)/g)].map((m) => m[1]);
      expect(stops.length, name).toBeGreaterThan(0);
      for (const stop of stops) {
        const r = contrast(ink, festive(dusk, stop));
        festLow = Math.min(festLow, r);
        if (r < 4.5) festFails.push(`${name} ${stop}: ${r.toFixed(2)}:1`);
      }
    }
    expect(festFails).toEqual([]);
    expect(festLow).toBeCloseTo(5.38, 1);
    const festClassic = Math.min(...["--k-bg-0", "--k-bg-1", "--k-bg-2", "--k-bg-3", "--k-well"].map((s) => contrast(festive(base, "--k-ember-400"), festive(base, s))));
    expect(festClassic).toBeGreaterThanOrEqual(4.5);
    // switched off (a browser with neither the file picker nor Nexus): the quiet tool button, no ember, its ivory words
    // dimmed like the other tool buttons' (0.45) and still 3:1 and more on the card (a dim ember would be 2.2:1)
    const OFF = ADD + ":disabled";
    expect(decl(NEW_LOOK, OFF, "background")).not.toContain("--k-ember");
    expect(decl(NEW_LOOK, OFF, "color")).toBe(decl(NEW_LOOK, ".k-d6-tool-btn", "color"));
    const dim = Number(decl(NEW_LOOK, ".k-d6-tool-btn:disabled", "opacity"));
    expect(dim).toBe(0.45);
    const words = parseColor(decl(NEW_LOOK, OFF, "color"))!;
    const fills = colorsIn(decl(NEW_LOOK, OFF, "background"));
    const offLow = Math.min(...Object.entries(SURFACES).filter(([k]) => k.startsWith("hearth card")).flatMap(([, card]) =>
      fills.map((f) => contrast(over([...words.slice(0, 3), dim] as RGBA, card), over([...over(f, card).slice(0, 3), dim] as RGBA, card)))));
    expect(offLow).toBeGreaterThanOrEqual(3);
  });

  it("text on ember fills (--k-text-on-ember) keeps 4.5:1", () => {
    for (const fill of ["--k-ember-300", "--k-ember-400", "--k-ember-500", "--k-gold-300", "--k-gold-400"]) {
      expect(contrast(token("--k-text-on-ember"), token(fill)), fill).toBeGreaterThanOrEqual(4.5);
    }
  });

  it("focus rings, status marks, active underlines and control edges keep 3:1 on every surface", () => {
    const fails: string[] = [];
    for (const t of NON_TEXT_TOKENS) {
      for (const [name, bg] of Object.entries(SURFACES)) {
        const r = ratio(token(t), bg);
        if (r < 3) fails.push(`${t} on ${name}: ${r.toFixed(2)}:1`);
      }
    }
    // a waiting step's edge (ui.css), the same in both looks
    const pip = /inset 0 0 0 1px (rgba\([^)]*\))/.exec(decl(UI, ".k-step::after", "box-shadow"))?.[1];
    expect(pip).toBeTruthy();
    for (const [name, bg] of Object.entries(SURFACES)) {
      const r = ratio(parseColor(pip!)!, bg);
      if (r < 3) fails.push(`step edge on ${name}: ${r.toFixed(2)}:1`);
    }
    expect(fails).toEqual([]);
  });

  it("an empty field and an off switch draw the control edge in Hearth Dusk", () => {
    const edge = rules(NEW_LOOK).find((r) => r.selectors.some((x) => x.includes(".k-toggle input:not(:checked) + .k-toggle-track")));
    expect(edge?.body).toContain("var(--k-rim-control)");
    expect(edge?.selectors.some((x) => x.includes(":is(.k-input, .k-select, .k-textarea)"))).toBe(true);
  });
});
