// Settings of another engine's mod in a profile (engine_settings_get/set; docs/kiln/engines.md): ShroudForge's
// `extended.mod.json` settings (JSON Schema with x-kiln-* hints) and Shroudtopia's `shroudtopia.json` (schema derived
// from the values) on the shared SchemaForm, one form per x-kiln-group. Kinds without settings show the backend's note.
// Each change writes one top-level key at once, like the config editor. "Open <file>" opens the file the engine reads
// (`openFile`: shroudtopia.json once it exists, the copy in the game's mods folder ShroudForge runs, never the Library's)
// in the desktop's app for it (app_open_file), "Show in folder" shows it selected in its folder (app_open_path).
// EML, XHL and ShroudForge mods (0.2.0-dev.32.3): a "Live settings file" block per config.txt / config.ini (`configs`):
// where the file the game reads is, whether it differs from the package's (the changed keys side by side), and "Use the
// package's default" (engine_config_default) with an undo (engine_config_restore) that puts the player's file back.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import * as api from "../api/commands";
import type { EngineConfigChanged, EngineSettings, Json, LiveConfig, ModKind, ProfileId, SchemaSnapshot, SnapshotEntry } from "../api/commands";
import { KIND_NAME } from "../api/kinds";
import { useActiveProfile, useGameStatus } from "../api/hooks";
import { t, useT } from "../i18n";
import { Badge, Banner, Button, EmptyState, Field, Modal, SchemaForm, Skeleton, TextArea, TextInput, Toggle, errorText, fmtAgo, toast, undoAction } from "../ui";
import { OwnFolderRow, useOwnFolders } from "./OwnFolders";

type Obj = Record<string, Json>;
const isObj = (v: unknown): v is Obj => !!v && typeof v === "object" && !Array.isArray(v);

/** One SchemaForm entry type for a JSON Schema property (`value`: the current value, for untyped properties). */
function entryType(p: Obj, value: Json | undefined): string {
  const ty = typeof p.type === "string" ? p.type : value === undefined || value === null ? "string" : Array.isArray(value) ? "array"
    : typeof value === "boolean" ? "boolean" : typeof value === "number" ? (Number.isInteger(value) ? "integer" : "number") : "string";
  // SchemaForm's enum control emits strings. Numeric SF options must stay numbers for the engine's validator.
  if (Array.isArray(p.enum) && ty !== "integer" && ty !== "number") return "enum";
  if (ty === "boolean") return "bool";
  if (ty === "integer") return "int";
  if (ty === "number") return "float";
  if (ty === "array") {
    const it = isObj(p.items) ? p.items : {};
    return `list<${it.type === "integer" ? "int" : it.type === "number" ? "float" : it.type === "boolean" ? "bool" : "string"}>`;
  }
  return "string";
}

export interface SettingsGroup { title: string | null; schema: SchemaSnapshot; paths: string[][]; controllers: SnapshotEntry[] }

/** EngineSettings' JSON Schema as SchemaForm snapshots, one per `x-kiln-group` (ungrouped first). Nested objects
 *  (Shroudtopia) become sections with dotted paths. */
export function settingsGroups(s: EngineSettings): SettingsGroup[] {
  const groups = new Map<string | null, { entries: SnapshotEntry[]; sections: SchemaSnapshot["sections"]; paths: string[][] }>([[null, { entries: [], sections: [], paths: [] }]]);
  const walk = (schema: Json, prefix: string, inherited: string | null, parent: string[]) => {
    const props = isObj(schema) && isObj(schema.properties) ? schema.properties : {};
    for (const [k, raw] of Object.entries(props)) {
      const p = isObj(raw) ? raw : {};
      const path = prefix ? `${prefix}.${k}` : k;
      const parts = [...parent, k];
      const group = typeof p["x-kiln-group"] === "string" ? (p["x-kiln-group"] as string) : inherited;
      if (!groups.has(group)) groups.set(group, { entries: [], sections: [], paths: [] });
      const g = groups.get(group)!;
      const value = parts.reduce<Json | undefined>((v, key) => isObj(v) && Object.hasOwn(v, key) ? v[key] : undefined, s.values);
      if (p.type === "object" || (!p.type && isObj(p.properties))) {
        g.sections.push({ path, comment: typeof p.title === "string" ? p.title : null, synced: false });
        walk(p, path, group, parts);
        continue;
      }
      const when = p["x-kiln-enabled-when"];
      const words = [typeof p.title === "string" && p.title !== k ? p.title : null, typeof p.description === "string" ? p.description : null].filter(Boolean);
      g.entries.push({
        path, type: entryType(p, value), comment: words.length ? words.join(". ") : null,
        default: p.default !== undefined ? p.default : value !== undefined ? value : null,
        requiresRestart: p["x-kiln-restart"] === true, synced: false,
        min: typeof p.minimum === "number" ? p.minimum : undefined, max: typeof p.maximum === "number" ? p.maximum : undefined,
        options: Array.isArray(p.enum) ? p.enum.map(String) : undefined,
        // ShroudForge's enabledWhen { setting, equals }: the same as [ShowWhen] with one value (a setting of the same mod)
        showWhen: isObj(when) && typeof when.setting === "string" && ["string", "number", "boolean"].includes(typeof when.equals)
          ? { path: when.setting, values: [when.equals as string | number | boolean], greyed: true } : undefined,
      });
      g.paths.push(parts);
    }
  };
  walk(s.schema, "", null, []);
  const controllers = [...groups.values()].flatMap((g) => g.entries);
  return [...groups.entries()].filter(([, g]) => g.entries.length).map(([title, g]) => ({
    title, controllers,
    paths: g.paths,
    schema: { format: 1, source: "kiln", file: s.file ?? s.format, valueFormat: "jsonc", id: s.id, mod: s.id, modVersion: null, kind: s.kind, written: null, kiln: null,
      sections: g.sections, entries: g.entries },
  }));
}

/** The top-level key and its new value for a change at a dotted path (set_setting writes top-level keys). */
export function topLevelChange(values: Json, path: string | string[], value: Json): { key: string; value: Json } {
  const [key, ...rest] = Array.isArray(path) ? path : path.split(".");
  if (!rest.length) return { key, value };
  const root: Obj = isObj(values) && Object.hasOwn(values, key) && isObj(values[key]) ? JSON.parse(JSON.stringify(values[key])) : {};
  let cur = root;
  for (const part of rest.slice(0, -1)) {
    if (!Object.hasOwn(cur, part) || !isObj(cur[part])) Object.defineProperty(cur, part, { value: {}, enumerable: true, writable: true, configurable: true });
    cur = cur[part] as Obj;
  }
  Object.defineProperty(cur, rest[rest.length - 1], { value, enumerable: true, writable: true, configurable: true });
  return { key, value: root };
}

/** SchemaForm uses dotted paths. Literal punctuation in a JSON key needs an exact-key editor instead. */
function LiteralSetting({ entry, parts, value, disabled, onChange }: {
  entry: SnapshotEntry; parts: string[]; value: Json; disabled: boolean; onChange: (value: Json) => void;
}) {
  const string = entry.type === "string" || entry.type === "enum";
  const format = (v: Json) => string && typeof v === "string" ? v : JSON.stringify(v);
  const [text, setText] = useState(format(value));
  const [base, setBase] = useState(format(value));
  if (base !== format(value)) { setBase(format(value)); setText(format(value)); }
  const commit = () => {
    try {
      const next: Json = string ? text : JSON.parse(text);
      if (JSON.stringify(next) !== JSON.stringify(value)) onChange(next);
    } catch { toast.error(t("engineSettings.invalidJson"), t("engineSettings.notSaved")); }
  };
  const label = parts.map((p) => JSON.stringify(p)).join(" / ");
  return <Field label={label} hint={entry.comment ?? undefined}>
    {entry.type === "bool" ? <Toggle checked={value === true} disabled={disabled} onChange={onChange} aria-label={label} />
      : entry.type.startsWith("list<") ? <TextArea value={text} disabled={disabled} onChange={(e) => setText(e.target.value)} onBlur={commit} aria-label={label} />
        : <TextInput value={text} disabled={disabled} onChange={(e) => setText(e.target.value)} onBlur={commit}
            onKeyDown={(e) => { if (e.key === "Enter") commit(); }} aria-label={label} />}
  </Field>;
}

/** "Open <file>": the file in the desktop's app for its type; when no app took it, it is shown in its folder, and the
 *  toast says so (the button promised the file; kiln#164 follow-up, 0.2.0-dev.32.1). */
export function openSettingsFile(path: string, file: string): Promise<void> {
  return api.appOpenFile(path)
    .then((r) => { if (r.shownInFolder) toast.info(t("engineSettings.shownInFolder", { file }), t("engineSettings.noAppHint", { file })); })
    .catch((e) => { toast.error(e); });
}

/** The Open and Show in folder buttons for the settings file the engine reads (sosmic, 0.2.0-dev.31.25; Open opens it
 *  since 0.2.0-dev.32.1, before it was shown in its folder), or a plain line saying it is not there yet. Nothing for
 *  kinds without a settings file. */
export function SettingsFileOpen({ s }: { s: EngineSettings }) {
  const t = useT();
  if (s.format === "none" || !s.file) return null;
  const file = s.format;
  const open = s.openFile;
  if (open) {
    return <div className="k-row" data-settings-file="open">
      <Button size="s" onClick={() => void openSettingsFile(open, file)}>{t("engineSettings.openFile", { file })}</Button>
      <Button size="s" variant="ghost" onClick={() => api.appOpenPath(open).catch((e) => toast.error(e))}>{t("engineSettings.showInFolder")}</Button>
    </div>;
  }
  return <span className="k-hint" data-settings-file="missing">
    {t(s.kind === "shroudforge" ? "engineSettings.notInGame" : "engineSettings.noFileYet", { file })}
  </span>;
}

export const engineSettingsKey = (kind: ModKind, id: string, profileId: ProfileId, gameId: string | null) => ["engine_settings", kind, id, profileId, gameId] as const;

/** Where the live file is, in plain words (the full path is the hover text). */
function whereWords(c: LiveConfig): string {
  return t(c.owner === "kiln" ? "engineSettings.live.whereKiln" : c.owner === "own" ? "engineSettings.live.whereOwn" : "engineSettings.live.whereLibrary");
}

/** The changed keys as two columns: the player's value and the package's ("not set" where a file lacks the key). */
export function ChangedKeys({ c }: { c: LiveConfig }) {
  const t = useT();
  const keys = c.changedKeys ?? [];
  if (!keys.length) return null;
  const val = (v: string | null) => v === null ? <span className="k-live-unset">{t("engineSettings.live.unset")}</span> : <span className="k-mono">{v === "" ? "\u00a0" : v}</span>;
  return (
    <div className="k-live-keys" role="table" aria-label={t("engineSettings.live.keysLabel", { file: c.file })}>
      <div className="k-live-keys-head" role="row">
        <span role="columnheader">{t("engineSettings.live.key")}</span>
        <span role="columnheader">{t("engineSettings.live.yours")}</span>
        <span role="columnheader">{t("engineSettings.live.packageDefault")}</span>
      </div>
      {keys.map((k) => (
        <div key={`${k.section ?? ""}\u0000${k.key}`} className="k-live-key" role="row" data-live-key={k.key}>
          <span role="cell" className="k-live-key-name">{k.section && <span className="k-live-key-section">{k.section}</span>}{k.key}</span>
          <span role="cell" className="k-live-key-yours">{val(k.live)}</span>
          <span role="cell" className="k-live-key-default">{val(k.default)}</span>
        </div>
      ))}
    </div>
  );
}

/** One "Live settings file" block: where the file the game reads is, how it differs from the package's, and the reset.
 *  `blocked`: why the files cannot be changed now (the game runs, the profile is not the game's), or null. `onFailed`:
 *  a reset or undo failed; the files may still have changed (the player's copy kept before a write that failed), so
 *  the window reads them again. */
export function LiveConfigCard({ c, kind, id, profileId, gameId, blocked, onChanged, onFailed }: {
  c: LiveConfig; kind: ModKind; id: string; profileId: ProfileId; gameId: string | null; blocked: string | null;
  onChanged: (r: EngineConfigChanged) => void; onFailed?: () => void;
}) {
  const t = useT();
  const [ask, setAsk] = useState(false);
  const restore = useMutation({
    mutationFn: (kept: string) => api.engineConfigRestore(kind, id, profileId, gameId!, c.file, kept),
    onSuccess: (r) => { onChanged(r); toast.ok(t("engineSettings.live.restored", { file: c.file })); },
    onError: (e) => { onFailed?.(); toast.error(e, t("engineSettings.live.restoreFailed")); },
  });
  const reset = useMutation({
    mutationFn: (own: boolean) => api.engineConfigDefault(kind, id, profileId, gameId!, c.file, own),
    onSuccess: (r) => {
      setAsk(false);
      onChanged(r);
      const kept = r.change.kept;
      if (!r.change.changed) { toast.info(t("engineSettings.live.alreadyDefault", { file: c.file })); return; }
      toast.ok(t("engineSettings.live.usingDefault", { file: c.file }), t("engineSettings.live.usingDefaultHint", { file: c.file }),
        kept ? { actions: [undoAction(() => restore.mutate(kept), t("engineSettings.live.undo"))], ms: 15_000 } : {});
    },
    onError: (e) => { setAsk(false); onFailed?.(); toast.error(e, t("engineSettings.live.resetFailed")); },
  });
  const busy = reset.isPending || restore.isPending;
  const canReset = c.owner !== "library" && !!c.library && c.differs;
  const sf = kind === "shroudforge" || kind === "eml";
  return (
    <section className="k-live" data-live-config={c.file} data-owner={c.owner} aria-label={t("engineSettings.live.title", { file: c.file })}>
      <header className="k-live-head">
        <span className="k-label">{t("engineSettings.live.heading")}</span>
        <span className="k-mono k-live-file">{c.file}</span>
        {c.library ? (c.differs
          ? <Badge tone="warn">{t("engineSettings.live.differs")}</Badge>
          : <Badge tone="ok">{t("engineSettings.live.same")}</Badge>)
          : <Badge tone="idle">{t("engineSettings.live.noDefault")}</Badge>}
      </header>
      {/* plain words only: the path names the mod's folder and Library version (ids), so it is the hover text */}
      <div className="k-live-where" title={c.live}>
        <span className="k-live-where-words">{whereWords(c)}</span>
      </div>
      {c.present ? (
        <div className="k-row k-live-open">
          <Button size="s" onClick={() => void openSettingsFile(c.live, c.file)}>{t("engineSettings.openFile", { file: c.file })}</Button>
          <Button size="s" variant="ghost" onClick={() => api.appOpenPath(c.live).catch((e) => toast.error(e))}>{t("engineSettings.showInFolder")}</Button>
          {c.mtime ? <span className="k-hint">{t("engineSettings.live.changedAgo", { ago: fmtAgo(c.mtime * 1000) })}</span> : null}
        </div>
      ) : <span className="k-hint" data-live-missing="">{t("engineSettings.live.missing", { file: c.file })}</span>}
      {c.owner === "own" && <span className="k-hint">{t("engineSettings.live.ownHint")}</span>}
      {c.differs && c.keyed && <ChangedKeys c={c} />}
      {c.differs && !c.keyed && c.present && <span className="k-hint" data-live-unkeyed="">{t("engineSettings.live.unkeyed", { file: c.file })}</span>}
      {c.owner === "library" && <span className="k-hint" data-live-readonly="">{t("engineSettings.live.libraryHint")}</span>}
      {canReset && (
        <div className="k-row k-live-actions">
          <Button size="s" className="k-btn-gold" loading={reset.isPending} disabled={busy || !!blocked || !gameId}
            title={blocked ?? undefined} onClick={() => c.owner === "own" ? setAsk(true) : reset.mutate(false)}>
            {t("engineSettings.live.useDefault")}
          </Button>
          {blocked && <span className="k-hint">{blocked}</span>}
        </div>
      )}
      {canReset && sf && <span className="k-hint">{t("engineSettings.live.prepAgain")}</span>}
      {c.kept && c.owner !== "library" && (
        <div className="k-row k-live-kept" data-live-kept={c.kept}>
          <span className="k-hint">{t("engineSettings.live.keptCopy", { ago: c.keptAt ? fmtAgo(c.keptAt * 1000) : "-" })}</span>
          <Button size="s" variant="ghost" loading={restore.isPending} disabled={busy || !!blocked || !gameId} title={blocked ?? undefined}
            onClick={() => restore.mutate(c.kept!)}>{t("engineSettings.live.restore")}</Button>
        </div>
      )}
      <Modal open={ask} onClose={() => setAsk(false)} locked={reset.isPending} title={t("engineSettings.live.ownTitle", { file: c.file })} width={560}
        footer={<>
          <Button onClick={() => setAsk(false)} disabled={reset.isPending}>{t("common.cancel")}</Button>
          <Button variant="primary" loading={reset.isPending} onClick={() => reset.mutate(true)}>{t("engineSettings.live.ownConfirm")}</Button>
        </>}>
        <div className="k-stack" style={{ gap: 10 }} data-live-own-confirm="">
          <span className="k-mono" style={{ overflowWrap: "anywhere" }}>{c.live}</span>
          <p>{t("engineSettings.live.ownText", { file: c.file })}</p>
        </div>
      </Modal>
    </section>
  );
}

export function EngineSettingsForm({ kind, id, profileId, gameId }: { kind: ModKind; id: string; profileId: ProfileId; gameId: string | null }) {
  const t = useT();
  const qc = useQueryClient();
  const status = useGameStatus(gameId);
  const active = useActiveProfile(gameId);
  const key = engineSettingsKey(kind, id, profileId, gameId);
  const q = useQuery({ queryKey: key, queryFn: () => api.engineSettingsGet(kind, id, profileId, gameId) });
  // the player's own folder that serves this entry: it can be handed to Kiln here too
  const own = useOwnFolders(q.data?.ownFolder ? profileId : null, gameId).data?.find((f) => f.kind === kind && f.id === id);
  const set = useMutation({
    mutationFn: ({ k, v }: { k: string; v: Json }) => api.engineSettingsSet(kind, id, profileId, gameId, k, v),
    onSuccess: (d) => qc.setQueryData(key, d),
    onError: (e) => toast.error(e, t("engineSettings.notSaved")),
  });
  if (q.isLoading) return <Skeleton lines={4} />;
  if (q.error) return <EmptyState title={t("engineSettings.unreadable")} hint={errorText(q.error)} />;
  const s = q.data!;
  const groups = s.format === "none" ? [] : settingsGroups(s);
  const configs = s.configs ?? [];
  const blocked = gameId && (!status.data || status.data.running) ? t("engineSettings.closeGame")
    : kind === "shroudforge" && (!gameId || active.data?.profileId !== profileId) ? t("engineSettings.activateProfile") : null;
  // the config files belong to the game the profile is loaded in
  const configBlocked = gameId && (!status.data || status.data.running) ? t("engineSettings.closeGame")
    : !gameId || active.data?.profileId !== profileId ? t("engineSettings.live.activate") : null;
  const noneTitle = (kind === "eml" || kind === "xhl") ? t("engineSettings.live.none")
    : s.note ? s.note.charAt(0).toUpperCase() + s.note.slice(1) + "." : t("engineSettings.none");
  return (
    <div className="k-stack" style={{ gap: 14 }} data-engine-settings={`${kind}/${id}`}>
      {blocked && groups.length > 0 && <Banner tone="info" title={blocked} />}
      {s.ownFolder && <span className="k-hint" data-own-folder="">{t("engineSettings.ownFolder")}</span>}
      {s.ownFolder && own && gameId && <OwnFolderRow compact folder={own} profileId={profileId} gameId={gameId} />}
      {s.file && <span className="k-hint k-mono k-ellipsis" title={s.file}>{s.format}: {s.file}</span>}
      <SettingsFileOpen s={s} />
      {!groups.length ? (!configs.length && <EmptyState title={noneTitle} />) : groups.map((g) => (
        <div key={g.title ?? "_"} className="k-stack" style={{ gap: 6 }}>
          {g.title && <span className="k-label" style={{ fontSize: 16 }}>{g.title}</span>}
          {g.paths.some((parts) => parts.some((p) => /[.\[\]]/.test(p))) ? g.schema.entries.map((entry, index) => {
            const parts = g.paths[index];
            const value = parts.reduce<Json | undefined>((v, k) => isObj(v) && Object.hasOwn(v, k) ? v[k] : undefined, s.values) ?? entry.default;
            const change = (value: Json) => { const c = topLevelChange(s.values, parts, value); set.mutate({ k: c.key, v: c.value }); };
            return <LiteralSetting key={JSON.stringify(parts)} entry={entry} parts={parts} value={value} disabled={set.isPending || !!blocked} onChange={change} />;
          }) : <SchemaForm schema={g.schema} conditionEntries={g.controllers} values={s.values} disabled={set.isPending || !!blocked}
            onChange={(path, value) => { const index = g.schema.entries.findIndex((e) => e.path === path); const c = topLevelChange(s.values, g.paths[index], value); set.mutate({ k: c.key, v: c.value }); }} />}
        </div>
      ))}
      {configs.map((c) => <LiveConfigCard key={c.file} c={c} kind={kind} id={id} profileId={profileId} gameId={gameId} blocked={configBlocked}
        onChanged={(r) => qc.setQueryData(key, r.settings)} onFailed={() => void qc.invalidateQueries({ queryKey: key })} />)}
    </div>
  );
}

/** The settings dialog of one profile entry. */
export function EngineSettingsModal({ target, onClose, profileId, gameId }: {
  target: { kind: ModKind; id: string; name: string } | null; onClose: () => void; profileId: ProfileId; gameId: string | null;
}) {
  const t = useT();
  return (
    <Modal open={!!target} onClose={onClose} title={target ? t("engineSettings.titleOf", { name: target.name }) : t("engineSettings.title")} width={640} footer={<Button onClick={onClose}>{t("common.done")}</Button>}>
      {target && (
        <>
          <span className="k-hint">{t("engineSettings.modalHint", { kind: KIND_NAME[target.kind] })}</span>
          <EngineSettingsForm kind={target.kind} id={target.id} profileId={profileId} gameId={gameId} />
        </>
      )}
    </Modal>
  );
}
