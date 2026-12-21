// /servers/:id/admin/gamedata: kiln.gamedata through
// Kiln.Admin's gamedata_* ops: find an entry by name (the entry picker, in groups by section) or browse a section, and
// edit its values with typed controls (template_fields' type for templates, the value's own shape for the other
// sections): numbers as steppers, switches, lists as rows, each with the game's value and a reset. Setting a path by
// hand (pack values like {"mul": 1.5}) and the raw JSON are the advanced views. Changes are Kiln.Admin's layers: they
// end when it unloads.
import { useCallback, useMemo, useState } from "react";
import { useAdminCall, useAdminQuery, useHasOp } from "../../api/admin";
import { useT } from "../../i18n";
import { NeedsOp, withAdmin } from "../common";
import { OfflineNote } from "../ConnectionBar";
import { Choice } from "../pick/controls";
import { useCreatureRows } from "../pick/CreaturePicker";
import { EntryIcon, GAMEDATA_SECTIONS, GameDataEntryPicker, gameDataHit, type GameDataRow as Hit } from "../pick/EntryPicker";
import { Name, entryLabel, useGameNames } from "../pick/names";
import { LiveInput, entryLeaves, gameDataSpec, sameValue, showValue } from "../pick/fields";
import { Badge, Button, Card, EmptyState, JsonView, NameId, Page, PageHeader, Table, TextInput, confirm, toast, toastError, toastOk, undoAction } from "../ui";

interface Field { path: string; type: string; value: unknown; writable: boolean; original: unknown }
// template_fields returns null for original until the game records a layer on this field.
const templateFieldChanged = (f: Field) => f.original != null && !sameValue(f.value, f.original);
interface Status { ready: boolean; sections?: Record<string, { count: number; changed: number }> }

const SECTIONS: readonly string[] = GAMEDATA_SECTIONS;

/** A template can also have a name in the creature catalog. */
function useEntryHit() {
  const creatures = useCreatureRows();
  return useMemo(() => {
    const shown = new Map(creatures.rows.filter((c) => c.display).map((c) => [c.name.toLowerCase(), c.display!]));
    return (h: Hit) => gameDataHit(h, h.section === "templates" ? shown.get(h.name.toLowerCase()) : undefined);
  }, [creatures.rows]);
}

/** A value text as pack JSON: JSON when it parses (numbers, true, {"mul": 1.5}, ["Move"]), else a plain string. */
function packValue(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}

function GameDataPage() {
  const t = useT();
  const status = useAdminQuery<Status>("gamedata_status", {}, { refetchInterval: 15000 });
  // "": every section at once (the picker); a section: the picker searches it and the table lists it
  const [only, setOnly] = useState("");
  const [entry, setEntry] = useState<Hit | null>(null);
  const browse = useAdminQuery<Hit[]>("gamedata_search", { section: only, q: "", limit: 200 }, { enabled: !!only, staleTime: 30_000 });
  const sec = status.data?.sections;
  const label = useCallback((s: string) => s, []);
  const asHit = useEntryHit();
  const game = useGameNames();
  const shown = (h: Hit) => entryLabel(asHit(h), { game });
  return (
    <Page>
      <PageHeader title={t("admin.gameData.title")} sub={sec ? SECTIONS.filter((s) => sec[s]).map((s) => (sec[s].changed ? t("admin.gameData.sectionChanged", { section: s, count: sec[s].count, changed: sec[s].changed }) : t("admin.gameData.section", { section: s, count: sec[s].count }))).join(" · ") : t("admin.gameData.sub")} />
      <OfflineNote />
      <NeedsOp ops={["gamedata_status", "gamedata_search", "gamedata_get"]} what={t("admin.gameData.title")}>
        <div className="k-grid k-grid-2" style={{ alignItems: "start" }}>
          <Card title={t("admin.gameData.search")} sub={t("admin.gameData.searchSub")}>
            <div className="k-stack">
              <Choice aria-label={t("admin.gameData.sectionLabel")} value={only} onChange={setOnly} segmentedMax={8}
                options={[{ value: "", label: t("admin.pick.entry.all") }, ...SECTIONS.map((s) => ({ value: s, label: s }))]} />
              <GameDataEntryPicker aria-label={t("admin.gameData.search")} only={only || null} label={label} placeholder={t("admin.gameData.pickPlaceholder")}
                value={entry ? { kind: entry.section, name: entry.name, hit: asHit(entry) } : null}
                onChange={(ref, hit) => setEntry(ref ? { id: "", ...hit, section: ref.kind, name: ref.name } : null)} />
              {browse.error ? <div className="k-error-text">{browse.error.message}</div> : null}
              {only ? (
                <Table aria-label={t("admin.gameData.entries")} rows={browse.data ?? []} rowKey={(h) => h.id} maxHeight={420} selectedKey={entry?.section === only ? entry.id : null} onRowClick={setEntry}
                  empty={<EmptyState title={t("admin.gameData.nothingFound")} hint={t("admin.gameData.nothingFoundHint")} />}
                  columns={[
                    { key: "n", header: t("admin.gameData.entry"), render: (h) => <span className="ka-item-cell"><EntryIcon hit={{ kind: h.section, name: h.name }} size={30} /><NameId name={<><Name label={shown(h)} rawId={h.name} /> {h.modified ? <Badge tone="ember">{t("admin.gameData.changed")}</Badge> : null} {h.clone ? <Badge tone="info">{t("admin.gameData.clone")}</Badge> : null}</>} /></span>, sort: (a, b) => shown(a).name.localeCompare(shown(b).name) },
                    { key: "i", header: t("admin.items.colId"), width: "110px", render: (h) => <span className="k-mono">{h.id}</span> },
                  ]} />
              ) : <span className="k-hint">{t("admin.gameData.browseHint")}</span>}
            </div>
          </Card>
          {entry ? <EntryCard key={entry.section + entry.name} hit={entry} /> : <Card title={t("admin.gameData.entry")}><EmptyState title={t("admin.gameData.noEntry")} hint={t("admin.gameData.noEntryHint")} /></Card>}
        </div>
      </NeedsOp>
      <div className="k-hint">{t("admin.gameData.valuesHint")}</div>
    </Page>
  );
}

function EntryCard({ hit }: { hit: Hit }) {
  const t = useT();
  const asHit = useEntryHit();
  const game = useGameNames();
  const isTemplate = hit.section === "templates";
  const hasFields = useHasOp("template_fields");
  const typed = isTemplate && hasFields;
  const [json, setJson] = useState(false);
  const fields = useAdminQuery<Field[]>("template_fields", { entry: hit.name }, { enabled: typed });
  // the whole entry: the other sections' rows are made of it; a template's only for the raw JSON view
  const whole = useAdminQuery<unknown>("gamedata_get", { section: hit.section, entry: hit.name, path: "" }, { enabled: !typed || json });
  const [filter, setFilter] = useState("");
  // paths set from here since the card opened (the other sections' rows have no game value to compare with)
  const [touched, setTouched] = useState<ReadonlySet<string>>(new Set());
  // (refetch runs a disabled query too: template_fields only for a template)
  const refresh = () => { if (typed) void fields.refetch(); if (!typed || json) void whole.refetch(); };
  const set = useAdminCall<{ applied: number }>("gamedata_set");
  const reset = useAdminCall<{ reset: boolean }>("gamedata_reset", { onSuccess: (r) => { toastOk(r.reset ? t("common.reset") : t("admin.gameData.nothingToReset")); refresh(); }, onError: (e) => toastError(e) });
  const rows = useMemo<Field[]>(
    () => (typed ? fields.data ?? [] : entryLeaves(whole.data).map((r) => ({ path: r.path, type: "", value: r.value, writable: r.writable, original: undefined }))),
    [typed, fields.data, whole.data],
  );
  const f0 = filter.toLowerCase();
  const list = rows.filter((f) => !f0 || f.path.toLowerCase().includes(f0));
  // a role whose session has no gamedata_set (a moderator on Kilnwarden) reads the values, it does not get controls
  const canSet = useHasOp("gamedata_set");
  const canReset = useHasOp("gamedata_reset");
  // a value's change goes when the admin stops changing it (pick/fields.tsx LiveInput: one call, one refresh of the
  // rows, for ten presses of a stepper); its toast can take it back: to the game's value where it had that, else to
  // the value it had
  const apply = (f: Field, value: unknown): Promise<unknown> => {
    setTouched((s) => new Set(s).add(f.path));
    const wasGame = typed && !templateFieldChanged(f);
    const before = f.value;
    return set.mutateAsync({ section: hit.section, entry: hit.name, path: f.path, value: value as never }).then((r) => {
      toast.ok(t("admin.gameData.setDone", { n: r.applied }), f.path, { actions: wasGame && !canReset ? [] : [undoAction(() => (wasGame ? undo(f.path) : set.mutate(
        { section: hit.section, entry: hit.name, path: f.path, value: before as never },
        { onSuccess: (x) => { toastOk(t("admin.gameData.setDone", { n: x.applied }), f.path); refresh(); }, onError: (e) => toastError(e) },
      )))] });
      refresh();
    }, (e) => { toastError(e); refresh(); });
  };
  const resetAll = async () => {
    if (!(await confirm({ title: t("admin.gameData.resetAll"), body: <p>{t("admin.gameData.resetAllTip")}</p>, ok: t("common.reset") }))) return;
    setTouched(new Set());
    reset.mutate({ section: hit.section, entry: hit.name, path: "" });
  };
  const undo = (path: string) => {
    setTouched((s) => { const n = new Set(s); n.delete(path); return n; });
    reset.mutate({ section: hit.section, entry: hit.name, path });
  };
  const changed = (f: Field) => (typed ? templateFieldChanged(f) : touched.has(f.path));
  const error = (typed ? fields.error : whole.error)?.message;
  return (
    <Card className="ka-entry" title={
      <span className="ka-entry-head">
        <EntryIcon hit={{ kind: hit.section, name: hit.name }} size={48} />
        <span className="ka-entry-titles">
          <span className="ka-entry-name"><Name label={entryLabel(asHit(hit), { game })} rawId={[hit.name, hit.id, hit.guid].filter(Boolean).join(" · ")} /></span>
          <span className="ka-entry-sub"><span className="k-badge k-tone-ember">{hit.section}</span></span>
        </span>
      </span>}
      actions={canReset && (hit.modified || touched.size) ? <Button size="s" variant="ghost" loading={reset.isPending} title={t("admin.gameData.resetAllTip")} onClick={() => void resetAll()}>{t("admin.gameData.resetAll")}</Button> : null}>
      <div className="k-stack">
        {error ? <div className="k-error-text">{error}</div> : null}
        <TextInput aria-label={t("admin.gameData.filterFields")} placeholder={t("admin.gameData.filterFieldsPlaceholder")} value={filter} onChange={(e) => setFilter(e.target.value)} />
        {list.length ? (
          <table className="ka-fields">
            <thead><tr><th>{t("admin.gameData.path")}</th><th>{t("admin.gameData.value")}</th><th>{t("admin.content.gameValue")}</th><th /></tr></thead>
            <tbody>
              {list.slice(0, 200).map((f) => (
                <tr key={f.path} className={(changed(f) ? "changed " : "") + (f.writable ? "" : "ro")}>
                  <td className="path">{f.path}{f.type ? <div className="k-hint">{f.type.replace(/^keen::/, "")}</div> : null}</td>
                  <td className="val">{f.writable && canSet
                    ? <LiveInput spec={gameDataSpec(f.type, f.value)} value={f.value} aria-label={f.path} send={(v) => apply(f, v)} />
                    : showValue(f.value)}</td>
                  <td className="val k-muted">{typed && changed(f) ? showValue(f.original) : ""}</td>
                  <td style={{ whiteSpace: "nowrap", textAlign: "right" }}>
                    {changed(f) && f.writable && canReset ? <Button size="s" variant="ghost" loading={reset.isPending && reset.variables?.path === f.path} onClick={() => undo(f.path)}>{t("common.reset")}</Button> : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : (typed ? fields.data : whole.data !== undefined) ? <EmptyState title={t("admin.content.noFieldMatches")} /> : null}
        {list.length > 200 ? <div className="k-hint">{t("admin.content.first200", { n: list.length })}</div> : null}
        {canSet ? <PathByHand hit={hit} onDone={refresh} /> : null}
        <div className="ka-advanced">
          <button type="button" className="k-link" aria-expanded={json} onClick={() => setJson(!json)}>{t("admin.pick.advancedJson")}</button>
          {json ? (whole.data !== undefined ? <JsonView value={whole.data} /> : whole.error ? <div className="k-error-text">{whole.error.message}</div> : null) : null}
        </div>
      </div>
    </Card>
  );
}

/** Advanced: a path and a pack value typed by hand (multipliers like {"mul": 1.5}, paths the rows do not list). */
function PathByHand({ hit, onDone }: { hit: Hit; onDone: () => void }) {
  const t = useT();
  const canReset = useHasOp("gamedata_reset");
  const [open, setOpen] = useState(false);
  const [path, setPath] = useState("");
  const [value, setValue] = useState("");
  const cur = useAdminQuery<Field>("gamedata_get", { section: hit.section, entry: hit.name, path }, { enabled: open && path.trim().length > 0 });
  const done = () => { void cur.refetch(); onDone(); };
  const set = useAdminCall<{ applied: number }>("gamedata_set", { onSuccess: (r) => { toastOk(t("admin.gameData.setDone", { n: r.applied })); done(); }, onError: (e) => toastError(e) });
  const reset = useAdminCall<{ reset: boolean }>("gamedata_reset", { onSuccess: (r) => { toastOk(r.reset ? t("common.reset") : t("admin.gameData.nothingToReset")); done(); }, onError: (e) => toastError(e) });
  const show = (v: unknown) => (typeof v === "string" ? v : JSON.stringify(v));
  return (
    <div className="ka-advanced">
      <button type="button" className="k-link" aria-expanded={open} onClick={() => setOpen(!open)}>{t("admin.pick.advancedPath")}</button>
      {open ? (
        <>
          <div className="ka-inline">
            <TextInput aria-label={t("admin.gameData.path")} mono placeholder={t("admin.gameData.pathPlaceholder")} value={path} onChange={(e) => setPath(e.target.value)} style={{ width: 260 }} />
            <TextInput aria-label={t("admin.gameData.value")} mono placeholder={t("admin.gameData.valuePlaceholder")} value={value} onChange={(e) => setValue(e.target.value)} style={{ width: 170 }} />
            <Button size="s" variant="primary" disabled={!path.trim() || !value.trim()} loading={set.isPending}
              onClick={() => set.mutate({ section: hit.section, entry: hit.name, path: path.trim(), value: packValue(value.trim()) as never })}>{t("admin.gameData.set")}</Button>
            {canReset ? <Button size="s" variant="ghost" disabled={!path.trim()} loading={reset.isPending} onClick={() => reset.mutate({ section: hit.section, entry: hit.name, path: path.trim() })}>{t("common.reset")}</Button> : null}
          </div>
          {cur.data && path.trim() ? (
            <div className="k-hint k-mono">{cur.data.writable ? t("admin.gameData.fieldInfo", { type: cur.data.type, value: show(cur.data.value), original: show(cur.data.original) }) : t("admin.gameData.fieldInfoRo", { type: cur.data.type, value: show(cur.data.value), original: show(cur.data.original) })}</div>
          ) : cur.error ? <div className="k-error-text">{cur.error.message}</div> : null}
        </>
      ) : null}
    </div>
  );
}

export default withAdmin(GameDataPage);
