// Keeping the mod details panel and the row it shows in view (pages/mods/MainList.tsx). The panel never lies over the
// list: beside it where the Play column is wide enough, under it where it is not (theme/base.css). Either way it takes
// room the list had (its width or its height), so the list's visible part changes as the panel opens, and a row low in
// the list could be left outside it. These helpers put the row back in sight and, in a short window where the column
// around the list scrolls, bring the panel into sight with it.

/** A vertical span in viewport pixels (a rect's top and bottom). */
export interface Span {
  top: number;
  bottom: number;
}

/** How far a scroller has to move (px, positive = down) for `span` to sit inside `view`: 0 when it already does, else
 *  the least that does it. A span taller than the view lines its top up with the view's top. */
export function shiftToShow(span: Span, view: Span, margin = 0): number {
  const room = view.bottom - view.top - 2 * margin;
  if (span.bottom - span.top > room || span.top < view.top + margin) return span.top - (view.top + margin);
  if (span.bottom > view.bottom - margin) return span.bottom - (view.bottom - margin);
  return 0;
}

/** The nearest ancestor that scrolls vertically (the Play page's column around the list in a short window). */
export function scrollParentOf(el: HTMLElement): HTMLElement | null {
  for (let p = el.parentElement; p; p = p.parentElement) {
    const o = getComputedStyle(p).overflowY;
    if (o === "auto" || o === "scroll") return p;
  }
  return null;
}

/** After the details panel opened (or moved to another row): the row shows inside the list's own view, and inside the
 *  column's; where the column scrolls and the row and the panel fit in it together, it shows both, else the row. Only
 *  the list and its nearest scrolling ancestor move, by the least that is needed: never an ancestor above them, and
 *  nothing moves when the row and the panel are in sight already. */
export function revealDetail(list: HTMLElement, row: HTMLElement, panel: HTMLElement | null): void {
  list.scrollTop += shiftToShow(row.getBoundingClientRect(), list.getBoundingClientRect(), 2);
  const column = scrollParentOf(list);
  if (!column) return;
  const view = column.getBoundingClientRect();
  const r = row.getBoundingClientRect();
  const p = panel?.getBoundingClientRect();
  const both = p ? { top: Math.min(r.top, p.top), bottom: Math.max(r.bottom, p.bottom) } : r;
  column.scrollTop += shiftToShow(both.bottom - both.top <= view.bottom - view.top ? both : r, view);
}

/** Something around the list changed size while the panel shows `row` (the undo strip after a switch, the summary
 *  above the list, the window): if the row is still in the list's view, even cut by its edge, it and the panel are brought
 *  back into sight as when the panel opened (revealDetail); a row wholly out of the list's view (scrolled away by the
 *  player) is left where it is. */
export function keepRowWhole(list: HTMLElement, row: HTMLElement, panel: HTMLElement | null): void {
  const r = row.getBoundingClientRect();
  const v = list.getBoundingClientRect();
  if (r.bottom <= v.top || r.top >= v.bottom) return;
  revealDetail(list, row, panel);
}

/** The roles whose controls move with Up/Down/Home/End themselves (a slider, a select, a tab strip, an open menu...). */
const ARROW_ROLES = ["slider", "spinbutton", "listbox", "option", "combobox", "textbox", "searchbox", "tablist", "tab",
  "radiogroup", "radio", "menu", "menubar", "menuitem", "menuitemcheckbox", "menuitemradio", "tree", "treeitem", "grid",
  "gridcell", "treegrid", "scrollbar"].map((r) => `[role="${r}"]`).join(", ");

/** (33.23) Whether the focused `el` uses the arrow keys itself, so the Mods list must leave them to it: a text field,
 *  a select, an editable text, a control of one of ARROW_ROLES, or a scroll area that has the focus and can scroll. A
 *  plain button or link (the details panel's actions) has no use for them: Up/Down there go through the list. */
export function keepsArrows(el: HTMLElement): boolean {
  if (/^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName) || el.isContentEditable) return true;
  if (el.closest(ARROW_ROLES)) return true;
  const o = getComputedStyle(el).overflowY;
  return (o === "auto" || o === "scroll") && el.scrollHeight > el.clientHeight + 1;
}
