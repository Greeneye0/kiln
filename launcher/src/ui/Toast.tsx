// Toasts, bottom left: `toast.ok("Saved")`, `toast.error(err)`, `toast.info(...)`; <Toaster/> lives in the shell.
// A small-caps title, one line at most, and buttons when there is something to do (`{ actions: [{ label: "Show",
// onClick }] }`). They go after 2.6 s (8 s with buttons); errors stay until closed. A button closes its toast.
// Notices that stay (errors, `ms: 0`): the same one again shows once, as the newest; past eight, the oldest fold into
// one "N earlier notices" item that keeps all of their text. The newest is scrolled into view. A notice never takes
// the screen: a long detail shows its first lines and "Show all" (the stack itself is capped too, and scrolls).
// `close` is the player closing a notice (its close button or one of its buttons; the Deck's notice dialog): its
// `onClosed` runs then, with those of the notices it took in (the same text pushed again, the ones folded into it).
// Rendering a notice, or the window going away, never runs it.
// (0.2.0-dev.33.12, HTR O1) From CLOSE_ALL_FROM cards on, a "Close all" tray comes out from behind the stack (it sits in
// a fixed dock above the stack's scroller, so it is never clipped); it closes every card shown at that moment the way
// their close buttons do (`closeAll`), never running a card's own buttons (Undo, Details). A card the player closed, or
// that ran out, leaves (160 ms) before the stack closes up behind it (FLIP, 200 ms); reduced motion: at once.
// (O3) A card with a detail puts its buttons on a row under the text, so the title has the toast's whole width.
// (0.2.0-dev.33.25, HTR) Undo is never a notice's only button: HTR nearly clicked it by reflex after adding Shaper 1.6.1,
// taking it for OK. An Undo action is marked (`undoAction(onClick)`, ToastAction.undo); a notice that has one shows a
// plain OK first, its primary button, which only closes it (`close`: onClosed runs). The other buttons follow in their
// order, and Undo goes last, quiet (ghost). Same in the folded "Earlier" notices and the Deck's notice dialog. OK adds
// nothing to a card's life: 8 s with buttons, or the caller's ms. Three or more buttons with that OK go on the row
// under the title even without a detail, and wrap there. A notice without Undo is drawn as before.
// (33.25) In the folded "Earlier" list every entry has its own OK and Undo: a screen reader hears each button with its
// notice's title ("OK: Updated Shaper"), the visible labels stay as they are.
import { X } from "lucide-react";
import { isValidElement, useEffect, useLayoutEffect, useRef, useState, type FocusEvent, type ReactNode } from "react";
import { create } from "zustand";
import { toKilnError, type PlacementCleanup } from "../api/shared";
import { t, useT } from "../i18n";
import { errorText } from "./format";
import { prefersReducedMotion } from "./motion";

export type ToastKind = "ok" | "err" | "info";
export interface ToastAction {
  label: string;
  onClick: () => void;
  /** (33.25) It undoes what the notice reports: drawn last and quiet, after a plain OK the notice gets for it.
   *  Use `undoAction`. */
  undo?: true;
}

/** (33.25, HTR) The Undo button of a notice (common.undo, or the caller's own label): the card adds a primary OK before
 *  it. */
export const undoAction = (onClick: () => void, label: string = t("common.undo")): ToastAction => ({ label, onClick, undo: true });

/** A button a card draws: OK (`ok`: only closes), one of its actions, or its quiet Undo. `run`: what a click does. */
export interface ToastButton {
  key: string;
  label: string;
  className: string;
  ok?: true;
  run: () => void;
}

/** (33.25, HTR) The buttons of notice `item`, in order: with an Undo among its actions, a primary OK first, then its
 *  other actions in their order, then the Undo (ghost); without one, its actions as they are. Every button closes the
 *  notice first (`close`), then runs its action; OK has none. */
export function toastButtons(item: Pick<ToastItem, "id" | "actions">, close: (id: number) => void): ToastButton[] {
  const actions = item.actions ?? [];
  const undo = actions.some((a) => a.undo);
  const ordered = undo ? [...actions.filter((a) => !a.undo), ...actions.filter((a) => a.undo)] : actions;
  const out: ToastButton[] = ordered.map((a, i) => ({
    key: `${i}:${a.label}`, label: a.label, className: a.undo ? "k-btn k-btn-s k-btn-ghost k-toast-undo" : "k-btn k-btn-s",
    run: () => { close(item.id); a.onClick(); },
  }));
  if (undo) out.unshift({ key: "ok", label: t("common.ok"), className: "k-btn k-btn-s k-btn-primary k-toast-ok", ok: true, run: () => close(item.id) });
  return out;
}
export interface ToastItem {
  id: number;
  kind: ToastKind;
  title: ReactNode;
  detail?: ReactNode;
  actions?: ToastAction[];
  /** Persistent recovery instructions and errors are never evicted by later notifications. */
  persistent?: boolean;
  /** A persistent notice pushed again with the same text shows once, as the newest: how many times it came. */
  count?: number;
  /** The oldest persistent notices beyond MAX_PERSISTENT, folded into this one item, oldest first: its detail holds
   *  every one's title and detail, so nothing a notice said is lost. */
  folded?: ToastItem[];
  /** Runs when the player closes the notice (`close`): shell/notices.ts remembers its sentences as seen then. A notice
   *  that took in others (the same text again, a fold) runs theirs too. */
  onClosed?: () => void;
  /** What the notice says, as keys (shell/notices.ts: game and sentence): `openLines` tells what is open now. */
  lines?: string[];
  /** (33.12) Sentences of a text `detail` that say the same whichever card says them (a package's "not needed" loader
   *  note): a newer card saying one too takes it from the older cards, so a batch of adds says it once, in the newest.
   *  Never a warning: those stay with the card they are about. */
  shared?: string[];
}
export interface ToastOptions {
  actions?: ToastAction[];
  /** How long it stays (ms; 0: until closed). */
  ms?: number;
  /** Runs when the player closes it (see ToastItem.onClosed). */
  onClosed?: () => void;
  /** Its keys (see ToastItem.lines). */
  lines?: string[];
  /** Sentences of its detail that newer cards may take over (see ToastItem.shared). */
  shared?: string[];
}

interface ToastStore {
  items: ToastItem[];
  /** The last Close all: how many notices it closed (the Toaster says so to a screen reader), counted up per Close all. */
  closedAll: { count: number; seq: number } | null;
  push: (t: Omit<ToastItem, "id" | "persistent" | "count" | "folded">, ms?: number) => number;
  dismiss: (id: number) => void;
  close: (id: number) => void;
  /** (33.12, HTR O1) Closes these cards (ids taken when the player asked: `closableIds`) the way `close` does, in one
   *  update: every one's `onClosed` runs, a fold's notices' too, top to bottom. Never a card's buttons (Undo, Details).
   *  A card pushed later is not among them and stays. -> how many notices it closed. */
  closeAll: (ids: number[]) => number;
}

/** Persistent notices shown one by one; the older ones fold into one "N earlier notices" item. */
const MAX_PERSISTENT = 8;

/** (33.12, HTR O1) The Close all tray shows from this many cards in the stack on (each card counts one, the "N earlier
 *  notices" fold too). HTR said "a certain amount"; the front desk confirms 2 or 3 with him. */
export const CLOSE_ALL_FROM = 3;
/** How long a card takes to leave (ui.css .k-toast-gone). */
export const TOAST_EXIT_MS = 160;
/** Close all: the cards leave top first, this far apart, all of them started within CLOSE_ALL_SPREAD (8 cards: 28 ms). */
const CLOSE_ALL_STAGGER = 28;
const CLOSE_ALL_SPREAD = 196;
/** The stack closing up behind a card that left (and the tray riding along). */
const FLIP_MS = 200;
const FLIP_EASE = "cubic-bezier(.22, 1, .36, 1)";

/** The gap between two cards leaving in one Close all of `n` cards (ms). */
export const closeAllStagger = (n: number) => (n > 1 ? Math.min(CLOSE_ALL_STAGGER, CLOSE_ALL_SPREAD / (n - 1)) : 0);

/** What a Close all of `items` (the store's top-level cards) closes: every card shown now, errors and short-lived ones
 *  too, in stack order (top first). */
export function closableIds(items: readonly Pick<ToastItem, "id">[]): number[] {
  return items.map((i) => i.id);
}

/** How many notices `items` hold: a fold counts each notice in it. */
export function noticeCount(items: readonly Pick<ToastItem, "folded">[]): number {
  return items.reduce((n, i) => n + (i.folded?.length || 1), 0);
}

/** Cards the player closed (or that ran out) leave with an animation (the Toaster reads this): id -> when it starts
 *  leaving (ms after the close) and its batch (one Close all is one batch). Folds, repeats and a cleared store vanish at
 *  once, as before. Entries older than a few seconds go (the Deck draws no stack, so nothing else removes them). */
const leaving = new Map<number, { delay: number; batch: number; at: number }>();
let batches = 0;
function markLeaving(ids: number[], stagger = 0) {
  const now = Date.now();
  for (const [id, l] of leaving) if (now - l.at > 5000) leaving.delete(id);
  const batch = ++batches;
  ids.forEach((id, i) => leaving.set(id, { delay: Math.round(i * stagger), batch, at: now }));
}

/** A title or detail as text, when it is plain text (only those can be compared; anything else is never "the same"). */
const plain = (n: ReactNode): string | null => (n == null || n === false ? "" : typeof n === "string" || typeof n === "number" ? String(n) : null);
const same = (a: Pick<ToastItem, "kind" | "title" | "detail">, b: Pick<ToastItem, "kind" | "title" | "detail">) => {
  const ti = plain(a.title);
  const d = plain(a.detail);
  return a.kind === b.kind && ti !== null && d !== null && ti === plain(b.title) && d === plain(b.detail);
};

const times = (i: ToastItem) => ((i.count ?? 1) > 1 ? t("ui.toast.times", { count: i.count }) : "");

/** The words of a notice's title (a string, or elements around strings), for an accessible name: "" when it has none. */
export function titleText(node: ReactNode): string {
  if (node == null || typeof node === "boolean") return "";
  if (typeof node === "string" || typeof node === "number" || typeof node === "bigint") return String(node);
  if (Array.isArray(node)) return node.map(titleText).join("");
  if (isValidElement<{ children?: ReactNode }>(node)) return titleText(node.props.children);
  return "";
}

/** (33.25) The accessible name of a button of a folded notice: its label and the notice's title ("OK: Updated Shaper").
 *  Without words in the title, none (the label is the name). */
export function earlierButtonName(label: string, title: ReactNode): string | undefined {
  const words = titleText(title).replace(/\s+/g, " ").trim();
  return words ? t("ui.toast.earlierButton", { button: label, title: words }) : undefined;
}

/** The folded notices, each with its title, detail and buttons. */
function Earlier({ items }: { items: ToastItem[] }) {
  useT();
  return (
    <>
      {items.map((i) => (
        <div key={i.id} className="k-toast-earlier" data-kind={i.kind}>
          <span className="k-toast-earlier-title">{i.title}{times(i)}</span>
          {!!i.detail && <> {i.detail}</>}
          {!!i.actions?.length && (
            <span className="k-toast-actions">
              {toastButtons(i, (id) => useToasts.getState().close(id)).map((b) => (
                <button key={b.key} type="button" className={b.className} aria-label={earlierButtonName(b.label, i.title)} onClick={b.run}>{b.label}</button>
              ))}
            </span>
          )}
        </div>
      ))}
    </>
  );
}

const fold = (folded: ToastItem[], id: number): ToastItem => ({
  id, kind: folded.some((i) => i.kind === "err") ? "err" : "info", persistent: true, folded,
  title: t("ui.toast.earlier", { count: folded.length }), detail: <Earlier items={folded} />,
});

/** `i` without the shared sentences a newer card says (ToastItem.shared): a text detail loses them, and is gone when
 *  nothing else was in it. */
function unsay(i: ToastItem, said: readonly string[]): ToastItem {
  const gone = i.shared?.filter((x) => said.includes(x));
  if (!gone?.length || typeof i.detail !== "string") return i;
  let detail = i.detail;
  for (const x of gone) detail = detail.split(x).join(" ");
  detail = detail.replace(/\s+/g, " ").trim();
  const shared = i.shared!.filter((x) => !said.includes(x));
  return { ...i, detail: detail || undefined, shared: shared.length ? shared : undefined };
}

/** `items` without the notices `drop` matches, top level or folded (a fold left empty goes); `found`: what went. */
function without(items: ToastItem[], drop: (i: ToastItem) => boolean, found: ToastItem[] = []): ToastItem[] {
  return items.flatMap((i) => {
    if (!i.folded) {
      if (!drop(i)) return [i];
      found.push(i);
      return [];
    }
    if (drop(i)) { found.push(i); return []; }
    const rest = i.folded.filter((f) => {
      if (!drop(f)) return true;
      found.push(f);
      return false;
    });
    return rest.length === i.folded.length ? [i] : rest.length ? [fold(rest, i.id)] : [];
  });
}

let seq = 0;
export const useToasts = create<ToastStore>((set, get) => ({
  items: [],
  closedAll: null,
  push: (next, ms) => {
    const id = ++seq;
    const life = ms ?? (next.kind === "err" ? 0 : next.actions?.length ? 8000 : 2600);
    const persistent = life === 0;
    // the same persistent notice again: one copy, the newest, that counts how often it came
    const repeats: ToastItem[] = [];
    let items = persistent ? without(get().items, (i) => !!i.persistent && !i.folded && same(i, next), repeats) : get().items;
    // a note this card says too goes from the older cards (once per batch, in the newest)
    const said = typeof next.detail === "string" ? (next.shared ?? []).filter((x) => (next.detail as string).includes(x)) : [];
    if (said.length) items = items.map((i) => unsay(i, said));
    const count = repeats.reduce((n, i) => n + (i.count ?? 1), 1);
    // the new copy takes in what the ones it replaces would have done when closed, and what they said
    const closers = [...repeats.map((r) => r.onClosed), next.onClosed].filter((f): f is () => void => !!f);
    const lines = [...new Set([...repeats.flatMap((r) => r.lines ?? []), ...(next.lines ?? [])])];
    const merged = { onClosed: closers.length ? () => closers.forEach((f) => f()) : undefined, lines: lines.length ? lines : undefined };
    items = [...items, { ...next, ...merged, id, persistent, ...(count > 1 ? { count } : {}) }];
    // at most MAX_PERSISTENT persistent entries: the oldest fold into one, whose text keeps all of theirs
    const old = items.find((i) => i.folded);
    const loose = items.filter((i) => i.persistent && !i.folded);
    if (loose.length + (old ? 1 : 0) > MAX_PERSISTENT) {
      const moving = new Set(loose.slice(0, loose.length - (MAX_PERSISTENT - 1)).map((i) => i.id));
      const folded = fold([...(old?.folded ?? []), ...loose.filter((i) => moving.has(i.id))], old?.id ?? ++seq);
      items = [folded, ...items.filter((i) => i !== old && !moving.has(i.id))];
    }
    const transient = new Set(items.filter((i) => !i.persistent).slice(-4).map((i) => i.id));
    set({ items: items.filter((i) => i.persistent || transient.has(i.id)) });
    if (life > 0) setTimeout(() => get().dismiss(id), life);
    return id;
  },
  dismiss: (id) => {
    if (get().items.some((i) => i.id === id)) markLeaving([id]);
    set({ items: without(get().items, (i) => i.id === id) });
  },
  close: (id) => {
    const found: ToastItem[] = [];
    if (get().items.some((i) => i.id === id)) markLeaving([id]);
    set({ items: without(get().items, (i) => i.id === id, found) });
    for (const f of found) for (const n of [f, ...(f.folded ?? [])]) n.onClosed?.();
  },
  closeAll: (ids) => {
    const want = new Set(ids);
    const before = get().items;
    const found: ToastItem[] = [];
    const items = without(before, (i) => want.has(i.id), found);
    if (!found.length) return 0;
    const top = before.filter((i) => want.has(i.id)).map((i) => i.id);
    markLeaving(top, closeAllStagger(top.length));
    const count = noticeCount(found);
    set({ items, closedAll: { count, seq: (get().closedAll?.seq ?? 0) + 1 } });
    for (const f of found) for (const n of [f, ...(f.folded ?? [])]) n.onClosed?.();
    return count;
  },
}));

/** Closes every card shown now (the Close all tray, the Deck's Y, the command palette). -> how many notices it closed. */
export function closeAllToasts(): number {
  const s = useToasts.getState();
  return s.closeAll(closableIds(s.items));
}

/** The keys (ToastItem.lines) of every notice open now, folded ones too. */
export function openLines(): Set<string> {
  return new Set(useToasts.getState().items.flatMap((i) => [i, ...(i.folded ?? [])]).flatMap((n) => n.lines ?? []));
}

/** Imperative toasts. `error` takes anything a command rejects with (KilnError) and shows its message. */
export const toast = {
  ok: (title: ReactNode, detail?: ReactNode, o: ToastOptions = {}) => useToasts.getState().push({ kind: "ok", title, detail, actions: o.actions, onClosed: o.onClosed, lines: o.lines, shared: o.shared }, o.ms),
  info: (title: ReactNode, detail?: ReactNode, o: ToastOptions = {}) => useToasts.getState().push({ kind: "info", title, detail, actions: o.actions, onClosed: o.onClosed, lines: o.lines, shared: o.shared }, o.ms),
  error: (e: unknown, title?: ReactNode) => {
    const k = toKilnError(e);
    const text = errorText(k);
    return useToasts.getState().push({ kind: "err", title: title ?? text, detail: title ? text : k.code !== "internal" ? k.code : undefined });
  },
  dismiss: (id: number) => useToasts.getState().dismiss(id),
};

/** Retained mod folders are a safety decision, not a clean removal. Keep the paths and recovery steps visible
 * until dismissed (also available in the uninstall task's structured result). */
export function notifyPlacementCleanup(report: PlacementCleanup | null | undefined) {
  // what the mods wrote into the copies that went is kept, and the player is told where (the backend's sentences)
  if (report?.keptFiles?.length) toast.info(t("ui.toast.keptFiles"), report.keptFiles.join(" "), { ms: 0 });
  if (!report?.retained.length) return;
  const detail = report.retained.map((r) => `${r.path}: ${r.reason}`).join("; ");
  toast.info(t("ui.toast.keptFolders"), t("ui.toast.keptFoldersDetail", { detail }), { ms: 0 });
}

/** A toast's detail: its first lines (ui.css caps the height), and "Show all" when there is more, which opens all
 *  of it (scrolling inside the toast when even that is long). `foot`: the card's buttons, on the row under it (O3),
 *  beside "Show all". */
function Detail({ children, foot }: { children: ReactNode; foot?: ReactNode }) {
  const t = useT();
  const ref = useRef<HTMLDivElement>(null);
  const [long, setLong] = useState(false);
  const [open, setOpen] = useState(false);
  useLayoutEffect(() => {
    const el = ref.current;
    if (el && !open) setLong(el.scrollHeight > el.clientHeight + 1);
  }, [children, open]);
  const more = long || open;
  return (
    <>
      <div ref={ref} className="k-toast-detail" data-open={open ? "" : undefined} data-cut={long && !open ? "" : undefined}>{children}</div>
      {(more || !!foot) && (
        <div className="k-toast-foot">
          {more && <button type="button" className="k-link k-toast-more" aria-expanded={open} onClick={() => setOpen(!open)}>{open ? t("ui.toast.showLess") : t("ui.toast.showAll")}</button>}
          {foot}
        </div>
      )}
    </>
  );
}

/** A card of the stack, or (`gone`) one leaving it: then it is only a picture of what it said, out of reach of the
 *  keyboard, pointer and screen readers, without the classes that find a live card (.k-toast, .k-toast-<kind>).
 *  Exported for the unit tests. */
export function ToastCard({ item, gone, close }: { item: ToastItem; gone?: { delay: number }; close: (id: number) => void }) {
  const t = useT();
  const buttons = toastButtons(item, close);
  const actions = buttons.length > 0 && (
    <div className="k-toast-actions">
      {buttons.map((b) => (
        <button key={b.key} type="button" className={b.className} onClick={b.run}>{b.label}</button>
      ))}
    </div>
  );
  // (O3) with a detail, the buttons go on their own row under it: the title gets the card's whole width. (33.25) So do
  // three or more with the OK an Undo brings (OK · Load it · Undo), which would leave the title a sliver beside them.
  const below = !!item.detail || (!!buttons[0]?.ok && buttons.length > 2);
  const live = gone ? { className: "k-toast-gone", "data-leaving": "", "aria-hidden": true, inert: "", style: { ["--k-leave-delay" as string]: `${gone.delay}ms` } }
    : { className: `k-toast k-toast-${item.kind}`, role: item.kind === "err" ? "alert" : "status" };
  return (
    <div {...(live as Record<string, unknown>)} data-kind={item.kind} data-toast-id={item.id}>
      <div className="k-toast-body">
        <div className="k-toast-title">{item.title}{times(item)}</div>
        {item.detail ? <Detail foot={below ? actions : undefined}>{item.detail}</Detail> : below && <div className="k-toast-foot">{actions}</div>}
      </div>
      {!below && actions}
      <button type="button" className="k-toast-close" aria-label={t("common.dismiss")} title={t("common.dismiss")} onClick={() => close(item.id)}><X size={14} /></button>
    </div>
  );
}

/** One row the Toaster draws: a card of the store, or one that left it and is still leaving (`gone`). */
interface Row { item: ToastItem; gone?: { delay: number; batch: number } }

/** The rows to draw for `items`: the store's cards in its order, and each card that left it to leave (marked by
 *  close/dismiss/closeAll, and `animate`) where it was, before the card that followed it. */
function rowsFor(prev: Row[], items: ToastItem[], animate: boolean): Row[] {
  const live = new Set(items.map((i) => i.id));
  const rows: Row[] = items.map((item) => ({ item }));
  if (!animate) return rows;
  prev.forEach((r, i) => {
    if (live.has(r.item.id)) return;
    const l = r.gone ?? leaving.get(r.item.id);
    if (!l) return;
    const anchor = prev.slice(i + 1).find((n) => live.has(n.item.id));
    const at = anchor ? rows.findIndex((x) => !x.gone && x.item.id === anchor.item.id) : rows.length;
    rows.splice(at < 0 ? rows.length : at, 0, { item: r.item, gone: { delay: l.delay, batch: l.batch } });
  });
  return rows;
}

export function Toaster() {
  const t = useT();
  const { items, close, closedAll } = useToasts();
  const reduced = prefersReducedMotion();
  // the rows drawn: the store's cards plus the ones still leaving (kept with the items they were made from)
  const [view, setView] = useState<{ items: ToastItem[]; rows: Row[] }>(() => ({ items, rows: items.map((item) => ({ item })) }));
  let rows = view.rows;
  if (view.items !== items) {
    rows = rowsFor(view.rows, items, !reduced);
    setView({ items, rows });
  }
  const dock = useRef<HTMLDivElement>(null);
  // the newest is at the bottom: keep it in view when the stack is taller than the window
  const box = useRef<HTMLDivElement>(null);
  const newest = items.reduce((n, i) => Math.max(n, i.id), 0);
  useLayoutEffect(() => {
    if (box.current) box.current.scrollTop = box.current.scrollHeight;
  }, [newest]);

  // a batch of leaving cards goes when its last one has left; then the cards that stay close up (FLIP) and the tray
  // rides along
  const timers = useRef(new Map<number, number>());
  const flipFrom = useRef<Map<Element, number> | null>(null);
  useEffect(() => {
    for (const r of rows) {
      if (!r.gone || timers.current.has(r.gone.batch)) continue;
      const batch = r.gone.batch;
      const last = Math.max(...rows.filter((x) => x.gone?.batch === batch).map((x) => x.gone!.delay));
      timers.current.set(batch, window.setTimeout(() => {
        timers.current.delete(batch);
        const from = new Map<Element, number>();
        dock.current?.querySelectorAll(".k-toast, .k-toast-tray").forEach((el) => from.set(el, el.getBoundingClientRect().top));
        flipFrom.current = from;
        for (const [id, l] of leaving) if (l.batch === batch) leaving.delete(id);
        setView((v) => ({ items: v.items, rows: v.rows.filter((x) => x.gone?.batch !== batch) }));
      }, last + TOAST_EXIT_MS));
    }
  }, [rows]);
  useEffect(() => () => {
    for (const id of timers.current.values()) clearTimeout(id);
    timers.current.clear();
  }, []);
  useLayoutEffect(() => {
    const from = flipFrom.current;
    flipFrom.current = null;
    if (!from || prefersReducedMotion()) return;
    for (const [el, top] of from) {
      if (!el.isConnected || typeof (el as HTMLElement).animate !== "function") continue;
      const dy = top - el.getBoundingClientRect().top;
      // `translate`, not `transform`: it adds to a card's entrance and the tray's own slide instead of replacing them
      if (Math.abs(dy) >= 0.5) el.animate([{ translate: `0 ${dy}px` }, { translate: "0 0" }], { duration: FLIP_MS, easing: FLIP_EASE });
    }
  });

  // (HTR O1) the Close all tray: out from CLOSE_ALL_FROM cards on, and while a Close all's cards are still leaving
  const [closing, setClosing] = useState(false);
  const closingTimer = useRef(0);
  useEffect(() => () => clearTimeout(closingTimer.current), []);
  const out = items.length >= CLOSE_ALL_FROM;
  const shown = out || closing;
  const shownCount = useRef(0);
  if (out) shownCount.current = noticeCount(items);
  const count = shownCount.current;

  // focus: where it was before it came into the stack, to go back there when the stack it was in goes
  const prior = useRef<HTMLElement | null>(null);
  const onFocus = (e: FocusEvent<HTMLDivElement>) => {
    const from = e.relatedTarget as HTMLElement | null;
    if (!from || !dock.current?.contains(from)) prior.current = from;
  };
  const closeAllNow = () => {
    const ids = closableIds(useToasts.getState().items);
    if (!ids.length) return;
    const inside = !!dock.current?.contains(document.activeElement);
    if (!prefersReducedMotion()) {
      // the tray goes back in as the last card starts to leave
      clearTimeout(closingTimer.current);
      setClosing(true);
      closingTimer.current = window.setTimeout(() => setClosing(false), Math.round(closeAllStagger(ids.length) * (ids.length - 1)));
    }
    useToasts.getState().closeAll(ids);
    if (!inside) return;
    const back = prior.current;
    if (back?.isConnected && !back.closest("[inert]")) back.focus({ preventScroll: true });
    else {
      const main = document.querySelector<HTMLElement>('main [tabindex="-1"]');
      if (main) main.focus({ preventScroll: true });
      else (document.activeElement as HTMLElement | null)?.blur?.();
    }
  };

  // "Closed 5 notices", said once to a screen reader (not for a Close all from before this toaster was drawn)
  const [said, setSaid] = useState("");
  const seenSeq = useRef(closedAll?.seq ?? 0);
  useEffect(() => {
    if (!closedAll || closedAll.seq === seenSeq.current) return;
    seenSeq.current = closedAll.seq;
    setSaid(t("ui.toast.closedAll", { count: closedAll.count }));
    const id = window.setTimeout(() => setSaid(""), 4000);
    return () => clearTimeout(id);
  }, [closedAll, t]);

  const hidden = shown ? {} : { "aria-hidden": true, inert: "", tabIndex: -1 };
  return (
    <div ref={dock} className="k-toast-dock" onFocus={onFocus}>
      <button type="button" className="k-toast-tray" data-shown={shown ? "" : undefined} {...(hidden as Record<string, unknown>)}
        aria-label={t("ui.toast.closeAllAria", { count })} title={t("ui.toast.closeAllAria", { count })} onClick={closeAllNow}>
        <span className="k-toast-tray-glint" aria-hidden="true" />
        <X size={14} className="k-toast-tray-x" aria-hidden="true" />
        <span className="k-toast-tray-label">{t("ui.toast.closeAll")}</span>
        <span key={count} className="k-toast-tray-count">{count}</span>
      </button>
      <div ref={box} className="k-toasts" aria-live="polite">
        {rows.map((r) => <ToastCard key={r.item.id} item={r.item} gone={r.gone} close={close} />)}
      </div>
      <div className="k-sr-only" aria-live="polite">{said}</div>
    </div>
  );
}
