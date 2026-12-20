/** The window's capture listener (ui/webviewMenuGuard.ts, main.tsx's first import): cancels the webview's own menu
 *  (Reload, Back, Inspect) even where a target stops propagation, and leaves the event itself to the launcher's menus,
 *  Leaflet and the skill tree. `dev` (tauri dev, the Vite server; never a release build) keeps the webview's menu, with
 *  Inspect, on Ctrl+Shift+right-click, and no launcher menu opens over it. */
export function suppressWebviewMenu(event: Event, dev = false) {
  const { ctrlKey, shiftKey } = event as MouseEvent;
  if (dev && ctrlKey && shiftKey) { event.stopImmediatePropagation(); return; }
  event.preventDefault();
}

// Menu geometry uses the rendered size (including translations and font scaling).
export interface MenuPoint { x: number; y: number }
export function menuPosition(point: MenuPoint, width: number, height: number, screenW: number, screenH: number, aboveY = point.y, alignRight = false) {
  const edge = 8;
  const below = screenH - point.y - edge;
  const above = aboveY - edge;
  const flip = height > below && above > below;
  const right = alignRight || point.x + width > screenW - edge;
  const maxHeight = Math.max(0, Math.min(screenH - 2 * edge, flip ? above : below));
  const left = Math.max(edge, Math.min(point.x - (right ? width : 0), screenW - width - edge));
  const shown = Math.min(maxHeight, height);
  const top = Math.max(edge, Math.min(screenH - edge - shown, flip ? aboveY - shown : point.y));
  return { left, top, maxHeight, transformOrigin: `${right ? "right" : "left"} ${flip ? "bottom" : "top"}` };
}

export function contextKey(e: Pick<KeyboardEvent, "key" | "shiftKey" | "ctrlKey" | "altKey" | "metaKey">) {
  return !e.ctrlKey && !e.altKey && !e.metaKey && (e.key === "ContextMenu" || (e.key === "F10" && e.shiftKey));
}

export function menuIndex(key: string, at: number, count: number) {
  if (!count) return -1;
  switch (key) {
    case "ArrowDown": return (at + 1) % count;
    case "ArrowUp": return at <= 0 ? count - 1 : at - 1;
    case "Home": return 0;
    case "End": return count - 1;
    default: return -1;
  }
}

export const rowSelector = "[data-menu-row], li, tr, [role='row'], [role='listitem'], .k-list-item";
export const fieldSelector = "textarea, input:is(:not([type]), [type=text], [type=search], [type=url], [type=tel], [type=email], [type=password], [type=number])";
const owned = ".leaflet-container, .ka-map-menu, .ke-node, .skilltree .node, [inert], .k-popover[role=menu]";

/** Return just this row's controls. A nested list can have a More button of its own. */
export function rowControls(row: Element, selector: string) {
  return [...row.querySelectorAll<HTMLElement>(selector)].filter(el => el.closest(rowSelector) === row);
}

export function contextTarget(el: Element, selection: string) {
  if (el.closest(owned)) return { kind: "none" } as const;
  if (el.matches(fieldSelector)) return el.matches(":disabled")
    ? { kind: "none" } as const
    : { kind: "field", field: el as HTMLInputElement | HTMLTextAreaElement } as const;
  if (el.closest("select, option, [contenteditable=true]")) return { kind: "none" } as const;
  if (selection) return { kind: "copy", text: selection } as const;
  const link = el.closest<HTMLElement>("[data-menu-link], a[href^='https://']");
  if (link) return { kind: "link", link, url: link.dataset.menuLink ?? link.getAttribute("href")! } as const;
  const value = el.closest<HTMLElement>("[data-menu-copy], code, .k-mono, .kst-mono, .deck-mono, .deck-code, .deck-nl-badge.mono, .k-code-block, .k-danger-word");
  // The server mod's name and id already share a menu containing Copy id.
  if (value && !value.matches("button, input, textarea, select, .k-srv-mod-name .k-name-id > .k-mono")) {
    const text = value.dataset.menuCopy ?? value.textContent?.trim();
    if (text && text !== "—" && text !== "-") return { kind: "copy", text } as const;
  }
  const row = el.closest(rowSelector);
  const trigger = el.closest<HTMLElement>("[data-k-menu]") ?? (row && rowControls(row, "[data-k-menu]")[0]);
  if (trigger && !trigger.querySelector("button")?.disabled) return { kind: "more", trigger } as const;
  if (row) {
    const actions = rowControls(row, "[data-menu-action]");
    if (row.matches("[data-menu-action]")) actions.unshift(row as HTMLElement);
    // A menu of just the control under the pointer would only repeat its left click.
    if (actions.some(action => !action.contains(el))) return { kind: "actions", actions } as const;
  }
  return { kind: "none" } as const;
}
