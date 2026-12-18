// (0.2.0-dev.33.17) What the Play surfaces offer before the game's status is known. HTR: Hearth Dusk's Play card said
// "Install Kiln" (disabled) for the whole 3-5 s the launcher took to read the game on a slow disk, with Kiln installed:
// the runtime's `installed` is false then only because nothing has been read yet. Until game_status answers, Play says it
// is checking, disabled. A status that could not be read is not known either: Play, disabled, and the page says the
// error. Install Kiln shows only once the status says Kiln is not in the game.
import type { GamePhase } from "./gameState";

/** What Hearth Dusk's Play card knows (pages/PlayPage.tsx). `known`: game_status has answered for this game; `failed`:
 *  it could not be read (and has no answer yet). */
export interface HeroFacts {
  known: boolean;
  failed: boolean;
  installed: boolean;
  running: boolean;
  starting: boolean;
  timeline: boolean;
  updating: boolean;
  installing: boolean;
}

/** The Play button's word: "checking" while the status loads (Checking…, disabled), "install" only once it says Kiln is
 *  not in the game, "running" for the view's own label. */
export type HeroWord = "updating" | "installing" | "install" | "starting" | "running" | "checking" | "play";

/** `card`: the Play card alone, centred, with no mod list or stats beside it (Kiln is not in the game, or not known yet);
 *  `setup`: the status says Kiln is not in the game (Install Kiln and Play vanilla are offered). */
export function playHero(f: HeroFacts): { word: HeroWord; card: boolean; setup: boolean } {
  const card = !f.installed && !f.running && !f.starting && !f.timeline;
  const setup = card && f.known;
  const word: HeroWord = f.updating ? "updating"
    : setup ? (f.installing ? "installing" : "install")
    : f.starting ? "starting"
    : f.running ? "running"
    : !f.known && !f.failed ? "checking"
    : "play";
  return { word, card, setup };
}

/** The Kiln row beside Play (Hearth Dusk's stats, the Deck's Home stats). It shows whenever the card is not alone, so
 *  also during a start before the status is read (a page loaded again while Steam starts the game): "checking" and
 *  "unread" say so and open the Kiln page, never the install; "missing" (the status says Kiln is not in the game) says
 *  Not installed and offers the install; "ready" is the runtime's own word. */
export type KilnStat = "checking" | "unread" | "missing" | "ready";

export function kilnStat(f: { known: boolean; failed: boolean; installed: boolean }): KilnStat {
  if (!f.known) return f.failed ? "unread" : "checking";
  return f.installed ? "ready" : "missing";
}

/** What the shell's mouth knows (shell/AppShell.tsx: the Play door on Classic's Play page, the pilot light on the others). */
export interface MouthFacts {
  game: boolean;
  looking: boolean;
  phase: GamePhase;
  known: boolean;
  installed: boolean;
  running: boolean;
  installing: boolean;
  timeline: boolean;
  starting: boolean;
  applying: boolean;
}

export type MouthKind = "looking" | "addGame" | "checking" | "updating" | "installing" | "install" | "timeline" | "starting" | "running"
  | "applying" | "play";

/** The mouth's state, in the order it is decided. "checking" (Play, disabled, "Checking the game") until the game's status
 *  is known: the phase is "none" then, but a stopped start read from launch_state before game_status answers
 *  (shell/stoppedStart.ts) gives the view another phase, and `installed` is false only because nothing was read. */
export function mouthKind(f: MouthFacts): MouthKind {
  if (!f.game) return f.looking ? "looking" : "addGame";
  if (f.phase === "none" || !f.known) return "checking";
  if (f.phase === "updating") return "updating";
  if (!f.installed && !f.running) return f.installing ? "installing" : "install";
  if (f.timeline) return "timeline";
  if (f.starting) return "starting";
  if (f.running) return "running";
  if (f.applying) return "applying";
  return "play";
}
