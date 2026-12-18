// (0.2.0-dev.33.12 Round 4) Hearth Dusk's forge secrets: seven easter eggs, discoverable, never in the way.
//   E1 Stoke the hearth: clicks on the hearth's mouth (ui/KilnArch.tsx ArchOverlay) within 3 s heat it a step each (+6%
//      glow, 4 steps at most); the 7th lights the Masterwork Flame (a blue-white core, an anvil-spark shower, a whisper
//      under "Enshrouded"). It quenches by itself after 12 s, or with one more click (a steam puff, a whisper).
//   E2 Hidden palette commands (shell/CommandPalette.tsx): stoke, quench, bellows, smith, temper, typed exactly (or in the
//      player's language), and a rare dim tip in the palette's empty state.
//   E3 The forge chord (shell/AppShell.tsx): ↑↑↓↓←→←→ B A outside text fields and dialogs: a gilded ember cascade from
//      the capsule, the header's Kiln mark spins once, a whisper under the capsule.
//   E4 Forge streak (pages/mods/MainList.tsx): 5 mods turned on within 6 s, a gold glint down the medallions and the
//      lit count gleams; 10, the count says so for 2 s.
//   E5 Maker's mark (pages/AboutPage.tsx): the version, activated 5 times within 3 s (or palette `smith`), turns into a
//      brass maker's mark.
//   E6 The Deck's secret chord (deck/DeckApp.tsx, deck/screens/Home.tsx): L3 + R3 together on Home stoke the hearth,
//      three chords light the Masterwork Flame, B quenches it.
//   E7 Festive touches (shell/AppShell.tsx NavGarland, ui/KilnArch.tsx ArchOverlay): a garland on the capsule and snow on
//      the arch's crown in the festive season, a leaf past the hearth once on Thanksgiving weekend.
// The rules for all of them: Hearth Dusk only; nothing while a client game starts or runs (and one that runs then is
// cancelled at once: cancelForgeEggs from the shells' game-active effect); particles only where ui/motion.ts allows
// motion (ui/forgeFx.ts); everything reverts by itself within 12 s or when the page is left; and nothing is ever kept:
// this module's state lives in memory only (no settings, no local storage, no log line).
import { useEffect, useRef, type RefObject } from "react";
import { create } from "zustand";
import { EASE_OUT, animateGated, motionAllowed } from "../ui/motion";
import { cascade, clearForgeFx, forgeFlecks, fxAllowed, glint, puff, ring, shower, steam } from "../ui/forgeFx";
import type { KilnArchHandle } from "../ui/KilnArch";
import { foldText, isCjk } from "./paletteMatch";
import { isGameActive } from "./gameActive";

/** The eggs' numbers (the refresh plan's Round 4 table). */
export const EGGS = {
  stokeWindowMs: 3000,
  stokeSteps: 4,
  /** the click that lights the Masterwork Flame (within the rolling window) */
  masterworkClicks: 7,
  /** clicks this soon after the Masterwork Flame lights are the same burst, not a quench */
  masterworkGuardMs: 700,
  masterworkMs: 12_000,
  masterworkWhisperMs: 4000,
  quenchWhisperMs: 3000,
  bellowsMs: 1200,
  chordWhisperMs: 3000,
  streakWindowMs: 6000,
  streakGlint: 5,
  streakWhisper: 10,
  streakWhisperMs: 2000,
  gleamMs: 1200,
  makerClicks: 5,
  makerWindowMs: 3000,
  deckChordMs: 250,
  deckWindowMs: 4000,
  deckMasterworkChords: 3,
  deckHintMs: 1500,
} as const;

// ---------------------------------------------------------------- the detectors (pure; unit/forge-eggs.test.ts)

/** Hits within a rolling window (E1's clicks, E5's version clicks, E6's chords). */
export class BurstWindow {
  private times: number[] = [];
  constructor(readonly windowMs: number) {}
  /** One hit at `now`: how many there are in the window, this one too. */
  hit(now: number): number {
    this.times = this.times.filter((at) => now - at < this.windowMs);
    this.times.push(now);
    return this.times.length;
  }
  reset(): void {
    this.times = [];
  }
}

/** E3's keys, as `KeyboardEvent.code` (the same on every keyboard layout). */
export const FORGE_CHORD = ["ArrowUp", "ArrowUp", "ArrowDown", "ArrowDown", "ArrowLeft", "ArrowRight", "ArrowLeft", "ArrowRight", "KeyB", "KeyA"] as const;

/** A key sequence: true on the key that completes it. Any other key in between breaks it (it starts over). */
export class KeySequence {
  private last: string[] = [];
  constructor(readonly seq: readonly string[]) {}
  push(code: string): boolean {
    this.last.push(code);
    if (this.last.length > this.seq.length) this.last.shift();
    if (this.last.length === this.seq.length && this.last.every((c, i) => c === this.seq[i])) {
      this.last = [];
      return true;
    }
    return false;
  }
  reset(): void {
    this.last = [];
  }
}

/** E4: mods turned on within a rolling window. `glint` once a streak reaches `glintAt`; `whisper` (the count) when it
 *  reaches `whisperAt`, and the streak starts over. */
export class StreakCounter {
  private events: { at: number; n: number }[] = [];
  private glinted = false;
  constructor(readonly windowMs: number = EGGS.streakWindowMs, readonly glintAt: number = EGGS.streakGlint, readonly whisperAt: number = EGGS.streakWhisper) {}
  add(n: number, now: number): { count: number; glint: boolean; whisper: number | null } {
    this.events = this.events.filter((e) => now - e.at < this.windowMs);
    if (!this.events.length) this.glinted = false;
    if (n > 0) this.events.push({ at: now, n });
    const count = this.events.reduce((a, e) => a + e.n, 0);
    const glint = count >= this.glintAt && !this.glinted;
    if (glint) this.glinted = true;
    const whisper = count >= this.whisperAt ? count : null;
    if (whisper !== null) {
      this.events = [];
      this.glinted = false;
    }
    return { count, glint, whisper };
  }
  reset(): void {
    this.events = [];
    this.glinted = false;
  }
}

/** E6: two buttons pressed together: the second while the first is held, or within `windowMs` of its press. Each pair
 *  counts once. */
export class ChordDetector {
  private held = new Set<string>();
  private pressedAt = new Map<string, number>();
  constructor(readonly a = "ls", readonly b = "rs", readonly windowMs: number = EGGS.deckChordMs) {}
  press(button: string, pressed: boolean, now: number): boolean {
    if (button !== this.a && button !== this.b) return false;
    if (!pressed) {
      this.held.delete(button);
      return false;
    }
    const other = button === this.a ? this.b : this.a;
    const at = this.pressedAt.get(other);
    const together = this.held.has(other) || (at !== undefined && now - at <= this.windowMs);
    this.held.add(button);
    this.pressedAt.set(button, now);
    if (!together) return false;
    this.pressedAt.clear();
    return true;
  }
  reset(): void {
    this.held.clear();
    this.pressedAt.clear();
  }
}

/** E2's commands (their English keywords). */
export const FORGE_COMMANDS = ["stoke", "quench", "bellows", "smith", "temper"] as const;
export type ForgeCommand = (typeof FORGE_COMMANDS)[number];

/** The shortest query that may reveal a command: 4 (2 in Chinese, Japanese and Korean, where a word is shorter). */
const minLength = (word: string) => (isCjk(word) ? 2 : 4);

/** The command `query` names exactly (accents and case aside), in English or in the player's language (`localized`, a
 *  word or `a|b` words per command); null for an empty, partial or other query. */
export function matchForgeCommand(query: string, localized: Partial<Record<ForgeCommand, string>> = {}): ForgeCommand | null {
  const q = foldText(query.trim());
  if (!q || [...q].length < minLength(q)) return null;
  for (const cmd of FORGE_COMMANDS) {
    const words = [cmd, ...(localized[cmd] ?? "").split("|")].map((w) => foldText(w.trim())).filter(Boolean);
    if (words.includes(q)) return cmd;
  }
  return null;
}

/** The palette's empty-state tips (i18n keys); the forge one shows one time in eight. */
export const PALETTE_TIPS = ["newLook.palette.tips.mods", "newLook.palette.tips.settings", "newLook.palette.tips.groups"] as const;
export const PALETTE_EGG_TIP = "newLook.egg.tipBellows";

/** The tip for the `turn`-th opening: the forge tip when `roll` (0..1) is under 1/8 and the eggs are on, else the next
 *  everyday tip in turn. */
export function paletteTip(turn: number, roll: number, eggs = true): string {
  if (eggs && roll < 1 / 8) return PALETTE_EGG_TIP;
  return PALETTE_TIPS[((turn % PALETTE_TIPS.length) + PALETTE_TIPS.length) % PALETTE_TIPS.length];
}

let tipTurn = 0;
/** The next opening's tip (in memory: the turn starts over with each start of the launcher). */
export function nextPaletteTip(eggs: boolean): string {
  return paletteTip(tipTurn++, Math.random(), eggs);
}

/** "Forged {date}": the build date a `<semver>+<yyyymmdd>[.<git>]` version carries, as a Date; null without one. */
export function buildDateOf(...versions: (string | null | undefined)[]): Date | null {
  for (const v of versions) {
    const m = /\+(\d{4})(\d{2})(\d{2})(?:\b|\.|$)/.exec(v ?? "");
    if (!m) continue;
    const d = new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
    if (d.getFullYear() === Number(m[1]) && d.getMonth() === Number(m[2]) - 1 && d.getDate() === Number(m[3])) return d;
  }
  return null;
}

// ---------------------------------------------------------------- the state (in memory only)

export interface ForgeEggState {
  /** E1/E6: the hearth's stoke steps (0-4, +6% glow each). */
  stoke: number;
  /** E1/E6: the Masterwork Flame burns. */
  masterwork: boolean;
  /** Bumped by each ignition, quench and bellows: a hearth plays the shower, the steam or the swell once per id. */
  masterworkId: number;
  quenchId: number;
  bellowsId: number;
  /** The line under "Enshrouded". */
  hearthWhisper: "masterwork" | "quenched" | null;
  /** E3: the line under the capsule. */
  headWhisper: boolean;
  /** E4: the lit count gleams (non-zero while it does) and its whisper (the streak's count). */
  gleam: number;
  streakWhisper: number | null;
  /** E5: About's version shows the maker's mark (until it is clicked again or About is left). */
  maker: boolean;
  /** E6: the Deck's hint bar shows the forge's word. */
  deckHint: "stoke" | null;
}

const IDLE: Omit<ForgeEggState, "masterworkId" | "quenchId" | "bellowsId"> = {
  stoke: 0, masterwork: false, hearthWhisper: null, headWhisper: false, gleam: 0, streakWhisper: null, deckHint: null, maker: false,
};

export const useForgeEggs = create<ForgeEggState>(() => ({ ...IDLE, masterworkId: 0, quenchId: 0, bellowsId: 0 }));
const get = () => useForgeEggs.getState();
const set = (p: Partial<ForgeEggState>) => useForgeEggs.setState(p);

const timers = new Map<string, ReturnType<typeof setTimeout>>();
function later(name: string, ms: number, fn: () => void): void {
  clearTimeout(timers.get(name));
  timers.set(name, setTimeout(() => { timers.delete(name); fn(); }, ms));
}
function drop(...names: string[]): void {
  for (const n of names) {
    clearTimeout(timers.get(n));
    timers.delete(n);
  }
}

const now = () => (typeof performance !== "undefined" ? performance.now() : Date.now());

/** May an egg start now? Hearth Dusk only, and never while a client game starts or runs. */
export function eggsOn(): boolean {
  if (typeof document === "undefined") return false;
  if (document.documentElement.dataset.look !== "new") return false;
  if (isGameActive() || document.querySelector(":is(.k-app, .deck)[data-game-active]")) return false;
  return true;
}

/** The hearth's own particles: where motion is allowed and "Animated hearth" is on. */
function hearthFx(at?: Element | null): boolean {
  return document.documentElement.dataset.hearthMotion !== "off" && fxAllowed(at);
}

/** When each hearth effect was asked for: a hearth that mounts later plays only one asked for just now (the palette's
 *  `stoke` and `bellows` open Play first), never an old one. */
const stamps = { masterwork: -Infinity, quench: -Infinity, bellows: -Infinity };
const FRESH_MS = 1500;
const clicks = new BurstWindow(EGGS.stokeWindowMs);
const chords = new BurstWindow(EGGS.deckWindowMs);
const deckChord = new ChordDetector();
const makerClicks = new BurstWindow(EGGS.makerWindowMs);
const streak = new StreakCounter();
let litAt = 0;
let gleamSeq = 0;

/** Every egg stops now and the hearth is as it was: a client game is starting (the shells' game-active effect, in the
 *  same frame), or the hearth's page went. Nothing is played on the way out. */
export function cancelForgeEggs(): void {
  for (const n of [...timers.keys()]) drop(n);
  clicks.reset();
  chords.reset();
  deckChord.reset();
  streak.reset();
  makerClicks.reset();
  clearForgeFx();
  const s = get();
  if (s.stoke || s.masterwork || s.hearthWhisper || s.headWhisper || s.gleam || s.streakWhisper !== null || s.deckHint || s.maker) set({ ...IDLE });
}

function resetHearth(): void {
  drop("stoke", "masterwork", "hearthWhisper", "deckHint");
  clicks.reset();
  chords.reset();
  const s = get();
  if (s.stoke || s.masterwork || s.hearthWhisper || s.deckHint) set({ stoke: 0, masterwork: false, hearthWhisper: null, deckHint: null });
}

function whisper(kind: "masterwork" | "quenched", ms: number): void {
  set({ hearthWhisper: kind });
  later("hearthWhisper", ms, () => { if (get().hearthWhisper === kind) set({ hearthWhisper: null }); });
}

/** Lights the Masterwork Flame (E1's 7th click, E6's third chord, palette `stoke`); false where it cannot. */
export function igniteMasterwork(): boolean {
  if (!eggsOn() || get().masterwork) return false;
  litAt = now();
  stamps.masterwork = litAt;
  clicks.reset();
  chords.reset();
  drop("stoke", "deckHint");
  set({ masterwork: true, stoke: EGGS.stokeSteps, masterworkId: get().masterworkId + 1, deckHint: null });
  whisper("masterwork", EGGS.masterworkWhisperMs);
  later("masterwork", EGGS.masterworkMs, () => { quenchMasterwork(); });
  return true;
}

/** Quenches the Masterwork Flame (12 s on, a click, B on the Deck, palette `quench`); false when none burns. */
export function quenchMasterwork(): boolean {
  if (!get().masterwork) return false;
  drop("masterwork", "stoke");
  clicks.reset();
  chords.reset();
  stamps.quench = now();
  set({ masterwork: false, stoke: 0, quenchId: get().quenchId + 1 });
  if (eggsOn()) whisper("quenched", EGGS.quenchWhisperMs);
  else set({ hearthWhisper: null });
  return true;
}

/** E1: a click on the hearth's mouth at `at` (window px). */
export function stokeClick(at: { x: number; y: number }, arch?: Element | null): void {
  if (!eggsOn()) return;
  const t = now();
  if (get().masterwork) {
    if (t - litAt >= EGGS.masterworkGuardMs) quenchMasterwork();
    return;
  }
  const n = clicks.hit(t);
  if (hearthFx(arch)) forgeFlecks(puff(at.x, at.y, 6), arch);
  if (n >= EGGS.masterworkClicks) {
    igniteMasterwork();
    return;
  }
  set({ stoke: Math.min(EGGS.stokeSteps, n) });
  // the hearth cools when the clicks stop
  later("stoke", EGGS.stokeWindowMs, () => { if (!get().masterwork) set({ stoke: 0 }); });
}

/** E6: a pad press on Deck Home (ls / rs, pressed or released): true when it was the forge chord's. */
export function deckPadPress(button: string, pressed: boolean): boolean {
  if (button !== "ls" && button !== "rs") return false;
  if (!deckChord.press(button, pressed, now()) || !eggsOn() || get().masterwork) return false;
  const n = chords.hit(now());
  const stage = document.querySelector<HTMLElement>(".deck .deck-d6-hero .k-arch-stage");
  if (stage && hearthFx(stage)) {
    const r = stage.getBoundingClientRect();
    forgeFlecks(puff(r.left + r.width / 2, r.top + r.height * .5, 6), stage);
  }
  if (n >= EGGS.deckMasterworkChords) {
    igniteMasterwork();
    return true;
  }
  set({ stoke: Math.min(EGGS.stokeSteps, n), deckHint: "stoke" });
  later("stoke", EGGS.deckWindowMs, () => { if (!get().masterwork) set({ stoke: 0 }); });
  later("deckHint", EGGS.deckHintMs, () => set({ deckHint: null }));
  return true;
}

/** Palette `bellows`: one swell of the hearth and its embers twice as fast for 1.2 s (motion only). */
export function workBellows(): boolean {
  if (!eggsOn()) return false;
  stamps.bellows = now();
  set({ bellowsId: get().bellowsId + 1 });
  return true;
}

/** Palette `smith`: About shows the maker's mark (About opens first; if it never does, the mark is forgotten). */
export function askSmith(): boolean {
  if (!eggsOn()) return false;
  makerClicks.reset();
  set({ maker: true });
  if (!abouts) later("makerGone", 4000, () => { if (!abouts && get().maker) set({ maker: false }); });
  return true;
}

/** E5: a click (or Enter / Space) on About's version: the 5th within 3 s shows the maker's mark; a click on the mark
 *  turns it back. */
export function makerClick(): void {
  if (get().maker) {
    makerClicks.reset();
    set({ maker: false });
    return;
  }
  if (!eggsOn()) return;
  if (makerClicks.hit(now()) >= EGGS.makerClicks) {
    makerClicks.reset();
    set({ maker: true });
  }
}

let abouts = 0;
/** About's side of E5: whether the mark shows; leaving About turns it back (React's development double mount does not
 *  count as leaving). */
export function useMakersMark(): boolean {
  const on = useForgeEggs((s) => s.maker);
  useEffect(() => {
    abouts++;
    drop("makerGone");
    return () => {
      abouts--;
      if (abouts <= 0) later("makerGone", 0, () => {
        if (abouts > 0) return;
        makerClicks.reset();
        if (get().maker) set({ maker: false });
      });
    };
  }, []);
  return on;
}

/** Palette `temper`: the capsule's gold diamond spins once with a ring of sparks. */
export function temperDiamond(): boolean {
  if (!eggsOn()) return false;
  const dia = document.querySelector<HTMLElement>(".k-head .k-nav-dia .k-dia");
  if (!dia) return false;
  animateGated(dia, [{ rotate: "0deg" }, { rotate: "360deg" }], { duration: 600, easing: EASE_OUT });
  const r = dia.getBoundingClientRect();
  forgeFlecks(ring(r.left + r.width / 2, r.top + r.height / 2, 10, 24), dia);
  return true;
}

/** E3: the forge chord's cascade, the mark's spin and the whisper. */
export function playForgeChord(): boolean {
  if (!eggsOn()) return false;
  const nav = document.querySelector<HTMLElement>(".k-head .k-nav");
  if (nav && fxAllowed(nav)) {
    const r = nav.getBoundingClientRect();
    // the cascade takes the whole pool
    clearForgeFx();
    forgeFlecks(cascade(r, Math.max(120, window.innerHeight - r.bottom - 24)), nav);
  }
  animateGated(document.querySelector(".k-head .k-logo img"), [{ rotate: "0deg" }, { rotate: "360deg" }], { duration: 600, easing: EASE_OUT });
  set({ headWhisper: true });
  later("headWhisper", EGGS.chordWhisperMs, () => set({ headWhisper: false }));
  return true;
}

/** E4: `n` mods were just turned on (a switch, the inspector, a bulk switch). */
export function noteModsLit(n: number): void {
  if (n <= 0 || !eggsOn()) return;
  const r = streak.add(n, now());
  if (r.glint) {
    const list = document.querySelector<HTMLElement>(".k-mods-list:not(.k-order-list)");
    const sw = list?.querySelector<HTMLElement>(".k-mod-switch");
    if (list && sw && fxAllowed(list)) {
      const lr = list.getBoundingClientRect(), sr = sw.getBoundingClientRect();
      forgeFlecks(glint(sr.left + sr.width / 2, lr.top, lr.height), list);
    }
    set({ gleam: ++gleamSeq });
    later("gleam", EGGS.gleamMs, () => set({ gleam: 0 }));
  }
  if (r.whisper !== null) {
    set({ streakWhisper: r.whisper });
    later("streakWhisper", EGGS.streakWhisperMs, () => set({ streakWhisper: null }));
  }
}

/** E2: runs a palette command. `go(to)` opens a page (the hearth's commands open Play; `smith`, About); `path` is the
 *  page open now. */
export function runForgeCommand(cmd: ForgeCommand, path: string, go: (to: string) => void): void {
  if (!eggsOn()) return;
  switch (cmd) {
    case "stoke":
      if (path !== "/") go("/");
      igniteMasterwork();
      return;
    case "quench":
      quenchMasterwork();
      return;
    case "bellows":
      if (path !== "/") go("/");
      workBellows();
      return;
    case "smith":
      if (path !== "/about") go("/about");
      askSmith();
      return;
    case "temper":
      // after the palette's own exit (100 ms), so the spin is seen
      later("temper", 120, () => { temperDiamond(); });
      return;
  }
}

// ---------------------------------------------------------------- the hearth's side (Play, Deck Home)

const played = { masterwork: 0, quench: 0, bellows: 0 };
let hearths = 0;

function stageRect(el: Element | null | undefined): DOMRect | null {
  const stage = el?.querySelector(".k-arch-stage");
  return stage ? stage.getBoundingClientRect() : null;
}

function playShower(el: HTMLElement | null | undefined): void {
  const r = stageRect(el);
  if (!el || !r || !hearthFx(el)) return;
  // the shower has the pool to itself: the stoking puffs still in the air go (fast clicks fill the pool)
  clearForgeFx();
  // from the diamond (240, 181 of the 480 × 350 drawing)
  forgeFlecks(shower(r.left + r.width / 2, r.top + r.height * (181 / 350), 20, Math.min(220, r.width * .4)), el);
}

function playSteam(el: HTMLElement | null | undefined): void {
  const r = stageRect(el);
  if (!el || !r || !hearthFx(el)) return;
  clearForgeFx();
  forgeFlecks(steam(r.left + r.width / 2, r.top + r.height * .78, 8, r.width * .34), el);
}

function playBellows(el: HTMLElement | null | undefined): void {
  if (!el || document.documentElement.dataset.hearthMotion === "off" || !motionAllowed(el)) return;
  // the glow swells on top of its pose (added to it: its transition and pose stay its own), the embers rise twice as fast
  animateGated(el.querySelector(".k-arch-glow"), [
    { transform: "scale(1)", opacity: 0 },
    { transform: "scale(1.09)", opacity: .2, offset: .35 },
    { transform: "scale(1)", opacity: 0 },
  ], { duration: EGGS.bellowsMs, easing: "ease-in-out", composite: "add" });
  const fields = [...el.querySelectorAll<HTMLElement>(".k-arch-embers > i")];
  const rate = (r: number) => fields.forEach((f) => f.getAnimations?.().forEach((a) => a.updatePlaybackRate?.(r)));
  rate(2);
  later("bellows", EGGS.bellowsMs, () => rate(el.dataset.pose === "hover" ? 1.4 : 1));
}

/** A hearth (KilnArch) with the eggs: its stoke steps, the Masterwork Flame and the whisper for its render; plays the
 *  shower, the steam and the bellows when their ids move (once each, wherever the hearth mounts). When the last hearth
 *  goes (its page left) the hearth's eggs revert. React's development double mount does not count as leaving. */
export function useHearthEggs(arch: RefObject<KilnArchHandle | null>) {
  const stoke = useForgeEggs((s) => s.stoke);
  const masterwork = useForgeEggs((s) => s.masterwork);
  const hearthWhisper = useForgeEggs((s) => s.hearthWhisper);
  const masterworkId = useForgeEggs((s) => s.masterworkId);
  const quenchId = useForgeEggs((s) => s.quenchId);
  const bellowsId = useForgeEggs((s) => s.bellowsId);
  useEffect(() => {
    hearths++;
    drop("hearthGone");
    return () => {
      hearths--;
      if (hearths <= 0) later("hearthGone", 0, () => { if (hearths <= 0) resetHearth(); });
    };
  }, []);
  useEffect(() => {
    if (!masterworkId || played.masterwork === masterworkId) return;
    played.masterwork = masterworkId;
    if (get().masterwork && now() - stamps.masterwork < FRESH_MS) playShower(arch.current?.el);
  }, [masterworkId, arch]);
  useEffect(() => {
    if (!quenchId || played.quench === quenchId) return;
    played.quench = quenchId;
    if (now() - stamps.quench < FRESH_MS) playSteam(arch.current?.el);
  }, [quenchId, arch]);
  useEffect(() => {
    if (!bellowsId || played.bellows === bellowsId) return;
    played.bellows = bellowsId;
    if (now() - stamps.bellows < FRESH_MS) playBellows(arch.current?.el);
  }, [bellowsId, arch]);
  return { stoke, masterwork, whisper: hearthWhisper };
}

// ---------------------------------------------------------------- E3's listener

const MODIFIERS = new Set(["ShiftLeft", "ShiftRight", "ControlLeft", "ControlRight", "AltLeft", "AltRight", "MetaLeft", "MetaRight", "CapsLock", "Fn"]);

/** The focus is where typing goes (a text field, a select, an editable element). */
export function typingTarget(t: EventTarget | null): boolean {
  return t instanceof HTMLElement && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName));
}

/** A dialog, the palette or a menu is open: the chord's arrows are theirs. */
function overlayOpen(): boolean {
  return !!document.querySelector('[role="dialog"][aria-modal="true"], [role="alertdialog"], [role="menu"], .k-cmd-backdrop');
}

/** E3: listens for the forge chord while `on` (Hearth Dusk's shell). It only listens: the keys keep their meaning. */
export function useForgeChord(on: boolean): void {
  const seq = useRef(new KeySequence(FORGE_CHORD));
  useEffect(() => {
    if (!on) return;
    const s = seq.current;
    const onKey = (e: KeyboardEvent) => {
      if (e.repeat || MODIFIERS.has(e.code)) return;
      if (e.ctrlKey || e.metaKey || e.altKey || typingTarget(e.target) || overlayOpen()) {
        s.reset();
        return;
      }
      if (s.push(e.code)) playForgeChord();
    };
    window.addEventListener("keydown", onKey);
    return () => {
      window.removeEventListener("keydown", onKey);
      s.reset();
    };
  }, [on]);
}
