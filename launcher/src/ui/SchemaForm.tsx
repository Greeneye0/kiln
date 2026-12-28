// SchemaForm: edits a config from its `.schema` snapshot (contracts.md 5.5).
// Controls by entry type: bool → Toggle; int/float → number (slider when min and max are set); enum → Select;
// duration ("5m", "1h30m") → text with a check; list<T> → chips; string → text. Words, not badges: Restart, Synced,
// Pending. A changed row has a gold diamond before its label and shows the default with Reset; an invalid row shows an
// iron-red message under the field. One column, max 720 wide; section heads in small caps. A row's label is its key in
// words ("chatHistory": "Chat History") unless the card gives its own (`labels`); a mod's own words (kiln#505) also give the
// descriptions and the section captions, and the filter finds a setting by the words shown and by its key.
// A setting that is not used now ([ShowWhen], `showWhen`) is hidden, or kept greyed out with a short hint
// (`greyed`); it follows the values in the form. A section's head opens and closes it ([Collapsed]: it starts closed) where the
// form has more than one group. What a setting controls is drawn right under it, indented, and the setting has an arrow before
// its name that says whether something shows there; it follows the values, and a click puts away what the values use, or gets it back.
// None of it changes a value; a filter shows every match, open and never left out.
// The form never writes: it calls onChange(path, value) / onReset(path) and the page saves (config_set).
import { ChevronDown, ChevronRight, Plus, X } from "lucide-react";
import { Component, createRef, useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from "react";
import type { Json, SchemaSnapshot, ShowWhen, SnapshotEntry, ValidationError } from "../api/shared";
import { rich, t as tr, useT } from "../i18n";
import { IconButton } from "./Button";
import { NumberInput, Select, Slider, TextInput, Toggle, typedNumber } from "./Form";

export interface SchemaFormProps {
  schema: SchemaSnapshot;
  /** ShroudForge draws one group per form. A setting can depend on another group's entry. */
  conditionEntries?: SnapshotEntry[];
  /** The current values (JSON, nested by path). Missing entries show their default. */
  values: Json;
  onChange: (path: string, value: Json) => void;
  /** Back to the default (removes the key). */
  onReset?: (path: string) => void;
  errors?: ValidationError[];
  /** Paths whose new value waits for a restart (running servers). */
  pending?: string[];
  disabled?: boolean;
  /** Substring filter over the key, the name and the description shown. */
  filter?: string;
  /** Field labels by path, for a card whose key names do not read as words ("graphics.fpsCap": "Frame cap"); an entry
   *  without one is named from its key. */
  labels?: Record<string, string>;
  optionLabels?: Record<string, Record<string, string>>;
  /** What a setting does, by path, in place of its comment (a mod's own words, kiln#505). */
  descriptions?: Record<string, string>;
  /** Section captions by section path, one per level ("map", "map.compass"); a level without one is its key in words. */
  sectionLabels?: Record<string, string>;
  /** The line beside a section's caption, by section path, in place of the section's comment. */
  sectionDescriptions?: Record<string, string>;
  /** A long comment shows its first clause, with More for the rest (Settings' kiln.json rows alone: one line of help per
   *  row). Without it, as in mods' own settings, a comment always shows whole. */
  clamp?: boolean;
  /** The sections the player opened (true) and closed, by schema and section: a page that draws one form after another keeps
   *  them here. Without it the form remembers its own while it is there. */
  folds?: SectionFolds;
}

/** Which sections are open, by "<schema id>/<section path>"; one that is not in it is as the mod wants it. And the arrows of
 *  settings that were turned, by "<schema id>//<path>", with the setting's value then: with another one the arrow is by itself again. */
export type SectionFolds = Map<string, boolean | { open: boolean; at: string }>;

const DURATION = /^(\d+(\.\d+)?(ms|s|m|h|d))+$/;
const UNITS: Record<string, number> = { ms: 0.001, s: 1, m: 60, h: 3600, d: 86400 };

/** Seconds in a Kiln duration ("90s", "1h30m"), or null. */
export function parseDuration(text: string): number | null {
  const str = text.trim();
  if (!DURATION.test(str)) return null;
  let s = 0;
  for (const m of str.matchAll(/(\d+(?:\.\d+)?)(ms|s|m|h|d)/g)) s += Number(m[1]) * UNITS[m[2]];
  return s;
}

/** Value at a dotted path (`a.b`, `list[2]`). */
export function getPath(values: Json, path: string): Json | undefined {
  let cur: Json | undefined = values;
  for (const part of path.split(".")) {
    const [key, ...idx] = part.split("[");
    if (key) cur = cur && typeof cur === "object" && !Array.isArray(cur) ? (cur as Record<string, Json>)[key] : undefined;
    for (const i of idx) cur = Array.isArray(cur) ? cur[Number(i.replace("]", ""))] : undefined;
    if (cur === undefined) return undefined;
  }
  return cur;
}

/** The entry's slider step ([Range(min, max, step)]) when it suits the entry, else undefined (the slider keeps its
 * own increment). Mirrors Kiln.Api ConfigSchema.SliderStep: int/float with both bounds, a positive finite step no
 * larger than max - min that changes a value at either end, whole step and min for int. The range input steps from
 * min, so the slider gives min + n * step; the number box and checkValue never round to it. */
export function sliderStep(e: SnapshotEntry): number | undefined {
  const s: unknown = e.step;
  const { min, max } = e;
  if ((e.type !== "int" && e.type !== "float") || typeof s !== "number" || typeof min !== "number" || typeof max !== "number") return undefined;
  if (!Number.isFinite(s) || !Number.isFinite(min) || !Number.isFinite(max) || s <= 0 || max <= min || s > max - min) return undefined;
  if (min + s === min || max - s === max) return undefined;
  if (e.type === "int" && (!Number.isInteger(s) || !Number.isInteger(min))) return undefined;
  return s;
}

/** The bounds a value is checked against: min and max unless that side is soft ([Range(..., SoftMin/SoftMax = true)]:
 * the side only ends the slider). Mirrors Kiln.Api ConfigNode.HardMin / HardMax. */
export function hardRange(e: SnapshotEntry): { min?: number; max?: number } {
  return { min: e.softMin === true ? undefined : e.min, max: e.softMax === true ? undefined : e.max };
}

/** Client-side check mirroring Kiln.Api's rules (the backend validates again). */
export function checkValue(e: SnapshotEntry, v: Json): string | null {
  const ty = e.type;
  if (ty === "bool") return typeof v === "boolean" ? null : tr("ui.schemaForm.notOnOff");
  if (ty === "int" || ty === "float") {
    if (typeof v !== "number" || Number.isNaN(v)) return tr("ui.schemaForm.notNumber");
    if (ty === "int" && !Number.isInteger(v)) return tr("ui.schemaForm.wholeOnly");
    const { min, max } = hardRange(e);
    if (min !== undefined && v < min) return tr("ui.schemaForm.min", { min });
    if (max !== undefined && v > max) return tr("ui.schemaForm.max", { max });
    return null;
  }
  if (ty === "enum") return typeof v === "string" && (!e.options || e.options.includes(v)) ? null : tr("ui.schemaForm.notOption");
  if (ty === "duration") return typeof v === "string" && parseDuration(v) !== null ? null : tr("ui.schemaForm.durationLike");
  if (ty.startsWith("list<")) return Array.isArray(v) ? null : tr("ui.schemaForm.notList");
  return typeof v === "string" ? null : tr("ui.schemaForm.notText");
}

/** One of a condition's values against the entry's value in the form, compared as the entry's type. */
function meets(e: SnapshotEntry | undefined, need: Json, v: Json): boolean {
  if (typeof need === "number") {
    const n = typeof v === "string" && v.trim() ? Number(v) : v;
    return typeof n === "number" && (n === need || e?.type === "float" && Math.abs(n - need) <= Number.EPSILON * Math.abs(need));
  }
  if (typeof need !== "string" || typeof v !== "string") return need === v;
  if (e?.type === "enum") return need.toLowerCase() === v.toLowerCase();
  if (e?.type === "duration") return need === v || parseDuration(need) !== null && parseDuration(need) === parseDuration(v);
  return need === v;
}

type Unused = { needs: ShowWhen; hidden: boolean };
type Draft = { path: string; value: Json };

/** The entry a condition names, when this form understands the condition; else null (it is ignored). */
function controller(c: ShowWhen | undefined, entries: Map<string, SnapshotEntry>): SnapshotEntry | null {
  if (!c || typeof c.path !== "string" || !c.path || !Array.isArray(c.values) || !c.values.length ||
      (c.greyed !== undefined && typeof c.greyed !== "boolean")) return null;
  const other = entries.get(c.path);
  const type = !other ? null : other.type === "bool" ? "boolean" : ["int", "float"].includes(other.type) ? "number"
    : ["string", "enum", "duration"].includes(other.type) ? "string" : null;
  return other && type && c.values.every((v) => typeof v === type) ? other : null;
}

/** One lookup per form render. Unknown hints and dependency cycles leave the row usable. A dependency may have
 * its own condition, even at the end of a long chain. Resolve each path once, including its enclosing sections. */
function conditions(schema: SchemaSnapshot, values: Json, draft?: Draft, controllers = schema.entries) {
  const entries = new Map(controllers.map((e) => [e.path, e]));
  const sections = (schema.sections ?? []).filter((s) => s.showWhen).sort((a, b) => a.path.length - b.path.length);
  const resolved = new Map<string, Unused | null>();
  const visiting = new Set<string>();
  function lookup(path: string): Unused | null | undefined {
    if (resolved.has(path)) return resolved.get(path);
    if (visiting.has(path)) return undefined;
    visiting.add(path);
    const rules = sections.filter((s) => path.startsWith(s.path + ".")).map((s) => s.showWhen);
    rules.push(entries.get(path)?.showWhen);
    let first: Unused | null = null;
    for (const c of rules) {
      const other = controller(c, entries);
      if (!c || !other) continue;
      const parent = lookup(c.path);
      if (parent === undefined) {
        visiting.delete(path);
        return undefined;
      }
      const v = draft?.path === c.path ? draft.value : getPath(values, c.path) ?? other.default;
      if (v == null) continue;
      const needs = !c.values.some((x) => meets(other, x, v)) ? c : parent?.needs;
      if (!needs) continue;
      first ??= { needs, hidden: false };
      if (!c.greyed) { first.hidden = true; break; }
    }
    visiting.delete(path);
    resolved.set(path, first);
    return first;
  }
  return (path: string) => lookup(path) ?? null;
}

/** The value an entry shows: the one being typed or dragged, the form's, or the default. */
const shownValue = (e: SnapshotEntry, values: Json, draft?: Draft): Json => draft?.path === e.path ? draft.value : getPath(values, e.path) ?? e.default;

export function unusedFor(schema: SchemaSnapshot, values: Json, path: string): Unused | null {
  return conditions(schema, values)(path);
}

const same = (a: Json | undefined, b: Json | undefined) => JSON.stringify(a) === JSON.stringify(b);
const label = (path: string) => {
  const last = path.split(".").pop() ?? path;
  const words = last.replace(/([a-z0-9])([A-Z])/g, "$1 $2").replace(/[_-]+/g, " ").trim();
  return words.charAt(0).toUpperCase() + words.slice(1);
};

interface Row {
  entry: SnapshotEntry;
  needs: ShowWhen | null;
  /** How many settings it is under (at most 2: further ones are not further in). */
  depth: number;
  /** Others are drawn under it: whether one shows now, and what a click on the arrow makes of it (null: they always show, or the values use none). */
  arrow?: { shows: boolean; turn: boolean | null; applies: boolean };
}

/** A section's entries in the order the form draws them: each right after the one its own condition names (a section's
 *  condition moves nothing), with that one's path. One whose controller is not in the section stays where it is. */
function tree(entries: SnapshotEntry[]): { entry: SnapshotEntry; parent: string | null }[] {
  const byPath = new Map(entries.map((e) => [e.path, e]));
  const parents = new Map<string, string>();
  for (const e of entries) {
    const over = controller(e.showWhen, byPath)?.path;
    let p = over;
    while (p !== undefined && p !== e.path) p = parents.get(p);
    if (over && p === undefined) parents.set(e.path, over);  // (never the last link of a circle)
  }
  if (!parents.size) return entries.map((entry) => ({ entry, parent: null }));
  const under = new Map<string | null, SnapshotEntry[]>();
  for (const e of entries) {
    const p = parents.get(e.path) ?? null;
    if (!under.has(p)) under.set(p, []);
    under.get(p)!.push(e);
  }
  const out: { entry: SnapshotEntry; parent: string | null }[] = [];
  const add = (p: string | null) => { for (const entry of under.get(p) ?? []) { out.push({ entry, parent: p }); add(entry.path); } };
  add(null);
  return out;
}

const arrowKey = (schema: SchemaSnapshot, path: string) => `${schema.id}//${path}`;

type Anchor = { element: HTMLElement; path: string; top: number };

// Measure just before React replaces the rows, including changes from a server refresh. A save can disable
// the focused control for a render and send keyboard focus to the document until it finishes.
class FormRows extends Component<{
  children: ReactNode;
  unused: ReturnType<typeof conditions> | null;
  disabled?: boolean;
  reveal: (path: string) => boolean;
  /** The rows an arrow put away, with the setting each is under. */
  away: Map<string, string>;
  tree: boolean;
}> {
  private root = createRef<HTMLDivElement>();
  private waiting?: Anchor;

  getSnapshotBeforeUpdate() {
    const element = document.activeElement;
    if (element === document.body) return this.waiting ?? null;
    if (!this.props.unused || !(element instanceof HTMLElement) || !this.root.current?.contains(element)) return null;
    const path = element.closest<HTMLElement>("[data-setting]")?.dataset.setting;
    return path ? { element, path, top: element.getBoundingClientRect().top } : null;
  }

  componentDidUpdate(_prev: unknown, _state: unknown, anchor?: Anchor | null) {
    this.waiting = undefined;
    if (!anchor || !this.root.current) return;
    const { element, path, top } = anchor;
    if (document.activeElement !== element && document.activeElement !== document.body) return;
    if (this.props.disabled) { this.waiting = anchor; return; }
    if (!element.isConnected || element.matches(":disabled")) {
      let target = path;
      const seen = new Set<string>();
      while (!seen.has(target)) {
        seen.add(target);
        const over = this.props.unused?.(target)?.needs.path ?? this.props.away.get(target);
        if (!over) break;
        target = over;
      }
      if (target !== path && this.props.reveal(target)) { this.waiting = anchor; return; }
      this.root.current.querySelector<HTMLElement>(`[data-setting="${CSS.escape(target)}"] .k-sform-control :is(input,select,button):enabled`)?.focus();
      return;
    }
    if (document.activeElement !== element) element.focus({ preventScroll: true });
    const shift = element.getBoundingClientRect().top - top;
    if (Math.abs(shift) < 1) return;
    for (let p = element.parentElement; p; p = p.parentElement) {
      if (p.scrollHeight > p.clientHeight && /auto|scroll/.test(getComputedStyle(p).overflowY)) {
        p.scrollTop += shift;
        break;
      }
    }
  }

  render() { return <div ref={this.root} className={"k-sform" + (this.props.tree ? " tree" : "")}>{this.props.children}</div>; }
}

export function SchemaForm({ schema, conditionEntries, values, onChange, onReset, errors = [], pending = [], disabled, filter, labels, optionLabels, descriptions, sectionLabels, sectionDescriptions, clamp, folds }: SchemaFormProps) {
  const t = useT();
  const own = useRef<SectionFolds>(new Map());
  const open = folds ?? own.current;
  const [turned, redraw] = useState(0);
  const [draft, setDraft] = useState<Draft>();
  const searching = !!filter?.trim();
  /** Each entry's section: the longest one it is in ("": none). */
  const sectionOf = useMemo(() => {
    const secs = [...(schema.sections ?? [])].sort((a, b) => b.path.length - a.path.length);
    return new Map(schema.entries.map((e) => [e.path, secs.find((s) => e.path.startsWith(s.path + "."))?.path ?? ""]));
  }, [schema]);
  const folding = useMemo(() => new Set([...sectionOf.values()].filter(Boolean)).size > 1, [sectionOf]);
  const conditional = useMemo(() => schema.entries.some((e) => e.showWhen) || (schema.sections ?? []).some((s) => s.showWhen), [schema]);
  const unusedForPath = useMemo(() => conditional ? conditions(schema, values, draft, conditionEntries) : null,
    [conditional, schema, values, draft, conditionEntries]);
  const sections = useMemo(() => {
    const map = new Map<string, SnapshotEntry[]>();
    for (const e of schema.entries) {
      const sec = sectionOf.get(e.path) ?? "";
      if (!map.has(sec)) map.set(sec, []);
      map.get(sec)!.push(e);
    }
    const order = ["", ...(schema.sections ?? []).map((s) => s.path)];
    return order.filter((s, i) => map.has(s) && order.indexOf(s) === i)
      .map((s) => ({ section: (schema.sections ?? []).find((x) => x.path === s) ?? null, entries: tree(map.get(s)!) }));
  }, [schema, sectionOf]);
  const hasTree = useMemo(() => sections.some((s) => s.entries.some((e) => e.parent !== null)), [sections]);
  const { groups, away } = useMemo(() => {
    const f = filter?.trim().toLowerCase();
    const away = new Map<string, string>();
    /** The player's choice for a setting's arrow, dropped once the setting has another value. */
    const choice = (e: SnapshotEntry) => {
      const key = arrowKey(schema, e.path), kept = open.get(key);
      if (typeof kept !== "object") return null;
      if (kept.at === JSON.stringify(shownValue(e, values, draft))) return kept.open;
      open.delete(key);
      return null;
    };
    const groups = sections.map(({ section, entries }) => {
      type State = { row: Row; drawn: boolean; open: boolean | null; away: boolean; parent?: State; shows: boolean; closable: boolean; openable: boolean; applies: boolean };
      const states = new Map<string, State>();
      for (const { entry: e, parent: over } of entries) {
        const parent = over === null ? undefined : states.get(over);
        const unused = unusedForPath?.(e.path);
        let warns = pending.includes(e.path) || errors.some((x) => x.path === e.path);
        if (unused?.hidden || parent) {
          const v = getPath(values, e.path);
          warns ||= v !== undefined && !same(v, e.default) && !!checkValue(e, v);
        }
        const hidden = !!unused?.hidden && !warns;
        const row: Row = { entry: e, needs: unused?.needs ?? null, depth: 0 };
        const s: State = { row, drawn: false, open: f ? null : choice(e), away: false, parent, shows: false, closable: false, openable: false, applies: false };
        const always = warns || !!e.showWhen?.greyed && !hidden;
        if (f) s.drawn = e.path.toLowerCase().includes(f) || (labels?.[e.path] ?? label(e.path)).toLowerCase().includes(f)
          || (descriptions?.[e.path] ?? e.comment ?? "").toLowerCase().includes(f);
        else if (!parent) s.drawn = !hidden;
        else {
          s.drawn = always || parent.drawn && (parent.open ?? (!hidden && !parent.away));
          if (!hidden && !always && !parent.parent?.away) parent.applies = true;
          if (s.drawn) { if (!always) parent.closable = true; }
          else {
            parent.openable = true;
            if (!hidden) away.set(e.path, parent.row.entry.path);
          }
        }
        s.away = s.open === null ? !!parent?.away : !s.open;
        if (s.drawn) {
          let p = parent;
          while (p && !p.drawn) p = p.parent;
          if (p) row.depth = Math.min(2, p.row.depth + 1);
          for (p = parent; p; p = p.parent) p.shows = true;
        }
        states.set(e.path, s);
      }
      if (!f) for (const s of states.values())
        if (s.parent) s.parent.row.arrow ??= { shows: s.parent.shows, turn: s.parent.closable ? false : s.parent.openable && s.parent.applies ? true : null, applies: s.parent.applies };
      return { section, rows: [...states.values()].filter((s) => s.drawn).map((s) => s.row) };
    });
    return { groups: groups.filter((g) => g.rows.length), away };
    // `turned`: the arrows are kept in `open`, which stays the same object
  }, [schema, filter, values, draft, sections, unusedForPath, pending, errors, open, turned, labels, descriptions]);

  if (groups.length === 0) return <div className="k-empty-title">{filter ? t("ui.schemaForm.noMatch") : t("ui.schemaForm.noSettings")}</div>;
  const nameOf = (path: string) => labels?.[path] ?? label(path);
  const needsLine = (c: ShowWhen) => {
    const words = c.values.map((v) => typeof v === "boolean" ? t(v ? "ui.schemaForm.on" : "ui.schemaForm.off") : optionLabels?.[c.path]?.[String(v)] ?? (v === "" ? '""' : String(v)));
    return t("ui.schemaForm.needs", { setting: nameOf(c.path), value: [...new Set(words)].join(" / ") });
  };
  const isOpen = (key: string, section?: SchemaSnapshot["sections"][number] | null) => {
    const kept = open.get(key);
    return typeof kept === "boolean" ? kept : section?.collapsed !== true;
  };
  const turn = (e: SnapshotEntry, { turn: to, applies }: NonNullable<Row["arrow"]>) => {
    if (to === false && applies) open.set(arrowKey(schema, e.path), { open: false, at: JSON.stringify(shownValue(e, values, draft)) });
    else open.delete(arrowKey(schema, e.path));  // as it is by itself
    redraw((n) => n + 1);
  };
  const reveal = (path: string) => {
    const section = sectionOf.get(path);
    if (!section || !folding || searching) return false;
    const key = `${schema.id}/${section}`;
    if (isOpen(key, schema.sections.find((s) => s.path === section))) return false;
    open.set(key, true);
    redraw((n) => n + 1);
    return true;
  };
  return (
    <FormRows key={schema.id} unused={unusedForPath} disabled={disabled} reveal={reveal} away={away} tree={hasTree}>
      {groups.map((g) => {
        const key = `${schema.id}/${g.section?.path ?? ""}`;
        const folds = !!g.section && folding && !searching;
        const shown = !folds || isOpen(key, g.section);
        const hint = g.section && (sectionDescriptions?.[g.section.path] ?? g.section.comment);
        const title = g.section && <span className="k-sform-section-title">
          {g.section.path.split(".").map((part, i, parts) => sectionLabels?.[parts.slice(0, i + 1).join(".")] ?? label(part)).join(" · ")}</span>;
        return (
          <div key={key} className="k-sform-section">
            {g.section && (
              <div className="k-sform-section-head">
                {folds ? (
                  <button type="button" className="k-sform-fold" aria-expanded={shown} onClick={() => { open.set(key, !shown); redraw((n) => n + 1); }}>
                    {shown ? <ChevronDown size={16} aria-hidden /> : <ChevronRight size={16} aria-hidden />}{title}
                  </button>
                ) : title}
                {g.section.synced && <span className="k-word-sm k-tone-info" title={t("ui.schemaForm.syncedTitle")}>{t("ui.schemaForm.synced")}</span>}
                {hint && <span className="k-hint">{hint}</span>}
                {!shown && <ClosedMarks rows={g.rows} values={values} errors={errors} pending={pending} />}
              </div>
            )}
            {shown && g.rows.map(({ entry: e, needs, depth, arrow }) => (
              <EntryRow key={e.path} entry={e} value={getPath(values, e.path)} onChange={onChange} onReset={onReset} disabled={disabled} needs={needs ? needsLine(needs) : undefined}
                depth={depth} arrow={arrow} onTurn={arrow && arrow.turn !== null ? () => turn(e, arrow) : undefined}
                preview={conditional ? setDraft : undefined}
                error={errors.find((x) => x.path === e.path)?.message} pending={pending.includes(e.path)} name={labels?.[e.path]} description={descriptions?.[e.path]} optionLabels={optionLabels?.[e.path]} clamp={clamp} />
            ))}
          </div>
        );
      })}
    </FormRows>
  );
}

/** What a closed section says of its settings: a refused value and one that waits for a restart always, else that one is off
 *  its default. */
function ClosedMarks({ rows, values, errors, pending }: { rows: Row[]; values: Json; errors: ValidationError[]; pending: string[] }) {
  const t = useT();
  let bad = false, waits = false, changed = false;
  for (const { entry: e } of rows) {
    const v = getPath(values, e.path);
    const off = v !== undefined && !same(v, e.default);
    changed ||= off;
    bad ||= errors.some((x) => x.path === e.path) || (off && checkValue(e, v) !== null);
    waits ||= pending.includes(e.path);
  }
  return <>
    {bad && <span className="k-word-sm k-tone-err">{t("ui.schemaForm.invalid")}</span>}
    {waits && <span className="k-word-sm k-tone-ember" title={t("ui.schemaForm.pendingTitle")}>{t("ui.schemaForm.pending")}</span>}
    {changed && !bad && !waits && <span className="k-word-sm k-sform-changed">{t("ui.schemaForm.changed")}</span>}
  </>;
}

interface RowProps {
  entry: SnapshotEntry;
  value: Json | undefined;
  onChange: (path: string, value: Json) => void;
  onReset?: (path: string) => void;
  error?: string;
  pending?: boolean;
  disabled?: boolean;
  /** The field's label (SchemaFormProps.labels); else from its key. */
  name?: string;
  /** What it does (SchemaFormProps.descriptions); else its comment. */
  description?: string;
  optionLabels?: Record<string, string>;
  clamp?: boolean;
  /** Why the setting is not used now (its line; the control is off, Reset still works); undefined: it is used. */
  needs?: string;
  preview?: (draft?: Draft) => void;
  depth?: number;
  arrow?: Row["arrow"];
  /** Turns the arrow; without it the arrow only says that something shows. */
  onTurn?: () => void;
}

function EntryRow({ entry: e, value, onChange, onReset, error, pending, disabled: off, name: given, description, optionLabels, clamp, needs, preview, depth = 0, arrow, onTurn }: RowProps) {
  const t = useT();
  const name = given ?? label(e.path);
  const help = description ?? e.comment;
  const disabled = off || !!needs;
  const v = value === undefined ? e.default : value;
  const changed = value !== undefined && !same(value, e.default);
  const local = checkValue(e, v);
  const shownError = error ?? (changed ? local : null);
  const id = `sf-${e.path.replace(/[^a-z0-9]/gi, "-")}`;
  const set = (nv: Json) => { if (!disabled && !same(nv, v)) onChange(e.path, nv); };
  // the control is described by the entry's comment, ServerReads note and what it needs (a screen reader reads them with the control);
  // the controls are of many kinds, so the attribute goes on the element itself
  const row = useRef<HTMLDivElement>(null);
  const described = [help ? `${id}-help` : "", e.serverReads ? `${id}-reads` : "", needs ? `${id}-needs` : ""].filter(Boolean).join(" ") || null;
  useEffect(() => {
    const el = row.current?.querySelector<HTMLElement>(`#${CSS.escape(id)}`);
    if (!el) return;
    if (described) el.setAttribute("aria-describedby", described);
    else if (el.getAttribute("aria-describedby")?.split(/\s+/).every((x) => x.endsWith("-help") || x.endsWith("-reads") || x.endsWith("-needs")))
      el.removeAttribute("aria-describedby");
  });
  const icon = arrow && (arrow.shows ? <ChevronDown size={16} aria-hidden /> : <ChevronRight size={16} aria-hidden />);
  return (
    <div className={"k-sform-row" + (changed ? " changed" : "") + (shownError ? " invalid" : "") + (needs ? " unused" : "")} ref={row} data-setting={e.path}
      style={depth ? { "--k-depth": depth } as CSSProperties : undefined}>
      <div className="k-sform-meta">
        <div className="k-sform-label">
          {/* the click takes the focus itself (WebKit gives a clicked button none), so a row that goes never has it */}
          {onTurn ? (
            <button type="button" className="k-sform-arrow" aria-expanded={arrow!.shows} aria-labelledby={`${id}-name`}
              onClick={(event) => { event.currentTarget.focus(); onTurn(); }}>{icon}</button>
          ) : icon && <span className="k-sform-arrow">{icon}</span>}
          <label id={`${id}-name`} htmlFor={id}>{name}</label>
          {e.requiresRestart && <span className="k-word-sm k-tone-warn" title={t("ui.schemaForm.restartTitle")}>{t("ui.schemaForm.restart")}</span>}
          {e.synced && <span className="k-word-sm k-tone-info" title={t("ui.schemaForm.syncedTitle")}>{t("ui.schemaForm.synced")}</span>}
          {pending && <span className="k-word-sm k-tone-ember" title={t("ui.schemaForm.pendingTitle")}>{t("ui.schemaForm.pending")}</span>}
        </div>
        {help && <Comment id={`${id}-help`} text={help} clamp={clamp} label={name} />}
        {e.serverReads && <span id={`${id}-reads`} className="k-hint">{t("ui.schemaForm.serverReads")}</span>}
        {needs && <span id={`${id}-needs`} className="k-hint k-sform-needs">{needs}</span>}
        <span className="k-sform-key">{e.path}</span>
      </div>
      <div className="k-sform-control"
        onInput={preview && ((event) => {
          const input = event.target;
          if (disabled || !(input instanceof HTMLInputElement) || e.type === "bool" || e.type.startsWith("list<")) return;
          const value = e.type === "int" || e.type === "float" ? typedNumber(input.value) : input.value;
          preview({ path: e.path, value });
        })}
        onBlur={preview && (() => preview())}
        onKeyDown={preview && ((event) => { if (event.key === "Escape") preview(); })}>
        <Control id={id} entry={e} value={v} set={set} disabled={disabled} invalid={!!shownError} optionLabels={optionLabels} />
        {shownError && <span className="k-error-text">{shownError}</span>}
        {changed && (
          <span className="k-sform-default">
            {rich("ui.schemaForm.default", { value: <span className="k-mono">{fmt(e.default)}</span> })}
            {onReset && <> · <button type="button" className="k-link" aria-label={t("ui.schemaForm.resetLabel", { name })} onClick={() => onReset(e.path)} disabled={off}>{t("common.reset")}</button></>}
          </span>
        )}
      </div>
    </div>
  );
}

/** The longest line of help a row shows whole. */
const LINE = 90;
/** Takes more room than that line: a Chinese, Japanese or Korean character is two wide. */
const long = (s: string) => s.length + (s.match(/[\u3000-\u9fff\uac00-\ud7a3\uff00-\uff60]/g)?.length ?? 0) > LINE;
const foldWords = (s: string) => s.normalize("NFD").replace(/\p{M}+/gu, "").toLocaleLowerCase().replace(/[^\p{L}\p{N}]+/gu, " ").trim();
const upperFirst = (s: string) => s.charAt(0).toLocaleUpperCase() + s.slice(1);

/** Parentheses, and the full-width ones and quotation marks of Chinese and Japanese (a 。 inside them ends no sentence). */
const OPEN = "(（「『", CLOSE = ")）」』";

/** Where `sep` first stands outside parentheses in `text`, from `from` on (-1: nowhere). */
function outside(text: string, sep: string, from = 0): number {
  let depth = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (OPEN.includes(c)) depth++;
    else if (CLOSE.includes(c)) depth = Math.max(0, depth - 1);
    if (depth === 0 && i >= from && text.startsWith(sep, i)) return i;
  }
  return -1;
}

/** `text` without its parentheses ("(0: off; 1 to 19 count as 20)"). */
const unbracketed = (text: string) => {
  let out = "", depth = 0;
  for (const c of text) {
    if (c === "(") depth++;
    else if (c === ")") depth = Math.max(0, depth - 1);
    else if (depth === 0) out += c;
  }
  return out.replace(/\s+([,.;:])/g, "$1").replace(/\s{2,}/g, " ").trim();
};

/** The part before a comment's colon only names its subject: it says when the entry applies ('With the look "theme"'),
 *  repeats the row's name ("Kiln's frame cap" for Frame cap), or is a few words ("Chat history"). */
function subjectOnly(subject: string, label?: string): boolean {
  const s = foldWords(subject);
  if (/^with\b/.test(s) || subject.trim().split(/\s+/).length <= 3) return true;
  const l = label ? foldWords(label) : "";
  return !!l && (s === l || s.endsWith(` ${l}`));
}

/** A clause of `text` short enough for one line: the text as it is, without its parentheses, or its first clause. */
function oneLine(text: string, label?: string): string {
  if (!long(text)) return text;
  const plain = unbracketed(text);
  // the plain text, unless all it says is the row's name ("The theme" for Theme)
  const bare = (s: string) => foldWords(s).replace(/^the /, "");
  if (!long(plain) && (!label || bare(plain) !== bare(label))) return plain;
  let at = -1;
  // 。 and ； end a clause in Japanese and Chinese, which leave no space after them
  for (const sep of [": ", ". ", "; ", "。", "；"]) {
    const i = outside(plain, sep, 12);
    if (i >= 12 && i <= LINE && (at < 0 || i < at)) at = i;
  }
  if (at > 0) return plain.slice(0, at) + (plain[at] === "." || plain[at] === "。" ? plain[at] : "");
  // nowhere to cut: a text of few characters shows whole rather than losing words
  if (text.length <= LINE) return text;
  const space = plain.lastIndexOf(" ", 80);
  let cut = space > 20 ? space : 80;
  // never inside a character of two units (an emoji)
  if (/[\ud800-\udbff]/.test(plain[cut - 1] ?? "")) cut--;
  return `${plain.slice(0, cut)}…`;
}

/** A long comment's line of help (null: the comment is short enough to show whole). The part before the colon is kept
 *  when it says what the entry is ("A small readout in a corner of the game: …"); when it only names the subject
 *  ('With the DLSS render size custom: render width…', "Kiln's frame cap: the game renders…", "Chat history: Up/Down…"),
 *  the line is the clause after it. Either way the line is cut at its first clause, parentheses left out. */
export function commentHead(text: string, label?: string): string | null {
  if (!long(text)) return null;
  const colon = outside(text, ": ");
  const body = colon > 0 && subjectOnly(text.slice(0, colon), label) ? upperFirst(text.slice(colon + 2).trim()) : text;
  const head = oneLine(body, label);
  return head === text ? null : head;
}

/** An entry's comment; with `clamp`, a long one shows one line (commentHead) and More. */
function Comment({ id, text, clamp, label }: { id: string; text: string; clamp?: boolean; label?: string }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const head = clamp ? commentHead(text, label) : null;
  if (!head) return <span className="k-hint" id={id}>{text}</span>;
  return (
    <span className="k-hint">
      <span id={id}>{open ? text : head}</span>
      <button type="button" className="k-link k-sform-more" aria-expanded={open} onClick={() => setOpen(!open)}>{open ? t("ui.schemaForm.less") : t("ui.schemaForm.more")}</button>
    </span>
  );
}

function fmt(v: Json): string {
  if (typeof v === "string") return `"${v}"`;
  return JSON.stringify(v);
}

function Control({ id, entry: e, value, set, disabled, invalid, optionLabels }: { id: string; entry: SnapshotEntry; value: Json; set: (v: Json) => void; disabled?: boolean; invalid?: boolean; optionLabels?: Record<string, string> }): ReactNode {
  const ty = e.type;
  if (ty === "bool") return <Toggle id={id} checked={value === true} onChange={set} disabled={disabled} aria-label={e.path} />;
  if (ty === "int" || ty === "float") {
    const n = typeof value === "number" ? value : Number(value);
    if (e.min !== undefined && e.max !== undefined && e.max > e.min && e.max - e.min <= 100000)
      return <Slider id={id} value={n} min={e.min} max={e.max} step={sliderStep(e)} softMin={e.softMin === true} softMax={e.softMax === true} integer={ty === "int"} onCommit={set} disabled={disabled} aria-label={e.path} />;
    const hard = hardRange(e);
    return <NumberInput id={id} value={Number.isNaN(n) ? null : n} integer={ty === "int"} min={hard.min} max={hard.max} onCommit={set} disabled={disabled} invalid={invalid} />;
  }
  if (ty === "enum") {
    const opts = e.options ?? [];
    const cur = typeof value === "string" ? value : "";
    const choices = (opts.includes(cur) ? opts : [cur, ...opts]).map((value) => ({ value, label: optionLabels?.[value] ?? value }));
    return <Select id={id} value={cur} options={choices} onChange={set} disabled={disabled} invalid={invalid} />;
  }
  if (ty === "duration") return <CommitText id={id} value={typeof value === "string" ? value : String(value ?? "")} onCommit={set} disabled={disabled} invalid={invalid} placeholder="5m" mono />;
  if (ty.startsWith("list<")) return <ListEdit id={id} inner={ty.slice(5, -1)} value={Array.isArray(value) ? value : []} onCommit={set} disabled={disabled} />;
  return <CommitText id={id} value={typeof value === "string" ? value : value === null ? "" : String(value)} onCommit={set} disabled={disabled} invalid={invalid} />;
}

function CommitText({ value, onCommit, ...rest }: { id: string; value: string; onCommit: (v: string) => void; disabled?: boolean; invalid?: boolean; placeholder?: string; mono?: boolean }) {
  const [text, setText] = useState(value);
  const [base, setBase] = useState(value);
  if (base !== value) { setBase(value); setText(value); }
  return <TextInput {...rest} value={text} onChange={(ev) => setText(ev.target.value)} onBlur={() => text !== value && onCommit(text)}
    onKeyDown={(ev) => { if (ev.key === "Enter") onCommit(text); if (ev.key === "Escape") setText(value); }} spellCheck={false} />;
}

function parseItem(inner: string, text: string): Json | undefined {
  const s = text.trim();
  if (!s) return undefined;
  if (inner === "int") return /^-?\d+$/.test(s) ? Number(s) : undefined;
  if (inner === "float") return Number.isNaN(Number(s)) ? undefined : Number(s);
  if (inner === "bool") return s === "true" ? true : s === "false" ? false : undefined;
  if (inner === "duration") return parseDuration(s) !== null ? s : undefined;
  return s;
}

function ListEdit({ id, inner, value, onCommit, disabled }: { id: string; inner: string; value: Json[]; onCommit: (v: Json[]) => void; disabled?: boolean }) {
  const t = useT();
  const [text, setText] = useState("");
  const item = parseItem(inner, text);
  const add = () => { if (item !== undefined) { onCommit([...value, item]); setText(""); } };
  return (
    <div className="k-list-edit">
      {value.length > 0 && (
        <div className="k-chip-row">
          {value.map((x, i) => (
            <span key={i} className="k-chip">{String(x)}
              <button type="button" aria-label={t("ui.schemaForm.removeItem", { item: String(x) })} disabled={disabled} onClick={() => onCommit(value.filter((_, j) => j !== i))}><X size={12} /></button>
            </span>
          ))}
        </div>
      )}
      <div className="k-input-group">
        <TextInput id={id} value={text} onChange={(e) => setText(e.target.value)} placeholder={t("ui.schemaForm.addItem", { type: inner })} disabled={disabled} mono
          invalid={text.trim() !== "" && item === undefined} onKeyDown={(e) => { if (e.key === "Enter") { e.preventDefault(); add(); } }} />
        <IconButton label={t("common.add")} icon={<Plus />} variant="secondary" onClick={add} disabled={disabled || item === undefined} />
      </div>
    </div>
  );
}
