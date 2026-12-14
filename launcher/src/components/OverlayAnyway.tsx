// (0.2.0-dev.31.25, Soligna, Nexus 301) "Draw Kiln's overlay anyway": the player's switch for Kiln's in-game overlay next
// to a tool it steps aside for on its own (NVIDIA Streamline; OptiScaler with its own menu or frame generation). On writes
// kiln.json "ui": {"overlay": "on"}, which kiln.ui reads at the game's start as KILN_UI_OVERLAY=1 (Steam's launch options
// cannot set that variable on Windows): the overlay draws next to those tools, and at every start, also after one that
// closed while the overlay was starting (the crash guard still records each attempt; native/services/ui/overlay_setting.h,
// docs/kiln/ui.md), except next to OptiScaler's frame generation, where it cannot draw (0.2.0-dev.33.4: overlayFrameGen,
// and the hint says so). Off removes the key: Kiln decides again. A trade of stability for function, so it is only ever the
// player's choice, made here, never Kiln's. Shown on the Play page (under the tool's banner) and in Settings, Graphics
// (under the step-aside lines), and in Graphics also while the setting is on with no such tool, so it can be switched off.
import type { GameId, GraphicsStepAside, GraphicsToolNote, Json } from "../api/commands";
import { useT } from "../i18n";
import { useKilnJson } from "../pages/settings/kilnJson";
import { Toggle } from "../ui";

/** The kiln.json entry the switch writes. */
export const OVERLAY_PATH = "ui.overlay";

/** kiln.json's values: the overlay drawn anyway ("on", exactly: kiln.ui takes no other spelling). */
export function overlayAnyway(values: Json | null | undefined): boolean {
  const ui = values && typeof values === "object" && !Array.isArray(values) ? (values as Record<string, Json>).ui : undefined;
  return !!ui && typeof ui === "object" && !Array.isArray(ui) && (ui as Record<string, Json>).overlay === "on";
}

/** Kiln's overlay steps aside on its own for this step-aside tool too (and with it the readout it draws): NVIDIA
 *  Streamline always, OptiScaler where its own ini makes Kiln step aside (GameStatus.graphicsTools, `kilnOverlay` false). */
export function overlayAsideFor(a: GraphicsStepAside, tools: GraphicsToolNote[]): boolean {
  return a.kind === "streamline" || (a.kind === "optiscaler" && tools.some((g) => g.engine === "optiscaler" && !g.kilnOverlay));
}

/** The tools in the game folder next to which Kiln's overlay steps aside on its own, by name: NVIDIA Streamline
 *  (GameStatus.graphicsStepAside, `sl.interposer.dll` in the folder or `Streamline/`, as kiln.ui looks for it), and
 *  OptiScaler where its own ini makes Kiln step aside (GameStatus.graphicsTools, `kilnOverlay` false). */
export function overlayAsideTools(aside: GraphicsStepAside[], tools: GraphicsToolNote[]): string[] {
  const out: string[] = [];
  if (aside.some((a) => a.kind === "streamline")) out.push("NVIDIA Streamline");
  if (tools.some((g) => g.engine === "optiscaler" && !g.kilnOverlay)) out.push("OptiScaler");
  return out;
}

/** (0.2.0-dev.33.4, DreamStare, Nexus 301) OptiScaler steps aside for its frame generation (GameStatus.graphicsTools
 *  `frameGen`): the game's frames are then presented from OptiScaler's own queue, where Kiln's overlay cannot draw, and
 *  the switch cannot change that (kiln.ui tries, and its drawing turns off at the first frame). */
export function overlayFrameGen(tools: GraphicsToolNote[]): boolean {
  return tools.some((g) => g.engine === "optiscaler" && !g.kilnOverlay && !!g.frameGen);
}

/** The switch itself: what it does, next to which tools, and what it risks. Next to OptiScaler's frame generation
 *  (`frameGen`) it does not promise Kiln's overlay next to OptiScaler: it says it cannot draw there, and what can. */
export function OverlayAnywaySwitch({ on, tools, frameGen, disabled, onChange }: {
  on: boolean; tools: string[]; frameGen?: boolean; disabled?: boolean; onChange: (on: boolean) => void;
}) {
  const t = useT();
  const drawn = frameGen ? tools.filter((n) => n !== "OptiScaler") : tools;
  const hint = [
    ...(drawn.length ? [t("settings.graphics.overlayAnyway.hint", { tools: drawn.join(", ") })] : []),
    ...(frameGen ? [t("settings.graphics.overlayAnyway.hintFrameGen")] : []),
  ].join(" ") || t("settings.graphics.overlayAnyway.hintNoTool");
  return (
    <div data-testid="overlay-anyway">
      <Toggle checked={on} disabled={disabled} onChange={onChange} label={t("settings.graphics.overlayAnyway.label")} hint={hint} />
    </div>
  );
}

/** The switch for a game: reads and writes its kiln/kiln.json (Settings' query, so every place shows the same). */
export function OverlayAnyway({ gameId, tools, frameGen }: { gameId: GameId; tools: string[]; frameGen?: boolean }) {
  const k = useKilnJson(gameId);
  const doc = k.doc.data;
  return (
    <OverlayAnywaySwitch on={overlayAnyway(doc?.values)} tools={tools} frameGen={frameGen} disabled={!doc || k.busy}
      onChange={(on) => (on ? k.set.mutate({ path: OVERLAY_PATH, value: "on" }) : k.reset.mutate(OVERLAY_PATH))} />
  );
}
