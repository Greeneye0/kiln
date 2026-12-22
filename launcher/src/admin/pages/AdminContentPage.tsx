// /servers/:id/admin/content: kiln.content as Kiln.Admin serves it: registry status, the
// data-pack report and re-apply, mods' new definitions, and a lookup to read, change and reset one field of an item,
// recipe, loot entry or drop table (content_search/content_entry/content_set/content_reset; content_get as a fallback
// on an older Kiln.Admin). Changes made here are Kiln.Admin's layer: temporary.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useMemo, useState, type ReactNode } from "react";
import { useAdminCall, useAdminQuery, useHasOp } from "../../api/admin";
import type { Json } from "../../api/shared";
import { rich, t as tr, useT } from "../../i18n";
import { FIELD, NeedsOp, definitionName, useModItemNames, useServerId, withAdmin } from "../common";
import { OfflineNote } from "../ConnectionBar";
import { Choice } from "../pick/controls";
import { ContentEntryPicker, EntryIcon, entryKey, type EntryRef } from "../pick/EntryPicker";
import { AdvancedJson, LiveInput, contentSpec, parseContentValue, toContentValue } from "../pick/fields";
import { ItemIcon } from "../pick/icons";
import { categoryLabel, rarityTone, rarityWord } from "../pick/ItemPicker";
import { Name, entryLabel, itemLabel, useGameNames } from "../pick/names";
import type { ContentEntry, ContentField, ContentKind, ContentStatus, ContentValue, PackReport, RecipeStack } from "../types";
import {
  Badge, Banner, Button, Card, EmptyState, KeyValue, NameId, Page, PageHeader, Stat, Stats, Table, Tabs, TextInput, Toggle,
  cx, toast, toastError, toastOk, undoAction,
} from "../ui";

const kinds = (): { id: ContentKind; label: string }[] => [{ id: "items", label: tr("admin.content.kindItems") }, { id: "recipes", label: tr("admin.content.kindRecipes") }, { id: "loot", label: tr("admin.content.kindLoot") }, { id: "drops", label: tr("admin.content.kindDrops") }];
interface Definition {
  kind: string;
  guid: string;
  id: string;
  name: string;
  base?: string;
  owner?: string;
  state?: string;
  mod?: string;
  displayName?: string;
  languages?: string[];
  definition?: Json;
}

function ContentPage() {
  const t = useT();
  const status = useAdminQuery<ContentStatus>("content_status", {}, { refetchInterval: 15_000 });
  const [tab, setTab] = useState<"lookup" | "packs" | "definitions">("lookup");
  const s = status.data;
  return (
    <Page>
      <PageHeader title={t("admin.content.title")} sub={t("admin.content.sub")} />
      <OfflineNote />
      <NeedsOp ops="content_status" what={t("admin.content.what")}>
        <Banner tone="ember" title={t("admin.content.tempTitle")}>
          {rich("admin.content.tempBody", { path: <span className="k-mono">content/*.json</span> })}
        </Banner>
        {s ? (
          <Stats>
            <Stat k={t("admin.content.statRegistries")} v={s.ready ? t("admin.content.ready") : t("admin.content.loadingState")} s={s.detail} />
            <Stat k={t("admin.content.kindItems")} v={s.items} s={t("admin.content.statLoot", { n: s.loot })} />
            <Stat k={t("admin.content.kindRecipes")} v={s.recipes} s={t("admin.content.statDrops", { n: s.drops })} />
            <Stat k={t("admin.content.statChanged")} v={s.changed} s={t("admin.content.statChangedSub")} />
            <Stat k={t("admin.content.dataPacks")} v={s.packs} s={s.stackGuard ? t("admin.content.statPacksGuard", { errors: s.errors, conflicts: s.conflicts }) : t("admin.content.statPacks", { errors: s.errors, conflicts: s.conflicts })} />
          </Stats>
        ) : status.error ? <Banner tone="warn">{status.error.message}</Banner> : null}
        <Tabs value={tab} onChange={setTab} items={[{ id: "lookup", label: t("admin.content.lookUp") }, { id: "packs", label: t("admin.content.dataPacks"), count: s?.packs }, { id: "definitions", label: t("admin.content.newContent") }]} />
        {tab === "lookup" ? <Lookup /> : tab === "packs" ? <Packs /> : <Definitions />}
      </NeedsOp>
    </Page>
  );
}

function Lookup() {
  const t = useT();
  // "": every registry at once
  const [only, setOnly] = useState<ContentKind | "">("");
  const [entry, setEntry] = useState<EntryRef | null>(null);
  const hasEntry = useHasOp("content_entry");
  const label = useCallback((k: string) => kinds().find((x) => x.id === k)?.label ?? k, [t]); // eslint-disable-line react-hooks/exhaustive-deps
  return (
    <>
      <Card title={t("admin.content.lookUp")} actions={<Choice aria-label={t("admin.content.registry")} value={only} onChange={(k) => setOnly(k as ContentKind | "")}
        options={[{ value: "", label: t("admin.pick.entry.all") }, ...kinds().map((k) => ({ value: k.id, label: k.label }))]} />}>
        <ContentEntryPicker aria-label={t("admin.content.lookUp")} value={entry} onChange={setEntry} only={only || null} label={label} placeholder={t("admin.content.pickPlaceholder")} />
        <div className="k-hint" style={{ marginTop: 6 }}>{t("admin.content.debugHint")}</div>
      </Card>
      {entry ? (hasEntry ? <EntryView key={entryKey(entry.kind, entry.name)} kind={entry.kind as ContentKind} name={entry.name} /> : <SingleField kind={entry.kind as ContentKind} entry={entry.name} />) : <Card><EmptyState title={t("admin.content.lookEmpty")} hint={t("admin.content.lookEmptyHint")} /></Card>}
    </>
  );
}

/** A recipe's ingredients or results as rows: the item's icon and the name players see (its debug name only its hover
 *  title), and how many (a stepper where the registry lets the count be set). */
function IngredientRows({ title, stacks, prefix, count }: { title: string; stacks?: RecipeStack[]; prefix: string; count: (path: string, shown: ReactNode) => ReactNode }) {
  const t = useT();
  const mod = useModItemNames();
  const game = useGameNames();
  if (!stacks?.length) return null;
  return (
    <div className="ka-ingredients" role="group" aria-label={title}>
      <b className="ka-ingredients-title">{title}</b>
      {stacks.map((i, n) => (
        <div key={n} className="ka-ingredient">
          <ItemIcon name={i.name ?? null} size={36} />
          <span className="ka-ingredient-name">
            {i.name
              ? <span className="ka-ingredient-shown"><Name label={itemLabel({ id: i.id ?? i.item, debug: i.name, name: i.display }, { game, mod })} rawId={i.name} /></span>
              : <span className="ka-ingredient-shown">{i.category && i.category !== "0" ? t("admin.content.anyOfCategory", { category: String(i.category) }) : i.item}</span>}
          </span>
          <span className="ka-ingredient-count">{count(`${prefix}[${n}].count`, <span className="k-mono">× {i.count}</span>)}</span>
        </div>
      ))}
    </div>
  );
}

function EntryView({ kind, name }: { kind: ContentKind; name: string }) {
  const t = useT();
  const id = useServerId();
  const qc = useQueryClient();
  const q = useAdminQuery<ContentEntry>("content_entry", { kind, entry: name }, { staleTime: 5_000 });
  const [filter, setFilter] = useState("");
  const [editable, setEditable] = useState(true);
  const [changedOnly, setChangedOnly] = useState(false);
  const [errors, setErrors] = useState<Record<string, string>>({});
  const set = useAdminCall<ContentValue>("content_set");
  const reset = useAdminCall<ContentValue>("content_reset");
  // a role whose session has no content_set (a moderator on Kilnwarden) reads the values, it does not get controls
  const canSet = useHasOp("content_set");
  const canReset = useHasOp("content_reset");
  const game = useGameNames();
  const mod = useModItemNames();
  const patchField = (path: string, r: ContentValue) =>
    qc.setQueriesData<ContentEntry>({ queryKey: ["admin", id, "content_entry", { kind, entry: name }] }, (old) => old && {
      ...old,
      fields: old.fields.map((f) => (f.path === path ? { ...f, value: r.value, original: r.original ?? f.original, changed: r.value !== (r.original ?? f.original) } : f)),
    });
  if (q.error) return <Banner tone="warn">{q.error.message}</Banner>;
  const x = q.data;
  if (!x) return <div className="k-muted">{t("admin.content.readingName", { name: entryLabel({ kind, name }, { game, mod }).name })}</div>;
  // what players call the entry: it leads the card and the toasts; the debug name and ids are only its hover title
  const shown = entryLabel({ kind, id: x.id, name: x.name, display: x.display, item: x.item, icon: x.icon }, { game, mod });
  const f0 = filter.toLowerCase();
  const list = x.fields.filter((f) => (!editable || f.writable) && (!changedOnly || f.changed) && (!f0 || f.path.toLowerCase().includes(f0))).sort((a, b) => Number(!!b.changed) - Number(!!a.changed));
  // the rows above the fields (ingredients, results, a drop table's stacks) show part of the same entry: read it again
  const inRows = (path: string) => /^(inputs|outputs)?\[/.test(path);
  // a field's change goes when the admin stops changing it (pick/fields.tsx LiveInput: one call for ten presses of a
  // stepper); its toast can take it back: to the value it had, or to the game's when it had that
  const apply = (f: ContentField, value: Json): Promise<unknown> => {
    const bad = (m: string) => { setErrors((o) => ({ ...o, [f.path]: m })); return Promise.resolve(); };
    if (typeof value === "number" && !Number.isFinite(value)) return bad(t("admin.content.needNumber"));
    if (typeof value === "number" && f.valueType === "int" && !Number.isInteger(value)) return bad(t("admin.content.needWhole"));
    if (typeof value === "string" && value.length > 2000) return bad(t("admin.content.textMax"));
    const before = { changed: !!f.changed, value: f.value };
    return set.mutateAsync({ kind, entry: x.name, field: f.path, value }).then((r) => {
      patchField(f.path, r);
      setErrors(({ [f.path]: _d, ...rest }) => rest);
      toast.ok(`${shown.name}: ${f.path} = ${r.value}`, t("admin.content.untilReload"), { actions: before.changed || canReset ? [undoAction(() => back(f, before))] : [] });
      if (inRows(f.path)) void q.refetch();
    }, (e: Error) => { setErrors((o) => ({ ...o, [f.path]: e.message })); });
  };
  const undo = (f: ContentField) => reset.mutate({ kind, entry: x.name, field: f.path }, {
    onSuccess: (r) => { patchField(f.path, r); toastOk(t("admin.content.backTo", { name: shown.name, path: f.path, value: r.value })); if (inRows(f.path)) void q.refetch(); },
    onError: (e) => toastError(e),
  });
  /** A toast's Undo: the field as it was before that change. */
  const back = (f: ContentField, before: { changed: boolean; value?: string }) => {
    if (!before.changed) return undo(f);
    const spec = contentSpec(f);
    set.mutate({ kind, entry: x.name, field: f.path, value: toContentValue(spec, parseContentValue(spec, before.value)) }, {
      onSuccess: (r) => { patchField(f.path, r); toastOk(t("admin.content.backTo", { name: shown.name, path: f.path, value: r.value })); if (inRows(f.path)) void q.refetch(); },
      onError: (e) => toastError(e),
    });
  };
  /** A field's typed control, applied as it is changed (LiveInput); where this session may not set it, its text. */
  const editor = (f: ContentField) => {
    if (!canSet) return f.value === "" ? t("admin.content.none") : f.value;
    const spec = contentSpec(f);
    return <LiveInput spec={spec} value={parseContentValue(spec, f.value)} aria-label={f.path} send={(v) => apply(f, toContentValue(spec, v))} />;
  };
  /** A cell of the rows above: the field's control where the registry has that field and lets it be set, else the text. */
  const cell = (path: string, shown: ReactNode) => {
    const f = x.fields.find((y) => y.path === path);
    return f && f.writable && !f.error && canSet ? editor(f) : shown;
  };
  return (
    <Card className="ka-entry" title={
      <span className="ka-entry-head">
        <EntryIcon hit={{ kind, name: x.name, icon: x.icon, rarity: x.rarity, category: x.category }} size={48} />
        <span className="ka-entry-titles">
          <span className={cx("ka-entry-name", rarityTone(x.rarity))}><Name label={shown} rawId={[x.name, x.id, x.guid].filter(Boolean).join(" · ")} /></span>
          <span className="ka-entry-sub">
            <span className="k-badge k-tone-ember">{kinds().find((k) => k.id === kind)?.label ?? kind}</span>
            {x.category && !/^\d+$/.test(x.category) ? <span className="k-badge k-tone-idle">{categoryLabel(x.category)}</span> : null}
            {x.rarity && !/^\d+$/.test(x.rarity) ? <span className={cx("k-badge", rarityTone(x.rarity))}>{rarityWord(x.rarity)}</span> : null}
          </span>
        </span>
      </span>}
      actions={x.modified ? <Badge tone="ember" title={t("admin.content.changedTip")}>{t("admin.gameData.changed")}</Badge> : null}>
      <div className="k-stack" style={{ gap: 12 }}>
        <IngredientRows title={t("admin.content.needs")} stacks={x.inputs} prefix="inputs" count={cell} />
        <IngredientRows title={t("admin.content.makes")} stacks={x.outputs} prefix="outputs" count={cell} />
        {x.stacks?.length ? (
          <table className="ka-fields ka-fields-wide"><thead><tr><th>#</th><th>{t("admin.items.colItem")}</th><th className="num">{t("admin.creatures.count")}</th><th className="num">{t("admin.content.chance")}</th><th className="num">{t("admin.content.weight")}</th></tr></thead>
            <tbody>{x.stacks.map((s) => (
              <tr key={s.index}>
                <td>{s.index}</td>
                <td><span className="ka-item-cell"><ItemIcon name={s.name ?? null} size={34} /><span className="ka-ingredient-name">{s.name
                  ? <span className="ka-ingredient-shown"><Name label={itemLabel({ id: s.id ?? s.item, debug: s.name, name: s.display }, { game, mod })} rawId={s.name} /></span>
                  : <span className="ka-ingredient-shown k-mono">{s.item}</span>}</span></span></td>
                <td className="num"><span className="ka-inline" style={{ justifyContent: "flex-end" }}>{cell(`[${s.index}].countMin`, s.countMin)}<span>–</span>{cell(`[${s.index}].countMax`, s.countMax)}</span></td>
                <td className="num">{cell(`[${s.index}].spawnProbability`, s.chance)}</td>
                <td className="num">{cell(`[${s.index}].weight`, s.weight)}</td>
              </tr>
            ))}</tbody></table>
        ) : null}
        <div className="ka-inline">
          <TextInput aria-label={t("admin.gameData.filterFields")} placeholder={t("admin.content.filterFieldsPlaceholder")} value={filter} onChange={(e) => setFilter(e.target.value)} style={{ width: 220 }} />
          <Toggle checked={editable} onChange={setEditable} label={t("admin.content.changeableOnly")} />
          <Toggle checked={changedOnly} onChange={setChangedOnly} label={t("admin.content.changedOnly")} />
          <span className="k-spacer" />
          <span className="k-muted">{t("admin.content.fieldsCount", { n: list.length, total: x.fields.length })}</span>
        </div>
        {list.length ? (
          <table className="ka-fields">
            <thead><tr><th>{t("admin.creatures.field")}</th><th>{t("admin.content.now")}</th><th>{t("admin.content.gameValue")}</th><th /></tr></thead>
            <tbody>
              {list.slice(0, 200).map((f) => (
                <tr key={f.path} className={(f.changed ? "changed " : "") + (f.writable ? "" : "ro")}>
                  <td className="path">{f.path}<div className="k-hint">{f.writable ? f.type : t("admin.content.typeReadOnly", { type: f.type })}</div></td>
                  <td className="val">
                    {f.error ? <span className="k-muted">{f.error}</span> : f.writable ? editor(f) : f.value === "" ? t("admin.content.none") : f.value}
                    {errors[f.path] ? <div className="k-error-text">{errors[f.path]}</div> : null}
                  </td>
                  <td className="val k-muted">{f.changed ? (f.original === "" ? t("admin.content.none") : f.original) : ""}</td>
                  <td style={{ whiteSpace: "nowrap", textAlign: "right" }}>
                    {f.changed && f.writable && canReset ? (
                      <Button size="s" variant="ghost" title={t("admin.content.resetTip")} loading={reset.isPending && reset.variables?.field === f.path} onClick={() => undo(f)}>{t("common.reset")}</Button>
                    ) : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : <EmptyState title={t("admin.content.noFieldMatches")} />}
        {list.length > 200 ? <div className="k-hint">{t("admin.content.first200", { n: list.length })}</div> : null}
      </div>
    </Card>
  );
}

/** Older Kiln.Admin without content_entry: one field at a time (content_get/content_set/content_reset). */
function SingleField({ kind, entry }: { kind: ContentKind; entry: string }) {
  const t = useT();
  const canSet = useHasOp("content_set");
  const canReset = useHasOp("content_reset");
  const [field, setField] = useState("");
  const [cur, setCur] = useState<ContentValue | null>(null);
  const [val, setVal] = useState("");
  const get = useAdminCall<ContentValue>("content_get", { onSuccess: setCur, onError: (e) => toastError(e) });
  // the entry as players call it (a guess where nobody has a name for it): the card's title and the toast; its debug
  // name only the title's hover title
  const shown = entryLabel({ kind, name: entry });
  const set = useAdminCall<ContentValue>("content_set", { onSuccess: (r) => { setCur(r); toastOk(t("admin.content.setTemporary", { entry: shown.name, field, value: r.value })); }, onError: (e) => toastError(e) });
  const reset = useAdminCall<ContentValue>("content_reset", { onSuccess: setCur, onError: (e) => toastError(e) });
  const ok = () => (FIELD.test(field.trim()) ? true : (toastError({ message: t("admin.content.fieldRule") }), false));
  const parsed = (): Json => (val === "true" ? true : val === "false" ? false : val.trim() !== "" && Number.isFinite(Number(val)) ? Number(val) : val);
  return (
    <Card title={<Name label={shown} rawId={entry} />} sub={t("admin.content.singleSub")}>
      <div className="k-stack">
        <div className="ka-inline">
          <TextInput aria-label={t("admin.creatures.field")} placeholder={t("admin.content.fieldPlaceholder")} value={field} onChange={(e) => setField(e.target.value)} mono style={{ width: 260 }} />
          <Button onClick={() => ok() && get.mutate({ kind, entry, field: field.trim() })}>{t("admin.content.read")}</Button>
        </div>
        {cur ? (
          <div className="ka-inline">
            <span>{rich("admin.content.nowGame", { value: <b className="k-mono">{cur.value}</b>, original: <span className="k-mono">{cur.original}</span> })}</span>
            {canSet ? <>
              <TextInput aria-label={t("admin.content.newValue")} placeholder={t("admin.content.newValuePlaceholder")} value={val} onChange={(e) => setVal(e.target.value)} style={{ width: 160 }} />
              <Button size="s" onClick={() => ok() && set.mutate({ kind, entry, field: field.trim(), value: parsed() })}>{t("admin.gameData.set")}</Button>
            </> : null}
            {canReset ? <Button size="s" variant="ghost" onClick={() => ok() && reset.mutate({ kind, entry, field: field.trim() })}>{t("common.reset")}</Button> : null}
          </div>
        ) : null}
      </div>
    </Card>
  );
}

function Packs() {
  const t = useT();
  const id = useServerId();
  const qc = useQueryClient();
  const has = useHasOp("content_report");
  const rep = useAdminQuery<{ report: string }>("content_report", {}, { enabled: has, refetchInterval: 30_000 });
  const reload = useAdminCall<{ report: string }>("content_reload", { onSuccess: (r) => { qc.setQueriesData({ queryKey: ["admin", id, "content_report"] }, r); toastOk(t("admin.content.packsApplied")); }, onError: (e) => toastError(e), invalidates: ["content_status"] });
  const r = useMemo<PackReport>(() => { try { return JSON.parse(rep.data?.report ?? "{}") as PackReport; } catch { return {}; } }, [rep.data]);
  return (
    <div className="k-grid k-grid-2" style={{ alignItems: "start" }}>
      <Card title={t("admin.content.dataPacks")} sub={t("admin.content.packsSub")} actions={<Button size="s" loading={reload.isPending} onClick={() => reload.mutate({})} title={t("admin.content.reapplyTip")}>{t("admin.content.reapply")}</Button>}>
        <div className="ka-list">
          {(r.packs ?? []).length ? r.packs!.map((p) => (
            <div key={p.file} className="k-stack" style={{ gap: 4 }}>
              <div className="ka-row-item"><b className="k-mono">{p.file}</b><span className="k-spacer" /><Badge tone="ok">{t("admin.content.applied", { n: p.applied })}</Badge>{p.errors?.length ? <Badge tone="err">{t("admin.content.errors", { n: p.errors.length })}</Badge> : null}{p.warnings?.length ? <Badge tone="warn">{t("admin.content.warnings", { n: p.warnings.length })}</Badge> : null}</div>
              {(p.errors ?? []).map((e, i) => <div key={i} className="k-error-text">{e}</div>)}
              {(p.warnings ?? []).map((w, i) => <div key={i} className="k-hint" style={{ color: "var(--k-warn)" }}>{w}</div>)}
            </div>
          )) : <EmptyState title={t("admin.content.noPacks")} hint={t("admin.content.noPacksHint")} />}
          {(r.skipped ?? []).length ? <div className="k-hint">{t("admin.content.skipped", { list: r.skipped!.join(", ") })}</div> : null}
        </div>
      </Card>
      <Card title={t("admin.content.conflicts")} sub={t("admin.content.conflictsSub")}>
        {(r.conflicts ?? []).length ? (
          <div className="ka-list">{r.conflicts!.map((c, i) => <div key={i}><div className="k-mono">{c.field}</div><div className="k-hint">{rich("admin.content.conflict", { winnerValue: <b>{c.winnerValue}</b>, winner: c.winner, loserValue: c.loserValue, loser: c.loser })}</div></div>)}</div>
        ) : <EmptyState title={t("admin.content.noConflicts")} />}
      </Card>
    </div>
  );
}

/** A new recipe's ingredients or results (`[{item, count}]` in its definition) as rows with the items' icons. */
function DefinitionStacks({ title, list, names, defs }: { title: string; list: unknown; names: Map<string, string>; defs: Definition[] }) {
  if (!Array.isArray(list) || !list.length) return null;
  const rows = list.filter((i): i is { item: string; count?: number } => !!i && typeof i === "object" && typeof (i as { item?: unknown }).item === "string");
  if (!rows.length) return null;
  // a mod's own item is named by its definition; the game's by its debug name
  const own = (item: string) => { const d = defs.find((x) => x.kind === "item" && x.name === item); return d ? names.get(d.guid) ?? null : null; };
  return (
    <div className="ka-ingredients" role="group" aria-label={title}>
      <b className="ka-ingredients-title">{title}</b>
      {rows.map((i, n) => (
        <div key={n} className="ka-ingredient">
          <ItemIcon name={i.item} size={36} />
          <span className="ka-ingredient-name"><span className="ka-ingredient-shown"><Name label={itemLabel({ debug: i.item, name: own(i.item) })} rawId={i.item} /></span></span>
          <span className="ka-ingredient-count k-mono">× {i.count ?? 1}</span>
        </div>
      ))}
    </div>
  );
}

function Definitions() {
  const t = useT();
  const has = useHasOp("content_definitions");
  const defs = useAdminQuery<Definition[]>("content_definitions", {}, { enabled: has, staleTime: 30_000 });
  const sync = useAdminQuery<{ content: { state: string; fields: number; bytes: number; parts: number } | null }>("sync_status", {}, { refetchInterval: 15_000 });
  const [open, setOpen] = useState<string | null>(null);
  // what players see: the mod's name for it (a recipe without one: what it makes), else the debug name
  const shown = useMemo(() => {
    const items = new Map<string, string>();
    for (const d of defs.data ?? []) if (d.kind === "item") { const n = definitionName(d); if (n) items.set(d.name, n); }
    return new Map((defs.data ?? []).flatMap((d) => { const n = definitionName(d, items); return n ? [[d.guid, n] as [string, string]] : []; }));
  }, [defs.data]);
  const sel = defs.data?.find((d) => d.guid === open) ?? null;
  // what a definition is based on (a game item's or another definition's debug name), as players would call it: a
  // mod's name for its own, else a marked guess; the debug name only the hover title
  const based = (base?: string) => {
    if (!base) return "-";
    const own = defs.data?.find((x) => x.name === base);
    return <Name label={itemLabel({ debug: base, name: own ? shown.get(own.guid) : null })} rawId={base} />;
  };
  return (
    <div className="k-stack" style={{ gap: 16 }}>
      {sync.data ? (
        <Banner tone="info" title={t("admin.content.syncTitle")}>
          {sync.data.content ? t("admin.content.syncServing", { state: sync.data.content.state, fields: sync.data.content.fields, bytes: sync.data.content.bytes, parts: sync.data.content.parts }) : t("admin.content.syncNothing")}
        </Banner>
      ) : null}
      <Card title={t("admin.content.defsTitle")} sub={t("admin.content.defsSub")} flush>
        <Table
          aria-label={t("admin.content.defsTable")}
          rows={defs.data ?? []}
          rowKey={(d) => d.guid}
          selectedKey={open}
          onRowClick={(d) => setOpen(open === d.guid ? null : d.guid)}
          columns={[
            { key: "n", header: t("admin.spawn.colName"), sort: (a, b) => (shown.get(a.guid) ?? a.name).localeCompare(shown.get(b.guid) ?? b.name), render: (d) => <NameId name={<Name label={itemLabel({ debug: d.name, name: shown.get(d.guid) })} rawId={d.name} />} /> },
            { key: "k", header: t("admin.items.colKind"), width: "80px", render: (d) => d.kind },
            { key: "b", header: t("admin.content.basedOn"), render: (d) => based(d.base) },
            { key: "m", header: t("admin.content.mod"), width: "120px", render: (d) => d.mod ?? d.owner ?? "" },
            { key: "s", header: t("admin.players.colState"), width: "110px", render: (d) => <Badge tone={d.state === "registered" ? "ok" : "warn"}>{d.state ?? "?"}</Badge> },
          ]}
          empty={<EmptyState title={has ? t("admin.content.noDefs") : t("admin.content.noDefsOp")} />}
        />
      </Card>
      {sel ? (
        <Card title={<span className="ka-item-cell">{sel.kind === "item" ? <ItemIcon name={sel.name} size={44} /> : null}<span className="ka-entry-name"><Name label={itemLabel({ debug: sel.name, name: shown.get(sel.guid) })} rawId={[sel.name, sel.guid, sel.id].filter(Boolean).join(" · ")} /></span></span>}>
          <div className="k-stack">
            <KeyValue rows={[
              [t("admin.items.colKind"), sel.kind],
              [t("admin.content.basedOn"), <span key="b">{based(sel.base)}</span>],
              [t("admin.content.mod"), sel.mod ?? sel.owner ?? "-"],
              [t("admin.players.colState"), sel.state ?? "?"],
              ...(sel.languages?.length ? [[t("admin.content.languages"), sel.languages.join(", ")] as [ReactNode, ReactNode]] : []),
            ]} />
            <DefinitionStacks title={t("admin.content.needs")} list={(sel.definition as { inputs?: unknown } | null)?.inputs} names={shown} defs={defs.data ?? []} />
            <DefinitionStacks title={t("admin.content.makes")} list={(sel.definition as { outputs?: unknown } | null)?.outputs} names={shown} defs={defs.data ?? []} />
            <AdvancedJson value={sel.definition ?? null} open={2} />
          </div>
        </Card>
      ) : null}
    </div>
  );
}

export default withAdmin(ContentPage);
