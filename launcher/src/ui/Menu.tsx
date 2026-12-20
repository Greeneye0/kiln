// A More button and a list shared by every launcher context menu.
import { Fragment, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { IconButton, type ButtonSize, type ButtonVariant } from "./Button";
import { COVERED } from "./Modal";
import { staggerStyle, useExitGhost } from "./motion";
import { contextKey, contextTarget, fieldSelector, menuIndex, menuPosition, type MenuPoint } from "./menuLogic";

export interface MenuItem {
  label: ReactNode;
  icon?: ReactNode;
  onSelect: () => void;
  danger?: boolean;
  disabled?: boolean;
  /** A rule above this item (a group of its own: the danger at the end). */
  sep?: boolean;
  /** What it does, or why it is disabled (the item's tooltip). */
  title?: string;
}

export interface MenuAnchor extends MenuPoint {
  source: Element;
  restore?: Element | null;
  button?: HTMLElement;
  right?: boolean;
}

// Placed and listening before paint in the window; a plain effect without a DOM (the unit tests' static render, which
// React would otherwise warn about on every Menu).
const useClientLayoutEffect = typeof document === "undefined" ? useEffect : useLayoutEffect;

type OpenMenu = { key: (key: string) => void; close: () => void };
let active: OpenMenu | null = null;

/** Deck's controller uses the very same navigation as the keyboard while a popup is open. */
export function menuPress(key: string) {
  if (!active) return false;
  active.key(key);
  return true;
}

const menuKeys = (e: KeyboardEvent) => {
  if (!active) return;
  if (["ArrowDown", "ArrowUp", "Home", "End", "Escape", "Enter", " ", "Tab"].includes(e.key) || contextKey(e)) {
    e.preventDefault();
    e.stopImmediatePropagation();
    if (!e.repeat || e.key.startsWith("Arrow")) active.key(e.key);
  } else if (!["Shift", "Control", "Alt", "Meta"].includes(e.key)) active.close();
};

/** Keep the field focused while choosing an edit. Blurring would commit number inputs and
 *  collapse empty searches. aria-activedescendant tracks the keyboard highlight in this case. */
export function MenuList({ anchor, label, items, close }: {
  anchor: MenuAnchor | null; label: string; items: MenuItem[] | (() => MenuItem[]); close: () => void;
}) {
  const list = useRef<HTMLDivElement>(null);
  const id = useId();
  const field = anchor?.source.matches(fieldSelector) ? anchor.source as HTMLElement : null;
  useExitGhost(list, !!anchor);
  useClientLayoutEffect(() => {
    const el = list.current;
    if (!anchor || !el) return;
    const { source, button } = anchor;
    const place = menuPosition(anchor, el.offsetWidth, el.scrollHeight + el.offsetHeight - el.clientHeight,
      window.innerWidth, window.innerHeight, button ? button.getBoundingClientRect().top - 6 : anchor.y, anchor.right);
    Object.assign(el.style, { left: place.left + "px", top: place.top + "px", maxHeight: place.maxHeight + "px", transformOrigin: place.transformOrigin });

    const enabled = () => [...el.querySelectorAll<HTMLButtonElement>("button:not(:disabled)")];
    const previous = field?.getAttribute("aria-activedescendant");
    const controls = field?.getAttribute("aria-controls");
    let highlighted: HTMLElement | null = null;
    const focus = (item: HTMLElement) => {
      if (!field) { item.focus({ preventScroll: true }); }
      else {
        highlighted?.removeAttribute("data-highlight");
        highlighted = item;
        field.setAttribute("aria-controls", id);
        field.setAttribute("aria-activedescendant", item.id);
        item.setAttribute("data-highlight", "");
      }
      if (item.offsetTop < el.scrollTop) el.scrollTop = item.offsetTop;
      else if (item.offsetTop + item.offsetHeight > el.scrollTop + el.clientHeight)
        el.scrollTop = item.offsetTop + item.offsetHeight - el.clientHeight;
    };
    const back = () => {
      const target = anchor.restore ?? button;
      if (target instanceof HTMLElement || target instanceof SVGElement) target.focus({ preventScroll: true });
      close();
    };
    const key = (key: string) => {
      if (key === "Escape" || key === "Tab") { back(); return; }
      const choices = enabled();
      const at = choices.findIndex(item => item === (highlighted ?? document.activeElement));
      if (key === "Enter" || key === " ") { choices[at]?.click(); return; }
      const to = menuIndex(key, at, choices.length);
      if (to >= 0) focus(choices[to]);
    };
    const current = { key, close };
    active?.close();
    active = current;
    const outside = (e: Event) => {
      const at = e.target as Node;
      if (!el.contains(at) && (e.type === "wheel" || !button?.contains(at))) close();
    };
    // A scroll into view can be delivered *after* the menu opens (virtual logs, Deck).
    // Ignore that queued event, scrolling the popup itself and unrelated toast traffic.
    const opened = performance.now();
    const offsets = new Map<Element, [number, number]>();
    for (let node: Element | null = source; node; node = node.parentElement)
      offsets.set(node, [node.scrollLeft, node.scrollTop]);
    const scroll = (e: Event) => {
      if (button && performance.now() - opened < 300) return;
      if (e.target === window || e.target === document) return close();
      if (!(e.target instanceof Element)) return;
      const offset = offsets.get(e.target);
      if (offset && (!e.isTrusted || e.target.scrollLeft !== offset[0] || e.target.scrollTop !== offset[1])) close();
    };
    document.addEventListener("pointerdown", outside, true);
    document.addEventListener("wheel", outside, { capture: true, passive: true });
    window.addEventListener("keydown", menuKeys, true);
    window.addEventListener("resize", close);
    window.addEventListener("hashchange", close);
    window.addEventListener(COVERED, close);
    window.addEventListener("scroll", scroll, true);
    focus(enabled()[0] ?? el);
    return () => {
      if (active === current) active = null;
      if (field) {
        if (previous == null) field.removeAttribute("aria-activedescendant"); else field.setAttribute("aria-activedescendant", previous);
        if (controls == null) field.removeAttribute("aria-controls"); else field.setAttribute("aria-controls", controls);
      }
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("wheel", outside, true);
      window.removeEventListener("keydown", menuKeys, true);
      window.removeEventListener("resize", close);
      window.removeEventListener("hashchange", close);
      window.removeEventListener(COVERED, close);
      window.removeEventListener("scroll", scroll, true);
    };
  }, [anchor, field, id]);
  if (!anchor) return null;
  return createPortal(
    <div ref={list} id={id} className="k-popover k-action-menu" role="menu" aria-label={label} tabIndex={-1}
      onMouseDown={e => { e.stopPropagation(); if (field) e.preventDefault(); }} onClick={e => e.stopPropagation()}>
      {(typeof items === "function" ? items() : items).map((it, i) => (
        <Fragment key={i}>
          {it.sep && i > 0 && <div className="k-menu-sep" role="separator" />}
          <button type="button" role="menuitem" id={id + "-" + i} className={"k-menu-item k-pop-item" + (it.danger ? " danger" : "")}
            disabled={it.disabled} title={it.title} style={staggerStyle(i)}
            onClick={() => { close(); it.onSelect(); }}>
            {it.icon}{it.label}
          </button>
        </Fragment>
      ))}
    </div>, document.body);
}

/** A thunk lets long lists avoid building item arrays until a menu actually opens. */
export function Menu({ label, icon, items, align = "right", variant, size, buttonClass }: { label: string; icon: ReactNode; items: MenuItem[] | (() => MenuItem[]); align?: "left" | "right"; variant?: ButtonVariant; size?: ButtonSize; buttonClass?: string }) {
  const [anchor, setAnchor] = useState<MenuAnchor | null>(null);
  const ref = useRef<HTMLDivElement>(null);
  useClientLayoutEffect(() => {
    const el = ref.current!;
    const at = (e: Event) => setAnchor((e as CustomEvent<MenuAnchor>).detail);
    el.addEventListener("k-context", at);
    return () => el.removeEventListener("k-context", at);
  }, []);
  return (
    <div ref={ref} style={{ position: "relative" }} data-k-menu="">
      <IconButton label={label} icon={icon} variant={variant} size={size} className={buttonClass} aria-haspopup="menu" aria-expanded={!!anchor}
        onClick={e => {
          const button = e.currentTarget;
          const r = button.getBoundingClientRect();
          setAnchor(anchor ? null : { source: button, button, x: r[align], y: r.bottom + 6, right: align === "right" });
        }} />
      <MenuList anchor={anchor} label={label} items={items} close={() => setAnchor(null)} />
    </div>
  );
}

type Context = ReturnType<typeof contextTarget>;
/** The standalone admin UI can still install just row menus. The launcher supplies its own
 *  field, selection and link actions, keeping Tauri out of the shared admin package. */
export function useRowContextMenu(show?: (target: Context, anchor: MenuAnchor) => void) {
  useClientLayoutEffect(() => {
    const open = (el: Element, point?: MenuPoint) => {
      const deck = el.closest("[data-deck-root]");
      const selection = window.getSelection();
      const text = selection && !selection.isCollapsed && selection.containsNode(el, true) ? selection.toString() : "";
      const target = contextTarget(el, text);
      if (target.kind === "none" || (!show && target.kind !== "more")) return false;
      if (target.kind === "field") target.field.focus({ preventScroll: true });
      const focused = document.activeElement;
      const source = deck && focused && deck.contains(focused) ? focused : el;
      const rect = source.getBoundingClientRect();
      const restore = focused === document.body && target.kind === "more" ? target.trigger.querySelector("button") : focused;
      const anchor = { source, restore: !point || deck ? source : restore,
        ...(point && !deck ? point : { x: rect.left, y: rect.bottom }) };
      if (target.kind === "more") target.trigger.dispatchEvent(new CustomEvent("k-context", { detail: anchor }));
      else show?.(target, anchor);
      return true;
    };
    const pointer = (e: MouseEvent) => {
      const point = e instanceof MouseEvent ? { x: e.clientX, y: e.clientY } : undefined;
      if (e.target instanceof Element && open(e.target, point)) e.preventDefault();
    };
    const keyboard = (e: KeyboardEvent) => {
      if (active) { menuKeys(e); return; }
      if (!contextKey(e) || !(e.target instanceof Element)) return;
      // Deck owns Start (ContextMenu and F10). Its text inputs keep normal edit keys.
      if (e.target.closest("[data-deck-root]") && !e.target.matches(fieldSelector) && e.key === "ContextMenu") return;
      if (open(e.target)) { e.preventDefault(); e.stopImmediatePropagation(); }
    };
    document.addEventListener("contextmenu", pointer);
    window.addEventListener("keydown", keyboard, true);
    return () => {
      document.removeEventListener("contextmenu", pointer);
      window.removeEventListener("keydown", keyboard, true);
    };
  }, [show]);
}
