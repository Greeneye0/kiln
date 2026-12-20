// The admin pages' picker: one searchable list for everything that has a known set (creatures, items, players, entries,
// nodes), instead of a text box that wants an id. The base of ./CreaturePicker.tsx, ./ItemPicker.tsx and the others.
//
// It is the ARIA combobox: a text box (role combobox) that owns a list (listbox, groups, options). The box shows the
// stored id's name, with its facts under it. Typing narrows the list; the arrows move through it,
// Enter picks, Esc closes it (./logic.ts keyStep). Free text stays possible everywhere:
//   - a row "Use ... as typed" takes what was typed as a raw id, and so does leaving the box with a pasted id in it;
//   - the "#" button turns the picker into a plain id box ("Advanced: paste a raw id") and back;
//   - where the server has no list at all (`unavailable`: an older Kiln.Admin, a role without the op) it is that plain
//     box with a hint, as before the picker.
// A row is two lines: the name on top, always whole (a guessed name in its own style: ./names.tsx), and under it,
// muted, the row's facts. A debug name or an id is never drawn as text (owner 2026-11-29: no "Material_T1_Wood_Acid ·
// #1635234852" line): what an entry is inside the game (./logic.ts optionRef) is the row's and the box's hover title,
// which is also their accessible description (their names are the row's text and the box's label), and the "#" view's
// text; typing it still finds the entry. No hidden copy of it in the page: getByText and the like would find it.
// The open list is drawn on the page's body (a portal, `position: fixed`, ./logic.ts placeList), so it can be wider
// than a picker in a narrow column and no scroll box clips it; in a modal dialog it is drawn inside the dialog instead
// (./logic.ts listHost: screen readers keep to an open aria-modal dialog). It follows its box, and is not drawn while
// the box is scrolled out of sight (./logic.ts inView). On a phone-width window it is a sheet from under the box to
// the window's foot. It fades in and out (about 150 ms; none with reduced motion: a closed list then goes at
// once, else it stays for its fade, no longer a listbox, hidden from the keyboard and screen readers), shows skeleton
// rows while a search is on its way, and says what to do when it has nothing.
// Looks: the design system's input, plus .ka-pick-* (admin.css); only the launcher's --k-* tokens, so a host's theme
// layer styles it.
import { Check, Hash, Inbox, List as ListIcon, Search, SearchX, X } from "lucide-react";
import { cloneElement, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactElement, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { useT } from "../../i18n";
import { IconButton, TextInput, cx } from "../ui";
import { exactPick, groupOptions, inView, isExact, keyStep, listHost, optionFor, optionRef, pickOnBlur, placeList, rankOptions, type Box, type HostNode, type ListPlace, type ListState, type PickOption, type PickTag } from "./logic";

export interface EntityPickerProps<T = unknown> {
  /** the stored id ("": nothing chosen) */
  value: string;
  /** a pick from the list (with its option), a raw id as typed (no option), or "" (cleared) */
  onChange: (id: string, option?: PickOption<T>) => void;
  /** what the list holds: everything (the picker narrows it), or with `ranked` a server's answer for the typed text */
  options: readonly PickOption<T>[];
  /** the stored id's entry when the caller knows it and `options` may not hold it (a server search); default: looked
   *  up in `options` */
  selected?: PickOption<T> | null;
  /** the typed text, for a caller that searches on the server ("" when the box is left) */
  onQuery?: (text: string) => void;
  /** `options` are a server's answer: shown as they came */
  ranked?: boolean;
  /** a server search starts at this many letters */
  minChars?: number;
  loading?: boolean;
  /** no list on this server: the plain id box with a hint */
  unavailable?: boolean;
  unavailableHint?: ReactNode;
  placeholder?: string;
  /** the plain id box's placeholder: what an id looks like here */
  rawPlaceholder?: string;
  /** a raw id as it is stored (an item's "#123" as "123"); null: not an id here, nothing changes */
  normalizeRaw?: (text: string) => string | null;
  /** the list is all there is (a team, a base, a player in the world): no raw id, no "#" button, no "use as typed" */
  closed?: boolean;
  renderIcon?: (o: PickOption<T>) => ReactNode;
  /** rows shown at most; default 60 */
  limit?: number;
  /** what the list says under "nothing to choose from" when it is empty before anything is typed */
  emptyHint?: ReactNode;
  disabled?: boolean;
  id?: string;
  "aria-label"?: string;
  className?: string;
  /** controls of the caller's after the box's own, in its row (the creature picker's "Browse" where the host has a
   *  browser: ./CreaturePicker.tsx); in the list and in the plain id box alike */
  actions?: ReactNode;
  /** starts open / with this text / on this row / as the plain id box (tests, a form that opens on its picker) */
  defaultOpen?: boolean;
  defaultText?: string;
  defaultAt?: number;
  defaultRaw?: boolean;
}

/** A row's facts: words in their tone (never a colour alone). */
export function PickTags({ tags }: { tags?: PickTag[] }) {
  if (!tags?.length) return null;
  return <span className="ka-pick-tags">{tags.map((g, i) => <span key={i} className={`k-badge k-tone-${g.tone ?? "idle"}`} title={g.title}>{g.label}</span>)}</span>;
}

// the layout effect where there is a window; a static render (the unit tests) has no layout to measure
const useLayout = typeof window === "undefined" ? useEffect : useLayoutEffect;
const reducedMotion = () => typeof matchMedia === "function" && matchMedia("(prefers-reduced-motion: reduce)").matches;

/** Rows that stand for an answer on its way. */
function SkeletonRows({ icons, n = 4 }: { icons: boolean; n?: number }) {
  return (
    <div className="ka-pick-skeletons" aria-hidden>
      {Array.from({ length: n }, (_, i) => (
        <div key={i} className="ka-pick-skel" style={{ animationDelay: `${i * 90}ms` }}>
          {icons ? <span className="ka-pick-skel-tile" /> : null}
          <span className="ka-pick-skel-text"><i style={{ width: `${46 + ((i * 17) % 30)}%` }} /><i style={{ width: `${28 + ((i * 23) % 26)}%` }} /></span>
        </div>
      ))}
    </div>
  );
}

/** What the list says when it has no rows: a glyph, what is the matter, and what to do. */
function EmptyRows({ icon, title, hint }: { icon: ReactNode; title: ReactNode; hint?: ReactNode }) {
  return (
    <div className="ka-pick-empty">
      <span className="ka-pick-empty-icon" aria-hidden>{icon}</span>
      <span className="ka-pick-empty-text"><b>{title}</b>{hint ? <small>{hint}</small> : null}</span>
    </div>
  );
}

export function EntityPicker<T = unknown>(p: EntityPickerProps<T>) {
  const t = useT();
  const auto = useId();
  const id = p.id ?? auto;
  const listId = `${id}-list`;
  const [raw, setRaw] = useState(!!p.defaultRaw);
  // null: the box is not being edited and shows the stored entry
  const [text, setText] = useState<string | null>(p.defaultText ?? null);
  const [st, setSt] = useState<ListState>({ open: !!p.defaultOpen, at: p.defaultAt ?? -1 });
  // the plain id box's text while it is typed in (null: the stored id)
  const [rawText, setRawText] = useState<string | null>(null);
  // where the open list stands in the window (null: not measured yet, or no window: it hangs under the box); `away`:
  // its box is scrolled out of sight, so the list is not drawn
  const [place, setPlace] = useState<(ListPlace & { away: boolean }) | null>(null);
  // a closed list stays for its fade: what it showed last, and whether it is still fading
  const [leaving, setLeaving] = useState(false);
  const lastList = useRef<ReactElement | null>(null);
  // the sheet's Close is the phone's Escape: the box's blur it causes drops the typed text instead of taking it
  const dropTyped = useRef(false);
  const box = useRef<HTMLInputElement>(null);
  const frame = useRef<HTMLDivElement>(null);
  const list = useRef<HTMLDivElement>(null);

  const selected = p.selected !== undefined ? p.selected : optionFor(p.options, p.value);
  // a closed set takes no typed id at all
  const normalizeRaw = p.closed ? () => null : p.normalizeRaw;
  const query = text ?? "";
  const tooShort = !!p.ranked && query.trim().length < (p.minChars ?? 0);
  const { rows, more } = useMemo(() => {
    const ranked = p.ranked ? [...p.options] : rankOptions(p.options, query);
    const g = groupOptions(ranked, p.limit ?? 60);
    return { rows: g.groups, more: g.more };
  }, [p.options, p.ranked, p.limit, query]);
  const flat = useMemo(() => rows.flatMap((g) => g.options), [rows]);
  const typed = query.trim();
  const exact = !!typed && isExact(flat, typed);
  // the raw-id row waits for a server search to answer (else it is the only row for a moment, and a click meant for a
  // hit takes the text instead)
  // a raw id this picker takes (a SteamID64 picker: 17 digits; an item picker: a number)
  const typedRaw = typed ? (normalizeRaw ? normalizeRaw(typed) : typed) : null;
  const offerTyped = !!typed && !exact && !tooShort && !(p.ranked && p.loading) && typedRaw !== null;
  const count = flat.length + (offerTyped ? 1 : 0);

  // keep the highlighted row in view
  useEffect(() => {
    if (st.open && st.at >= 0) list.current?.querySelector<HTMLElement>(`[id="${id}-opt-${st.at}"]`)?.scrollIntoView?.({ block: "nearest" });
  }, [st, id]);

  // the open list follows its box: measured when it opens (before it is painted), and then with every frame while it
  // is open, so it stays with the box whatever moves it: the page scrolling, the window changing (a phone's keyboard
  // coming up is the visual viewport growing smaller), or the page above it growing as its data arrives
  const open = st.open && !(raw && !p.closed) && !p.unavailable;
  useLayout(() => {
    if (!open || typeof window === "undefined") { setPlace(null); return; }
    // the boxes around the picker that cut off what leaves them (a scrolling page, a dialog's body): found once
    const clipping: Element[] = [];
    for (let a = frame.current?.parentElement ?? null; a && a !== document.documentElement; a = a.parentElement) {
      const cs = getComputedStyle(a);
      // (a box without a box of its own, `display: contents` or inline, cuts nothing off whatever its overflow says)
      if ((cs.overflowX !== "visible" || cs.overflowY !== "visible") && cs.display !== "contents" && cs.display !== "inline") clipping.push(a);
    }
    const rect = (r: DOMRect): Box => ({ left: r.left, top: r.top, right: r.right, bottom: r.bottom });
    const measure = () => {
      const el = frame.current;
      if (!el) return;
      const box = rect(el.getBoundingClientRect());
      const view = { width: window.innerWidth, height: window.visualViewport?.height ?? window.innerHeight };
      const away = !inView(box, [{ left: 0, top: 0, right: view.width, bottom: view.height }, ...clipping.map((a) => rect(a.getBoundingClientRect()))]);
      const next = { ...placeList(box, view), away };
      setPlace((was) => (was && was.sheet === next.sheet && was.above === next.above && was.left === next.left && was.width === next.width && was.top === next.top && was.bottom === next.bottom && was.maxHeight === next.maxHeight && was.away === next.away ? was : next));
      return next;
    };
    const first = measure();
    // a sheet wants room: the box moves to the top of what scrolls (the list then has the rest of the window)
    if (first?.sheet && frame.current && frame.current.getBoundingClientRect().top > 140) frame.current.scrollIntoView?.({ block: "start" });
    let frameId = requestAnimationFrame(function follow() { measure(); frameId = requestAnimationFrame(follow); });
    return () => cancelAnimationFrame(frameId);
  }, [open]);

  useEffect(() => {
    if (!leaving) return;
    const timer = setTimeout(() => setLeaving(false), 130);
    return () => clearTimeout(timer);
  }, [leaving]);
  const fade = () => { if (st.open && !reducedMotion()) setLeaving(true); };
  const done = () => { fade(); setText(null); setSt({ open: false, at: -1 }); p.onQuery?.(""); };
  const pick = (o: PickOption<T>) => { p.onChange(o.id, o); done(); };
  const takeRaw = (s: string) => {
    const v = normalizeRaw ? normalizeRaw(s) : s.trim();
    // not an id here: the text stays for the admin to finish or fix (Enter used to drop it without a word)
    if (v === null) return;
    if (v !== p.value) p.onChange(v);
    done();
  };
  const leave = () => {
    if (text !== null && !dropTyped.current) {
      const r = pickOnBlur(p.ranked ? flat : p.options, text, p.value);
      if (r.kind === "pick") p.onChange(r.option.id, r.option);
      else if (r.kind === "raw") { const v = normalizeRaw ? normalizeRaw(r.id) : r.id; if (v !== null && v !== p.value) p.onChange(v); }
      else if (r.kind === "clear") p.onChange("");
    }
    done();
  };
  const key = (e: KeyboardEvent<HTMLInputElement>) => {
    // Enter in a closed box nobody typed in is the form's (it submits, as with any other field)
    if (e.key === "Enter" && !st.open && text === null) return;
    const r = keyStep(st, e.key, count);
    if (r.handled) {
      e.preventDefault();
      if (e.key === "Escape") e.stopPropagation();
    }
    if (r.action === "pick") return st.at < flat.length ? pick(flat[st.at]) : takeRaw(typed);
    if (r.action === "typed") {
      if (text === null) return setSt(r.state);
      // Enter on an exact name or id is that entry; else the text as typed
      const hit = exactPick(p.options, typed);
      if (hit === "ambiguous") return;
      if (hit) return pick(hit);
      if (!typed) { if (p.value) p.onChange(""); return done(); }
      return takeRaw(typed);
    }
    if (r.action === "revert") return done();
    if (!r.state.open) fade();
    setSt(r.state);
  };

  // ---- the plain id box: no list on this server, or the advanced mode
  if (p.unavailable || (raw && !p.closed)) {
    return (
      <div className={cx("ka-picker", p.className)} data-mode="raw">
        <div className="ka-pick-box">
          <TextInput id={id} mono aria-label={p["aria-label"]} value={rawText ?? p.value} placeholder={p.rawPlaceholder ?? p.placeholder} disabled={p.disabled}
            autoComplete="off" spellCheck={false} onBlur={() => setRawText(null)}
            onChange={(e) => { setRawText(e.target.value); const v = p.normalizeRaw ? p.normalizeRaw(e.target.value) : e.target.value.trim(); if ((v ?? "") !== p.value) p.onChange(v ?? ""); }} />
          {p.unavailable ? null : (
            <IconButton size="s" className="ka-pick-mode" label={t("admin.pick.listToggle")} icon={<ListIcon aria-hidden />} disabled={p.disabled}
              onClick={() => { setRaw(false); setText(null); }} />
          )}
          {p.actions}
        </div>
        {p.unavailable ? <div className="k-hint">{p.unavailableHint ?? t("admin.pick.noCatalog")}</div> : null}
      </div>
    );
  }

  const shown = text ?? selected?.name ?? p.value;
  // what the stored entry is inside the game: the box's hover title (so its description), never a line of its own
  const selRef = text === null && selected ? optionRef(selected) : null;
  const selSub = selected?.sub && selected.sub !== selected.name ? selected.sub : null;
  const unknown = !!p.value && !selected && !p.loading && p.options.length > 0 && !p.ranked;
  const guessTitle = t("admin.pick.name.guess");
  const current = (p.value ?? "").trim().toLowerCase();
  const waiting = !!p.loading && !flat.length && !tooShort;
  let n = 0;
  const listbox = st.open ? (
    <div ref={list} id={listId} role="listbox" aria-label={p["aria-label"] ?? t("admin.pick.results")} aria-busy={p.loading || undefined}
      className={cx("ka-pick-list", place?.sheet && "sheet", place?.away && "away")} data-placed={place ? "" : undefined} data-above={place?.above ? "" : undefined}
      style={place ? { left: place.left, width: place.width, top: place.top, bottom: place.bottom, maxHeight: place.maxHeight, height: place.sheet && !place.above ? place.maxHeight : undefined } : undefined}
      // the list's own scroll bar and its gaps are not a way out of the box: the focus stays where the typing is
      onMouseDown={(e) => e.preventDefault()}>
      {place?.sheet ? (
        <div className="ka-pick-sheethead">
          <span>{p["aria-label"] ?? p.placeholder ?? t("admin.pick.results")}</span>
          <button type="button" className="ka-pick-sheetclose" tabIndex={-1} aria-label={t("common.close")} onClick={() => { dropTyped.current = true; box.current?.blur(); dropTyped.current = false; done(); }}><X aria-hidden /></button>
        </div>
      ) : null}
      {rows.map((g) => {
        const opts = g.options.map((o) => {
          const i = n++;
          const sub = o.sub && o.sub !== o.name ? o.sub : null;
          // its hover title, so its accessible description (the row's name is its text)
          const ref = optionRef(o);
          const isCurrent = !!current && o.id.toLowerCase() === current;
          return (
            <button key={`${o.id}\u0000${i}`} id={`${id}-opt-${i}`} type="button" role="option" tabIndex={-1} aria-selected={i === st.at} className={cx("ka-pick-row", i === st.at && "sel", isCurrent && "cur")}
              title={ref ?? undefined}
              onMouseDown={(e) => { e.preventDefault(); if (e.button === 0) pick(o); }} onMouseEnter={() => setSt((s) => (s.at === i ? s : { ...s, at: i }))}>
              {p.renderIcon ? <span className="ka-pick-icon">{p.renderIcon(o)}</span> : null}
              <span className="ka-pick-text">
                <span className={cx("ka-pick-name", o.tone, o.guess && "ka-name-guess")} title={o.guess ? (ref ? `${guessTitle}\n${ref}` : guessTitle) : undefined}>{o.name}</span>
                {o.tags?.length || sub ? (
                  <span className="ka-pick-meta">
                    <PickTags tags={o.tags} />
                    {sub ? <small>{sub}</small> : null}
                  </span>
                ) : null}
              </span>
              {isCurrent ? <Check className="ka-pick-check" aria-hidden /> : null}
            </button>
          );
        });
        return g.name ? (
          <div key={g.name} role="group" aria-label={g.name} className="ka-pick-group">
            <div className="ka-pick-head" aria-hidden>{g.name}</div>
            {opts}
          </div>
        ) : opts;
      })}
      {offerTyped ? (
        <button id={`${id}-opt-${flat.length}`} type="button" role="option" tabIndex={-1} aria-selected={st.at === flat.length} className={cx("ka-pick-row ka-pick-typed", st.at === flat.length && "sel")}
          onMouseDown={(e) => { e.preventDefault(); if (e.button === 0) takeRaw(typed); }} onMouseEnter={() => setSt((s) => (s.at === flat.length ? s : { ...s, at: flat.length }))}>
          <span className="ka-pick-icon"><Hash aria-hidden /></span>
          <span className="ka-pick-text"><span className="ka-pick-name">{t("admin.pick.useTyped", { text: typed })}</span></span>
        </button>
      ) : null}
      {tooShort ? <EmptyRows icon={<Search />} title={t("admin.pick.typeMore", { n: p.minChars ?? 0 })} hint={p.closed ? undefined : t("admin.pick.typeHint")} />
        : waiting ? <><SkeletonRows icons={!!p.renderIcon} /><div className="k-sr-only" role="status">{p.ranked ? t("admin.pick.searching") : t("admin.pick.loading")}</div></>
          : !flat.length ? (typed
            ? <EmptyRows icon={<SearchX />} title={t("admin.pick.noneTitle", { text: typed })} hint={p.closed ? t("admin.pick.noneClosed") : t("admin.pick.none")} />
            : <EmptyRows icon={<Inbox />} title={t("admin.pick.emptyTitle")} hint={p.emptyHint ?? (p.closed ? undefined : t("admin.pick.emptyHint"))} />)
            : more > 0 ? <div className="ka-pick-note">{t("admin.pick.more", { n: more })}</div> : null}
    </div>
  ) : null;
  if (listbox) lastList.current = listbox;
  // the list that just closed, for the length of its fade: the same rows where they stood, no longer a list to anyone
  const ghost = !listbox && leaving && lastList.current
    ? cloneElement(lastList.current as ReactElement<Record<string, unknown>>, { ref: undefined, id: undefined, role: undefined, "aria-label": undefined, "aria-hidden": true, inert: "", className: `${(lastList.current.props as { className?: string }).className ?? ""} leaving` })
    : null;
  const drawn = listbox ?? ghost;
  // on the page's body (or in the modal dialog the picker is in) once it is placed there; where there is no window (a
  // static render) it hangs under the box
  const onBody = !!drawn && (drawn.props as { "data-placed"?: string })["data-placed"] !== undefined && typeof document !== "undefined";
  const host = onBody ? (listHost<HostNode>(frame.current) as HTMLElement | null) ?? document.body : null;
  return (
    <div className={cx("ka-picker", st.open && "open", p.className)} data-mode="list">
      <div ref={frame} className="ka-pick-box">
        {selected && p.renderIcon && text === null ? <span key={selected.id} className="ka-pick-icon ka-pick-chosen">{p.renderIcon(selected)}</span> : null}
        <TextInput
          ref={box}
          id={id}
          role="combobox"
          aria-label={p["aria-label"]}
          aria-expanded={st.open}
          aria-controls={listId}
          aria-autocomplete="list"
          aria-haspopup="listbox"
          aria-activedescendant={st.open && st.at >= 0 ? `${id}-opt-${st.at}` : undefined}
          data-esc-clears={st.open ? "" : undefined}
          className={cx(text === null && selected?.tone, text === null && selected?.guess && "ka-name-guess")}
          title={text === null && selected?.guess ? (selRef ? `${guessTitle}\n${selRef}` : guessTitle) : selRef ?? undefined}
          value={shown}
          placeholder={p.placeholder}
          disabled={p.disabled}
          autoComplete="off"
          spellCheck={false}
          onChange={(e) => { setText(e.target.value); setSt({ open: true, at: -1 }); p.onQuery?.(e.target.value); }}
          onFocus={(e) => e.target.select()}
          onClick={() => setSt((s) => (s.open ? s : { open: true, at: -1 }))}
          onBlur={leave}
          onKeyDown={key}
        />
        {p.closed ? null : (
          <IconButton size="s" className="ka-pick-mode" label={t("admin.pick.rawToggle")} icon={<Hash aria-hidden />} disabled={p.disabled}
            onMouseDown={(e) => e.preventDefault()} onClick={() => { setRaw(true); done(); }} />
        )}
        {p.actions}
        {drawn ? (host ? createPortal(drawn, host) : drawn) : null}
      </div>
      {p.value && text === null && (selSub || selected?.tags?.length || unknown) ? (
        <div key={p.value} className="ka-pick-line">
          {selected ? <PickTags tags={selected.tags} /> : null}
          {selSub ? <small className="ka-pick-sub">{selSub}</small> : null}
          {unknown ? <span className="k-hint">{t("admin.pick.notListed")}</span> : null}
        </div>
      ) : null}
    </div>
  );
}
