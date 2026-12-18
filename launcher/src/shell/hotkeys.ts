// Global shortcut hygiene (33.12 O5): the Command Palette's Ctrl/⌘K and "/" never fire while the player types
// (an IME composition, a text field, a select, contenteditable), on key auto-repeat, or with extra modifiers.
// DOM-free (duck-typed targets) so it is unit-tested without a browser.

type Targetish = { tagName?: unknown; isContentEditable?: unknown; closest?: unknown } | null | undefined;

/** True for text the player types into: inputs, text areas, selects and contenteditable. */
export function isEditableTarget(el: EventTarget | null | undefined): boolean {
  const e = el as Targetish;
  if (!e || typeof e.tagName !== "string") return false;
  return e.isContentEditable === true || /^(INPUT|TEXTAREA|SELECT)$/i.test(e.tagName);
}

function inside(el: EventTarget | null | undefined, selector: string): boolean {
  const e = el as Targetish;
  return !!e && typeof e.closest === "function" && !!(e.closest as (s: string) => unknown).call(e, selector);
}

export const PALETTE_SELECTOR = '[data-testid="command-palette"]';

export type ShortcutKey = Pick<KeyboardEvent, "key" | "code" | "ctrlKey" | "metaKey" | "altKey" | "shiftKey" | "isComposing" | "repeat" | "defaultPrevented"> & {
  target: EventTarget | null;
};

/** Which palette shortcut a key press is, if any: "mod-k" (Ctrl+K or ⌘K alone; also inside the palette, to close
 *  it) or "slash" ("/" with no Ctrl/⌘/Alt, Hearth Dusk only, never inside the palette). */
export function paletteShortcut(e: ShortcutKey, newLook: boolean): "mod-k" | "slash" | null {
  if (e.defaultPrevented || e.isComposing || e.repeat || e.key === "Process" || e.key === "Dead") return null;
  const inPalette = inside(e.target, PALETTE_SELECTOR);
  if (isEditableTarget(e.target) && !inPalette) return null;
  const isK = e.key === "k" || e.key === "K" || e.code === "KeyK";
  if (isK && e.ctrlKey !== e.metaKey && !e.altKey && !e.shiftKey) return "mod-k";
  if (newLook && e.key === "/" && !e.ctrlKey && !e.metaKey && !e.altKey && !inPalette) return "slash";
  return null;
}
