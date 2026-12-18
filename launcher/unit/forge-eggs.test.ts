// (0.2.0-dev.33.12 Round 4) Hearth Dusk's forge eggs (shell/forgeEggs.ts): the detectors behind them (E1/E5's click
// bursts, E3's key chord with an interruption, E4's streak at 5 and 10, E6's L3 + R3 chord window), E2's hidden palette
// commands (never for an empty or partial query; exact English or the player's language), the palette's tip, the
// maker's build date, the English copy, and the stylesheet's promises (no infinite animation, stops and reduced motion).
import { describe, expect, it } from "bun:test";
import { readFileSync } from "node:fs";
import {
  BurstWindow, ChordDetector, EGGS, FORGE_CHORD, FORGE_COMMANDS, KeySequence, PALETTE_EGG_TIP, PALETTE_TIPS, StreakCounter,
  buildDateOf, cancelForgeEggs, eggsOn, matchForgeCommand, paletteTip, useForgeEggs,
} from "../src/shell/forgeEggs";
import { FX_MAX_MS, FX_POOL_MAX, cascade, glint, puff, ring, shower, steam } from "../src/ui/forgeFx";

const en = JSON.parse(readFileSync(new URL("../src/i18n/en.json", import.meta.url), "utf8"));
const css = readFileSync(new URL("../src/theme/newLook-eggs.css", import.meta.url), "utf8");
const main = readFileSync(new URL("../src/main.tsx", import.meta.url), "utf8");
const at = (path: string) => path.split(".").reduce<unknown>((o, k) => (o as Record<string, unknown> | undefined)?.[k], en);

describe("E1 / E5: the click burst", () => {
  it("counts hits within a rolling window", () => {
    const b = new BurstWindow(3000);
    expect([0, 400, 800, 1200, 1600].map((t) => b.hit(t))).toEqual([1, 2, 3, 4, 5]);
    // the first hit (at 0) left the window at 3000
    expect(b.hit(3000)).toBe(5);
    expect(b.hit(3100)).toBe(6);
  });
  it("starts over after a pause or a reset", () => {
    const b = new BurstWindow(3000);
    b.hit(0); b.hit(500); b.hit(900);
    expect(b.hit(5000)).toBe(1);
    b.reset();
    expect(b.hit(5100)).toBe(1);
  });
  it("lights the Masterwork Flame on the 7th click and the maker's mark on the 5th, within 3 s", () => {
    expect(EGGS.masterworkClicks).toBe(7);
    expect(EGGS.stokeSteps).toBe(4);
    expect(EGGS.stokeWindowMs).toBe(3000);
    expect(EGGS.masterworkMs).toBeLessThanOrEqual(12_000);
    expect(EGGS.makerClicks).toBe(5);
    expect(EGGS.makerWindowMs).toBe(3000);
    const b = new BurstWindow(EGGS.stokeWindowMs);
    let n = 0;
    for (let i = 0; i < 7; i++) n = b.hit(i * 380);
    expect(n).toBe(EGGS.masterworkClicks);
  });
});

describe("E3: the forge chord", () => {
  const press = (s: KeySequence, codes: readonly string[]) => codes.map((c) => s.push(c));

  it("completes on the last key of ↑↑↓↓←→←→ B A (KeyboardEvent.code)", () => {
    const s = new KeySequence(FORGE_CHORD);
    const r = press(s, FORGE_CHORD);
    expect(r.slice(0, -1).every((x) => !x)).toBe(true);
    expect(r.at(-1)).toBe(true);
  });
  it("an interruption breaks it; it starts over from the beginning", () => {
    const s = new KeySequence(FORGE_CHORD);
    press(s, FORGE_CHORD.slice(0, 5));
    expect(s.push("KeyX")).toBe(false);
    expect(press(s, FORGE_CHORD.slice(5)).some(Boolean)).toBe(false);
    expect(press(s, FORGE_CHORD).at(-1)).toBe(true);
  });
  it("a reset (a text field, a dialog, a modifier) forgets the keys so far", () => {
    const s = new KeySequence(FORGE_CHORD);
    press(s, FORGE_CHORD.slice(0, 9));
    s.reset();
    expect(s.push("KeyA")).toBe(false);
  });
  it("extra keys before it do not matter, and it fires once per chord", () => {
    const s = new KeySequence(FORGE_CHORD);
    press(s, ["ArrowUp", "ArrowUp", "ArrowUp"]);
    expect(press(s, FORGE_CHORD.slice(1)).at(-1)).toBe(true);
    expect(s.push("KeyA")).toBe(false);
  });
});

describe("E4: the forge streak", () => {
  it("glints once at 5 mods within 6 s, and says so at 10, then starts over", () => {
    const s = new StreakCounter();
    const r = [0, 500, 1000, 1500].map((t) => s.add(1, t));
    expect(r.some((x) => x.glint)).toBe(false);
    const fifth = s.add(1, 2000);
    expect(fifth).toEqual({ count: 5, glint: true, whisper: null });
    expect(s.add(1, 2200).glint).toBe(false);
    for (let i = 0; i < 3; i++) s.add(1, 2400 + i * 100);
    const tenth = s.add(1, 2800);
    expect(tenth.count).toBe(10);
    expect(tenth.whisper).toBe(10);
    // over: the next one is the first of a new streak
    expect(s.add(1, 2900)).toEqual({ count: 1, glint: false, whisper: null });
  });
  it("mods outside the 6 s window drop out", () => {
    const s = new StreakCounter(EGGS.streakWindowMs);
    for (let i = 0; i < 4; i++) s.add(1, i * 100);
    expect(s.add(1, 6500)).toEqual({ count: 1, glint: false, whisper: null });
  });
  it("a bulk switch-on counts every mod it turns on", () => {
    const s = new StreakCounter();
    expect(s.add(7, 0)).toEqual({ count: 7, glint: true, whisper: null });
    const big = new StreakCounter();
    expect(big.add(12, 0)).toEqual({ count: 12, glint: true, whisper: 12 });
  });
});

describe("E6: the Deck's L3 + R3 chord", () => {
  it("is a chord when the second stick clicks while the first is held", () => {
    const c = new ChordDetector();
    expect(c.press("ls", true, 0)).toBe(false);
    expect(c.press("rs", true, 900)).toBe(true);
  });
  it("or within 250 ms of the first's press (released already)", () => {
    const c = new ChordDetector();
    c.press("rs", true, 0);
    c.press("rs", false, 60);
    expect(c.press("ls", true, 240)).toBe(true);
    const late = new ChordDetector();
    late.press("rs", true, 0);
    late.press("rs", false, 60);
    expect(late.press("ls", true, 400)).toBe(false);
  });
  it("counts each pair once, ignores other buttons and starts over on a reset", () => {
    const c = new ChordDetector();
    c.press("ls", true, 0);
    expect(c.press("a", true, 10)).toBe(false);
    expect(c.press("rs", true, 20)).toBe(true);
    c.press("ls", false, 80);
    c.press("rs", false, 90);
    expect(c.press("ls", true, 200)).toBe(false);
    c.reset();
    expect(c.press("rs", true, 210)).toBe(false);
  });
  it("three chords light the Masterwork Flame, within the window", () => {
    expect(EGGS.deckMasterworkChords).toBe(3);
    expect(EGGS.deckChordMs).toBe(250);
    const chords = new BurstWindow(EGGS.deckWindowMs);
    expect([0, 700, 1400].map((t) => chords.hit(t)).at(-1)).toBe(3);
  });
});

describe("E2: the palette's hidden commands", () => {
  it("never shows for an empty or partial query", () => {
    for (const q of ["", "   ", "s", "st", "sto", "stok", "quen", "bell", "smit", "tempe"]) expect(matchForgeCommand(q)).toBeNull();
  });
  it("never for a longer or other word", () => {
    for (const q of ["stoked", "stoke the", "quenching", "blacksmith", "tempered", "mods", "settings"]) expect(matchForgeCommand(q)).toBeNull();
  });
  it("shows for each English word typed exactly (case, spaces and accents aside)", () => {
    for (const c of FORGE_COMMANDS) expect(matchForgeCommand(c)).toBe(c);
    expect(matchForgeCommand("  STOKE ")).toBe("stoke");
    expect(matchForgeCommand("Bellows")).toBe("bellows");
  });
  it("and in the player's language (a word or a|b words per command)", () => {
    const de = { stoke: "schüren", quench: "löschen", bellows: "blasebalg|balg", smith: "schmied", temper: "härten" };
    expect(matchForgeCommand("Schüren", de)).toBe("stoke");
    expect(matchForgeCommand("schuren", de)).toBe("stoke");
    expect(matchForgeCommand("balg", de)).toBe("bellows");
    expect(matchForgeCommand("blasebalg", de)).toBe("bellows");
    expect(matchForgeCommand("schür", de)).toBeNull();
    // English stays a key everywhere
    expect(matchForgeCommand("temper", de)).toBe("temper");
  });
  it("Chinese, Japanese and Korean words count from two characters", () => {
    const zh = { stoke: "添火", quench: "淬火" };
    expect(matchForgeCommand("添火", zh)).toBe("stoke");
    expect(matchForgeCommand("淬火", zh)).toBe("quench");
    expect(matchForgeCommand("添", zh)).toBeNull();
  });
  it("the empty state's tip: the forge's one time in eight, the everyday ones in turn", () => {
    expect(paletteTip(0, 0)).toBe(PALETTE_EGG_TIP);
    expect(paletteTip(0, .124)).toBe(PALETTE_EGG_TIP);
    expect(paletteTip(0, .125)).toBe(PALETTE_TIPS[0]);
    expect(paletteTip(1, .9)).toBe(PALETTE_TIPS[1]);
    expect(paletteTip(5, .9)).toBe(PALETTE_TIPS[2]);
    // Classic: never the forge's
    expect(paletteTip(0, 0, false)).toBe(PALETTE_TIPS[0]);
  });
});

describe("E5: the maker's mark", () => {
  it("reads the build date a version carries, else none", () => {
    expect(buildDateOf("0.2.0-dev.33.12+20261217.abc123")?.toDateString()).toBe(new Date(2026, 11, 17).toDateString());
    expect(buildDateOf("0.2.0-dev", "0.2.0-dev.33.12+20261218")?.getDate()).toBe(18);
    expect(buildDateOf("0.2.0-dev", null, undefined)).toBeNull();
    expect(buildDateOf("1.0.0+20261340")).toBeNull();
  });
});

describe("the eggs keep nothing and start nowhere without a page", () => {
  it("without a document no egg may start, and a cancel leaves the state idle", () => {
    if (typeof document !== "undefined") delete document.documentElement.dataset.look;
    expect(eggsOn()).toBe(false);
    useForgeEggs.setState({ stoke: 3, masterwork: true, maker: true, streakWhisper: 10, headWhisper: true });
    cancelForgeEggs();
    const s = useForgeEggs.getState();
    expect([s.stoke, s.masterwork, s.maker, s.streakWhisper, s.headWhisper, s.hearthWhisper, s.deckHint]).toEqual([0, false, false, null, false, null, null]);
  });
});

describe("the particles (ui/forgeFx.ts)", () => {
  it("each shape stays within the pool and 1.6 s", () => {
    expect(FX_POOL_MAX).toBe(24);
    expect(FX_MAX_MS).toBe(1600);
    const shapes = [puff(0, 0), shower(0, 0), steam(0, 0), cascade({ left: 0, width: 400, bottom: 40 }, 300),
      ring(0, 0), ring(0, 0, 6), glint(0, 0, 400)];
    expect(shapes.map((s) => s.length)).toEqual([6, 20, 8, 24, 10, 6, 1]);
    for (const s of shapes) {
      expect(s.length).toBeLessThanOrEqual(FX_POOL_MAX);
      for (const f of s) expect((f.delay ?? 0) + f.duration).toBeLessThanOrEqual(FX_MAX_MS);
    }
  });
});

describe("the copy and the stylesheet", () => {
  it("every egg's English text is in en.json", () => {
    for (const k of ["masterwork", "quenched", "oldSmiths", "streak", "forged", "forgedUndated", "hint", "tipBellows", "secret", "deckStoke", "deckQuench"]) {
      expect(typeof at(`newLook.egg.${k}`)).toBe("string");
    }
    for (const c of FORGE_COMMANDS) {
      expect(at(`newLook.egg.cmd.${c}`)).toBe(c);
      expect(typeof at(`newLook.egg.title.${c}`)).toBe("string");
    }
    for (const k of PALETTE_TIPS) expect(typeof at(k)).toBe("string");
    expect(at("newLook.egg.masterwork")).toBe("Masterwork flame. The forge sings.");
    expect(at("newLook.egg.streak")).toBe("Forge streak ×{count}!");
  });
  it("is loaded right after newLook-motion.css", () => {
    expect(main).toContain('import "./theme/newLook-motion.css";\nimport "./theme/newLook-eggs.css";');
  });
  it("has no infinite animation", () => {
    expect(css.replace(/\/\*[\s\S]*?\*\//g, "")).not.toMatch(/\binfinite\b/);
  });
  it("draws no particle under the motion stops or reduced motion", () => {
    expect(css).toMatch(/:root:has\(:is\(\.k-app, \.deck\):is\(\[data-game-active\], \[data-window-blurred\], \[data-render="software"\], \[data-render="flat"\]\)\) \.k-forge-fx/);
    expect(css).toMatch(/@media \(prefers-reduced-motion: reduce\) \{\s*\.k-forge-fx \{ display: none; \}/);
  });
});
