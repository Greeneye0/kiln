// A press too many: a dialog appears, a row goes, or a button turns into another one, and the A that was meant for what
// was there a moment ago lands on what is there now. So for a moment after such a change a press in these dialogs does
// nothing, and each press in that time makes it a little longer (a player who taps A again and again). Only for dialogs
// marked for it: [data-deck-settle] on the dialog or on something in it (../modInstall: updates, Undo).
import { useEffect } from "react";

/** How long a press does nothing after a change the player did not make, and after a press in that time (ms). */
export const SETTLE_MS = 450;
const AGAIN_MS = 300;

let until = 0;
/** Presses in a marked dialog do nothing for a moment. */
export const unsettle = (ms = SETTLE_MS) => { until = Math.max(until, performance.now() + ms); };

/** X and Y in a marked dialog: `run`, unless something just changed. */
export function whenSettled(run: () => void) {
  if (performance.now() < until) unsettle(AGAIN_MS);
  else run();
}

let player = false;
/** The player moves the focus in `move` (the D-pad): that is no change under their thumb. */
export function byPlayer(move: () => void) {
  player = true;
  try { move(); } finally { player = false; }
}

const marked = (el: Element | null) => {
  const dialog = el?.closest('[role="dialog"]');
  return !!dialog && (dialog.hasAttribute("data-deck-settle") || !!dialog.querySelector("[data-deck-settle]"));
};

/** Mounted once in the Deck UI. */
export function useSettle() {
  useEffect(() => {
    // a finger or the mouse puts the focus on what it presses, Tab where the player wants it
    let own = false, timer: ReturnType<typeof setTimeout>;
    const mine = () => { own = true; clearTimeout(timer); timer = setTimeout(() => { own = false; }, 0); };
    const onKey = (e: KeyboardEvent) => { if (e.key === "Tab") mine(); };
    const onFocus = (e: FocusEvent) => { if (!player && !own && marked(e.target as Element)) unsettle(); };
    const onClick = (e: MouseEvent) => {
      if (performance.now() >= until || !marked(e.target as Element)) return;
      e.preventDefault();
      e.stopPropagation();
      unsettle(AGAIN_MS);
    };
    // the focused button became another one ("Update" is "Cancel" now)
    const words = new MutationObserver((changes) => {
      if (changes.some((c) => c.target === document.activeElement && (c.target as HTMLElement).dataset.deckA !== c.oldValue) && marked(document.activeElement)) unsettle();
    });
    words.observe(document.body, { subtree: true, attributes: true, attributeFilter: ["data-deck-a"], attributeOldValue: true });
    document.addEventListener("mousedown", mine, true);
    document.addEventListener("keydown", onKey, true);
    document.addEventListener("focusin", onFocus);
    document.addEventListener("click", onClick, true);
    return () => {
      clearTimeout(timer);
      words.disconnect();
      document.removeEventListener("mousedown", mine, true);
      document.removeEventListener("keydown", onKey, true);
      document.removeEventListener("focusin", onFocus);
      document.removeEventListener("click", onClick, true);
    };
  }, []);
}
