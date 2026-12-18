// (0.2.0-dev.33.17, HTR) The Play surfaces before the game's status is known (src/shell/playWord.ts): Hearth Dusk's Play
// card said "Install Kiln" (disabled) for the whole 3-5 s load on a slow disk, with Kiln installed. While game_status
// loads, Play says Checking…, disabled; a status that could not be read is not "not installed" either; Install Kiln shows
// once the status says Kiln is not in the game. The shell's mouth (Classic's Play door, the pilot light) and the Deck's
// Home follow the same rule.
import { expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { kilnStat, mouthKind, playHero, type HeroFacts, type MouthFacts } from "../src/shell/playWord";

const SRC = join(import.meta.dirname, "..", "src");
const idle: Omit<HeroFacts, "known" | "failed" | "installed"> = { running: false, starting: false, timeline: false, updating: false, installing: false };
const loading: HeroFacts = { ...idle, known: false, failed: false, installed: false };
const installed: HeroFacts = { ...idle, known: true, failed: false, installed: true };
const missing: HeroFacts = { ...idle, known: true, failed: false, installed: false };
const unread: HeroFacts = { ...idle, known: false, failed: true, installed: false };

test("Hearth Dusk Play card: loading says Checking (no install, the card alone, as before)", () => {
  expect(playHero(loading)).toEqual({ word: "checking", card: true, setup: false });
});

test("Hearth Dusk Play card: installed is Play beside the mod list", () => {
  expect(playHero(installed)).toEqual({ word: "play", card: false, setup: false });
});

test("Hearth Dusk Play card: Kiln not in the game offers Install Kiln (and Installing while it installs)", () => {
  expect(playHero(missing)).toEqual({ word: "install", card: true, setup: true });
  expect(playHero({ ...missing, installing: true })).toEqual({ word: "installing", card: true, setup: true });
});

test("Hearth Dusk Play card: a status that could not be read is not known: Play (disabled by canPlay), no install", () => {
  expect(playHero(unread)).toEqual({ word: "play", card: true, setup: false });
});

test("Hearth Dusk Play card: a start in flight before the status is read still says Starting", () => {
  expect(playHero({ ...loading, starting: true })).toMatchObject({ word: "starting", setup: false });
  expect(playHero({ ...installed, running: true })).toMatchObject({ word: "running", card: false });
  expect(playHero({ ...installed, updating: true }).word).toBe("updating");
});

// (33.17 review) the Kiln row beside Play shows during a start too, maybe before the status is read (a page loaded again
// while Steam starts the game): it said Not installed then, and a click opened the install
test("the Kiln row beside Play: Checking… (or unread) until the status is read, Not installed only once it says so", () => {
  expect(kilnStat(loading)).toBe("checking");
  expect(kilnStat(unread)).toBe("unread");
  expect(kilnStat(missing)).toBe("missing");
  expect(kilnStat(installed)).toBe("ready");
  // an answer that came before a later read failed is still known
  expect(kilnStat({ ...installed, failed: true })).toBe("ready");
});

const mouth = (f: Partial<MouthFacts>): MouthFacts => ({ game: true, looking: false, phase: "stopped", known: true, installed: true, running: false,
  installing: false, timeline: false, starting: false, applying: false, ...f });

test("the shell's mouth: loading says Play / Checking the game, never Install", () => {
  expect(mouthKind(mouth({ phase: "none", known: false, installed: false }))).toBe("checking");
  // a stopped start read from launch_state before game_status answered: the view has a phase, the status is still unknown
  expect(mouthKind(mouth({ phase: "stopped", known: false, installed: false }))).toBe("checking");
  // and one that could not be read (the phase is "none" then too)
  expect(mouthKind(mouth({ phase: "none", known: false, installed: false, starting: true }))).toBe("checking");
});

test("the shell's mouth: installed is Play", () => {
  expect(mouthKind(mouth({}))).toBe("play");
  expect(mouthKind(mouth({ running: true }))).toBe("running");
});

test("the shell's mouth: Kiln not in the game is Install (Installing while it installs)", () => {
  expect(mouthKind(mouth({ installed: false }))).toBe("install");
  expect(mouthKind(mouth({ installed: false, installing: true }))).toBe("installing");
});

test("the shell's mouth: no game yet", () => {
  expect(mouthKind(mouth({ game: false, looking: true, known: false }))).toBe("looking");
  expect(mouthKind(mouth({ game: false, known: false }))).toBe("addGame");
});

test("the surfaces read these rules, and every language has the Checking word", () => {
  const play = readFileSync(join(SRC, "pages", "PlayPage.tsx"), "utf8");
  expect(play).toContain("playHero({ known: !!s, failed: !!status.error");
  expect(play).not.toContain("const setup = !rt?.installed");
  // the Kiln row and the primary action follow the rules: no install before the status says so, none while "Updating"
  expect(play).toContain('stat === "missing" && !ctl.running ? askInstall()');
  expect(play).not.toContain("!rt?.installed && !ctl.running ? askInstall()");
  expect(play).toContain('const primaryAction = hero.word === "install" ? askInstall');
  const shell = readFileSync(join(SRC, "shell", "AppShell.tsx"), "utf8");
  expect(shell).toContain("known: ctl.known");
  // Hearth Dusk's header Play (every page but Play) too
  expect(shell).toContain("const headInstall = ctl.known && !ctl.installed && !ctl.running;");
  const deckHome = readFileSync(join(SRC, "deck", "screens", "Home.tsx"), "utf8");
  expect(deckHome).toContain('v.phase === "none" || !ctl.known');
  expect(deckHome).toContain('installed: !!rt?.installed }) === "missing" && !kiln.shroudforge) setOpen("install")');
  expect(readFileSync(join(SRC, "shell", "play.ts"), "utf8")).toContain("known: !!s,");
  const locales = ["de", "en", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"];
  for (const loc of locales) {
    const words = JSON.parse(readFileSync(join(SRC, "i18n", `${loc}.json`), "utf8")) as { play: Record<string, unknown> };
    expect(typeof words.play.checking, loc).toBe("string");
    expect((words.play.checking as string).endsWith("…"), loc).toBe(true);
    expect(words.play.checking, loc).not.toBe(words.play.installKiln);
  }
});
