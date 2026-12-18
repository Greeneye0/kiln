// A small dropdown menu: a trigger button and a list of actions. Right-click anywhere on a row that holds a menu opens
// that menu at the pointer (useRowContextMenu, mounted once in the shell): every row with a "More" menu has the same
// actions on its right click.
import { Fragment, useEffect, useRef, useState, type CSSProperties, type KeyboardEvent as ReactKeyboardEvent, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { IconButton, type ButtonSize, type ButtonVariant } from "./Button";
import { COVERED } from "./Modal";
import { staggerStyle, useExitGhost } from "./motion";

export interface MenuItem {
  label: ReactNode;
  icon?: ReactNode;
  onSelect: () => void;
  danger?: boolean;
  disabled?: boolean;
  /** A rule above this item (a group of its own: the danger at the end). */
  sep?: boolean;
  /** What it does, in a sentence (the item's tooltip). */
  title?: string;
}

/** `buttonClass`: a class on the trigger button (the main list's More button draws its dot and pulse over it).
 *  `items` may be a thunk `() => MenuItem[]` so rows avoid allocating menu item arrays while closed. */
export function Menu({ label, icon, items, align = "right", variant, size, buttonClass }: { label: string; icon: ReactNode; items: MenuItem[] | (() => MenuItem[]); align?: "left" | "right"; variant?: ButtonVariant; size?: ButtonSize; buttonClass?: string }) {
  const [open, setOpen] = useState(false);
  const [place, setPlace] = useState<CSSProperties>({});
  const ref = useRef<HTMLDivElement>(null);
  const list = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!open) return;
    const close = (e: MouseEvent) => {
      const at = e.target as Node;
      if (!ref.current?.contains(at) && !list.current?.contains(at)) setOpen(false);
    };
    const esc = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      // closed from the keyboard inside the list: back to the trigger (the list is on the body, focus would be lost)
      if (list.current?.contains(document.activeElement)) ref.current?.querySelector<HTMLElement>("button")?.focus();
      setOpen(false);
    };
    const gone = () => setOpen(false);
    // Only scrolling an ancestor moves the trigger away from this fixed popover. Scrolling the list itself or an
    // unrelated pane (including the toaster's automatic scroll) must not dismiss an action under the pointer.
    // A scroll that was already under way when the menu opened (a list still coasting from a touchpad, a click that
    // first scrolled its row into view) is not the player moving away: it does not close the menu.
    const opened = performance.now();
    const scrolled = (e: Event) => {
      if (performance.now() - opened < 300) return;
      if (e.target === window || (e.target instanceof Node && ref.current && e.target.contains(ref.current))) gone();
    };
    document.addEventListener("mousedown", close);
    document.addEventListener("keydown", esc);
    window.addEventListener("resize", gone);
    // a dialog that opens over the page takes a menu left open there with it (ui/Modal.tsx useCoverPage)
    window.addEventListener(COVERED, gone);
    window.addEventListener("scroll", scrolled, true);
    // the first item that can act: a disabled one cannot take focus, and the keyboard would stay on the trigger, with the
    // list (on the body) out of its Tab order
    list.current?.querySelector<HTMLElement>(".k-menu-item:not(:disabled)")?.focus();
    return () => {
      document.removeEventListener("mousedown", close);
      document.removeEventListener("keydown", esc);
      window.removeEventListener("resize", gone);
      window.removeEventListener(COVERED, gone);
      window.removeEventListener("scroll", scrolled, true);
    };
  }, [open]);
  // The list lives on the body at a fixed place, so a parent with overflow: hidden can't cut it off.
  // a right click on the row: the same list at the pointer, kept inside the window
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const at = (e: Event) => {
      const { x, y } = (e as CustomEvent<{ x: number; y: number }>).detail;
      const below = window.innerHeight - y - 16, above = y - 16;
      const flip = below < 240 && above > below;
      const right = x > window.innerWidth - 260;
      setPlace({ position: "fixed", transformOrigin: `${right ? "right" : "left"} ${flip ? "bottom" : "top"}`, ...(flip ? { "--pop-dy": "4px" } as CSSProperties : {}), ...(right ? { right: Math.max(8, window.innerWidth - x) } : { left: x }), maxHeight: Math.max(120, flip ? above : below), overflowY: "auto",
        ...(flip ? { bottom: window.innerHeight - y } : { top: y }) });
      setOpen(true);
    };
    el.addEventListener("k-context", at);
    return () => el.removeEventListener("k-context", at);
  }, []);
  const toggle = () => {
    const r = ref.current?.getBoundingClientRect();
    if (r) {
      const side = align === "right" ? { right: window.innerWidth - r.right } : { left: r.left };
      const below = window.innerHeight - r.bottom - 22, above = r.top - 22;
      const flip = below < 240 && above > below;
      // never past the window's edge: a long list scrolls inside
      // it grows out of the trigger's corner (33.12 R3), downwards, or upwards when it opens above
      setPlace({ position: "fixed", ...side, maxHeight: Math.max(120, flip ? above : below), overflowY: "auto",
        transformOrigin: `${align === "right" ? "right" : "left"} ${flip ? "bottom" : "top"}`, ...(flip ? { "--pop-dy": "4px" } as CSSProperties : {}),
        ...(flip ? { bottom: window.innerHeight - r.top + 6 } : { top: r.bottom + 6 }) });
    }
    setOpen((o) => !o);
  };
  // closing: the list goes at once (focus back where it was), its picture fades out over 110 ms (Hearth Dusk)
  useExitGhost(list, open);
  // a menu's keys: the arrows, Home and End move between the items that can act
  const move = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    const items = [...(list.current?.querySelectorAll<HTMLElement>(".k-menu-item:not(:disabled)") ?? [])];
    if (!items.length) return;
    const at = items.indexOf(document.activeElement as HTMLElement);
    const to = e.key === "ArrowDown" ? (at + 1) % items.length : e.key === "ArrowUp" ? (at <= 0 ? items.length - 1 : at - 1)
      : e.key === "Home" ? 0 : e.key === "End" ? items.length - 1 : -1;
    if (to < 0) return;
    e.preventDefault();
    items[to].focus();
  };
  return (
    <div ref={ref} style={{ position: "relative" }} data-k-menu="">
      <IconButton label={label} icon={icon} variant={variant} size={size} className={buttonClass} onClick={toggle} aria-haspopup="menu" aria-expanded={open} />
      {open && createPortal(
        <div ref={list} className="k-popover" role="menu" aria-label={label} style={place} onKeyDown={move}>
          {(typeof items === "function" ? items() : items).map((it, i) => (
            <Fragment key={i}>
              {it.sep && i > 0 && <div className="k-menu-sep" role="separator" />}
              <button type="button" role="menuitem" className={"k-menu-item k-pop-item" + (it.danger ? " danger" : "")} disabled={it.disabled} title={it.title}
                style={staggerStyle(i)}
                onClick={() => { setOpen(false); it.onSelect(); }}>
                {it.icon}{it.label}
              </button>
            </Fragment>
          ))}
        </div>,
        document.body,
      )}
    </div>
  );
}

/** Mount once (the desktop shell): a right click on a row (a list item, a table row) that holds a Menu opens that menu
 *  at the pointer instead of the webview's own menu. Fields keep their own (copy, paste). */
export function useRowContextMenu() {
  useEffect(() => {
    const onCtx = (e: MouseEvent) => {
      const t = e.target instanceof Element ? e.target : null;
      if (!t || t.closest("input, textarea, select, [contenteditable], .k-popover")) return;
      const row = t.closest("[data-menu-row], li, tr, [role='row'], [role='listitem'], .k-list-item");
      const trigger = row?.querySelector<HTMLElement>("[data-k-menu]");
      if (!trigger || trigger.querySelector("button")?.disabled) return;
      e.preventDefault();
      trigger.dispatchEvent(new CustomEvent("k-context", { detail: { x: e.clientX, y: e.clientY } }));
    };
    document.addEventListener("contextmenu", onCtx);
    return () => document.removeEventListener("contextmenu", onCtx);
  }, []);
}
