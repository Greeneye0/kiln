// (0.2.0-dev.33.12 Round 4) Play's hearth with its forge eggs (shell/forgeEggs.ts): KilnArch at the page's heat, its
// stoke steps and Masterwork Flame from the eggs' state, the overlay with E1's hit area (only while the hearth is idle:
// a start's flare, an update's low fire or an unlit hearth take no stoking) and E7's season touches, and the whisper line
// under "Enshrouded". Its own component, so a stoke re-renders the hearth alone, never the Play page.
import { useRef, useState, type RefObject } from "react";
import { ArchOverlay, KilnArch, type KilnArchHandle } from "../ui/KilnArch";
import { useT } from "../i18n";
import { stokeClick, useHearthEggs } from "./forgeEggs";
import { useSeason } from "./season";
import type { Heat } from "./Stage";

/** The hearth's whisper (E1): fades in under the title (polite to screen readers) and out again with its words kept
 *  until it is gone (then they go too: nothing is met hidden). */
export function HearthWhisper({ whisper, className = "" }: { whisper: "masterwork" | "quenched" | null; className?: string }) {
  const t = useT();
  const last = useRef<"masterwork" | "quenched" | null>(null);
  const [gone, setGone] = useState(true);
  if (whisper) last.current = whisper;
  if (whisper && gone) setGone(false);
  const words = gone || !last.current ? "" : last.current === "masterwork" ? t("newLook.egg.masterwork") : t("newLook.egg.quenched");
  return (
    <p className={("k-egg-whisper " + className).trim()} aria-live="polite" data-testid="hearth-whisper" data-on={whisper ? whisper : undefined}
      onTransitionEnd={() => { if (!whisper) setGone(true); }}>
      {words}
    </p>
  );
}

export function ForgeHearth({ archRef, heat }: { archRef: RefObject<KilnArchHandle>; heat: Heat }) {
  const egg = useHearthEggs(archRef);
  const season = useSeason();
  return (
    <>
      <KilnArch ref={archRef} heat={heat} masterwork={egg.masterwork} stoke={egg.stoke} />
      <ArchOverlay onStoke={heat === "idle" ? (at) => stokeClick(at, archRef.current?.el) : undefined}
        snow={season === "festive"} leaf={season === "turkey"} />
      <HearthWhisper whisper={egg.whisper} />
    </>
  );
}
