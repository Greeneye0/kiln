// The frame of the windows here: the desktop's Modal, or on the Deck a layer of its own that the controller drives (as
// deck/ui.tsx's dialogs): the first useful button has the focus, B closes, the body scrolls with the right stick, and
// the focus goes back where it was.
import { useLayoutEffect, useRef, type RefObject } from "react";
import { useLocation } from "react-router-dom";
import { candidates, focusEl, focusable } from "../deck/focus";
import { topLayer, useLayer, type DeckAction } from "../deck/layers";
import { isDeckPath } from "../deck/mode";
import { whenSettled } from "../deck/settle";
import { Overlay, useReturnFocus } from "../deck/ui";
import { useT } from "../i18n";
import { Modal, type ModalProps } from "../ui";
import "./deck.css";

export type FrameProps = Omit<ModalProps, "open" | "arch" | "locked"> & {
  /** The hint bar's word for B (default "Close"). */
  backLabel?: string;
  /** What X and the like do in this window on the Deck. */
  actions?: DeckAction[];
};

export const useOnDeck = () => isDeckPath(useLocation().pathname);

export function Frame(props: FrameProps) {
  const { backLabel, actions, ...modal } = props;
  return useOnDeck() ? <DeckWindow {...modal} backLabel={backLabel} actions={actions} /> : <Modal open {...modal} />;
}

/** The button a window starts on: one marked for it, the chosen one of a choice, the primary one, else the first in the
 *  text (the one thing to do about a mod), else the first below it. */
export function firstUseful(box: HTMLElement): HTMLElement | undefined {
  const all = candidates(box);
  const body = all.filter((x) => x.closest(".deck-dialog-body"));
  return all.find((x) => x.hasAttribute("data-deck-autofocus"))
    ?? all.find((x) => x.getAttribute("role") === "radio" && x.getAttribute("aria-checked") === "true")
    ?? all.find((x) => x.classList.contains("k-btn-primary") || x.classList.contains("primary"))
    ?? body.find((x) => x.tagName === "BUTTON")
    ?? all.find((x) => !x.closest(".deck-dialog-body"))
    ?? all[0];
}

function DeckWindow({ title, children, footer, onClose, backLabel, actions, width }: FrameProps) {
  const t = useT();
  const box = useRef<HTMLDivElement>(null);
  const from = useRef(document.activeElement as HTMLElement | null);
  useLayer(box, { actions: actions?.map((a) => ({ ...a, run: () => whenSettled(a.run) })), back: onClose, backLabel: backLabel ?? t("common.close"), modal: true });
  useStartFocus(box);
  useReturnFocus(from, box);
  return (
    <Overlay name="mod-updates">
      <div ref={box} className={"deck-dialog k-mi-deck" + ((width ?? 520) >= 560 ? " wide" : "")} role="dialog" aria-modal="true"
        aria-label={typeof title === "string" ? title : undefined} data-mi-window="" data-deck-settle="">
        <h2 className="deck-dialog-title">{title}</h2>
        <div className="deck-dialog-body deck-scroll">{children}</div>
        {footer && <div className="deck-dialog-buttons">{footer}</div>}
      </div>
    </Overlay>
  );
}

/** Focus on the first useful button. What a window shows comes after it opens (the plan, the result), so until the
 *  player does something, the focus goes on to the better button when one appears. From then on it stays where they put
 *  it, and when its button goes, it goes to the one that closes the window: nothing else happens at the next press. */
function useStartFocus(box: RefObject<HTMLDivElement | null>) {
  /** The button this put the focus on, and whether the player has moved or pressed since. (Refs: React runs an effect
   *  twice in development, and the second run must know what the first one focused.) */
  const mine = useRef<HTMLElement | null>(null);
  const acted = useRef(false);
  useLayoutEffect(() => {
    const el = box.current;
    if (!el) return;
    const place = () => {
      if (el.hasAttribute("inert") || topLayer()?.el.current !== el) return;
      const at = document.activeElement as HTMLElement | null;
      const lost = !at || !el.contains(at) || !focusable(at);
      if (!lost && (acted.current || at !== mine.current)) return;
      const pick = (acted.current && candidates(el).find((x) => x.closest(".deck-dialog-buttons"))) || firstUseful(el);
      if (!pick || pick === at) return;
      mine.current = pick;
      focusEl(pick);
    };
    const onFocus = (e: FocusEvent) => { if (e.target !== mine.current) acted.current = true; };
    const onClick = () => { acted.current = true; };
    el.addEventListener("focusin", onFocus);
    el.addEventListener("click", onClick);
    const mo = new MutationObserver(place);
    mo.observe(el, { childList: true, subtree: true, attributes: true, attributeFilter: ["disabled"] });
    place();
    // (the layer is registered in the same commit, the screen under it goes inert a moment later)
    const soon = setTimeout(place, 60);
    return () => { clearTimeout(soon); mo.disconnect(); el.removeEventListener("focusin", onFocus); el.removeEventListener("click", onClick); };
  }, [box]);
}
