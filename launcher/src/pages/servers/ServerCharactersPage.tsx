// /servers/:id/characters. Only a stopped, locally managed server uses files. A live server
// validates profile changes on the tick thread. Never fall back to writing files on disconnect.
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { useParams } from "react-router-dom";
import { callAdmin, useAdminState, useInAdminProvider } from "../../api/admin";
import * as api from "../../api/commands";
import { useT } from "../../i18n";
import { Banner, Button, Card, Field, Modal, Page, Select, Toggle, errorText, toast } from "../../ui";
import { pickPaths } from "../../ui/DropZone";
import { useServer, useServerStatus } from "./serverApi";
import { localCapture, type Draft } from "./characters/capture";
import { ProfileEditor } from "./characters/ProfileEditor";
import {
  getProfile, nextProfile, overview, parts, saveOptions, saveProfile, withDefaults,
  type Character, type Options, type Overview, type Part, type Profile, type Target,
} from "./characters/profiles";
import "./characters/characters.css";

export default function ServerCharactersPage() {
  const { id = "" } = useParams();
  const t = useT();
  const inside = useInAdminProvider();
  const server = useServer(id);
  const status = useServerStatus(id);
  if (inside) return <Live key={id} id={id} />;
  if (server.data?.kind === "remote") return <Notice text={t("servers.characters.connect")} />;
  if (!server.data?.dir || status.data?.state !== "stopped")
    return <Notice text={t("servers.characters.wait")} />;
  return <Characters key={id} target={{ id, live: false }} />;
}

function Notice({ text }: { text: string }) {
  const t = useT();
  return <Page><Card title={t("shell.serverNav.serverCharacters")}><span className="k-hint">{text}</span></Card></Page>;
}

function Live({ id }: { id: string }) {
  const t = useT();
  const admin = useAdminState();
  if (!admin.ready) return <Notice text={t("servers.characters.connect")} />;
  if (!admin.ops.has("server_characters")) return <Notice text={t("servers.characters.update")} />;
  return <Characters target={{ id, live: true }} />;
}

function duplicates(names: string[]) {
  const seen = new Set<string>();
  const result = new Set<string>();
  for (const name of names) {
    if (seen.has(name)) result.add(name);
    seen.add(name);
  }
  return result;
}

type Action = { kind: "delete" | "reset"; row: Character };
function Characters({ target }: { target: Target }) {
  const t = useT();
  const { id, live } = target;
  const query = useQuery({
    queryKey: ["server-characters", id, live], queryFn: () => overview(target),
    retry: false, staleTime: Infinity, gcTime: 0,
  });
  const [profile, setProfile] = useState("fresh");
  const [action, setAction] = useState<Action | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [local, setLocal] = useState(false);
  const [busy, setBusy] = useState(false);
  const [selection, setSelection] = useState<Part[]>([]);
  const [error, setError] = useState("");
  const data = query.data;
  const refresh = () => { setError(""); void query.refetch(); };
  if (query.error) return <Page><Banner tone="warn" title={errorText(query.error)}
    actions={<Button onClick={refresh}>{t("servers.characters.refresh")}</Button>} /></Page>;
  if (!data) return <Notice text={t("servers.characters.loading")} />;
  // Number matching names in stable key order, keeping account and character ids out of the UI.
  const repeated = duplicates(data.characters.map(row => row.name));
  const labels = new Map<string, string>();
  const counts = new Map<string, number>();
  for (const row of data.characters.filter(row => repeated.has(row.name)).sort((a, b) => a.key.localeCompare(b.key))) {
    const n = (counts.get(row.name) ?? 0) + 1;
    counts.set(row.name, n);
    labels.set(row.key, `${row.name} · #${n}`);
  }
  const label = (row: Character) => labels.get(row.key) ?? row.name;
  const perform = async (fn: () => Promise<void>) => {
    setBusy(true);
    setError("");
    try { await fn(); }
    catch (e) { setError(errorText(e)); }
    finally { setBusy(false); }
  };
  const open = (a: Action) => { setSelection([]); setError(""); setAction(a); };
  const close = () => { setDraft(null); setLocal(false); setAction(null); setError(""); };
  const confirm = () => perform(async () => {
    if (!action) return;
    const key = action.row.key;
    if (action.kind === "delete") {
      await callAdmin(id, "server_character_delete", { key });
      toast.ok(t("servers.characters.deleted"));
    } else {
      const result = await callAdmin<{ pending: boolean }>(id, "server_character_reset", { key, parts: selection });
      toast.ok(t(result.pending ? "servers.characters.queued" : "servers.characters.didReset"));
    }
    close();
    refresh();
  });
  const edit = () => perform(async () => {
    const source = await getProfile(target, profile);
    setDraft({ profile: profile === "fresh" ? nextProfile(data.names) : { ...source, revision: source.revision + 1 } });
  });
  const capture = (row: Character) => perform(async () => {
    const starter = nextProfile(data.names);
    const captured = await callAdmin<Profile>(id, "character_profile_capture", { key: row.key, name: starter.name });
    setDraft({ profile: { ...starter, parts: captured.parts }, from: label(row) });
  });
  const upload = async (p: Profile) => {
    setBusy(true);
    try {
      await saveProfile(target, p);
      setProfile(p.name);
      toast.ok(t("servers.characters.saved", { profile: p.name }));
      close();
      refresh();
    } finally { setBusy(false); }
  };
  return <Page>
    <Settings data={data} target={target} disabled={busy} onSaved={refresh} />
    {error && !action && !local && <Banner tone="warn" title={error} />}
    <Card title={t("servers.characters.profiles")} sub={t("servers.characters.profileHelp")}>
      <div className="kc-flex">
        <Select aria-label={t("servers.characters.profiles")} options={data.names} value={profile} onChange={setProfile} />
        <Button disabled={busy} onClick={edit}>{t(profile === "fresh" ? "servers.characters.create" : "servers.characters.edit")}</Button>
        <Button disabled={busy} onClick={() => { setLocal(true); setError(""); }}>{t("servers.characters.captureLocal")}</Button>
      </div>
    </Card>
    <Card title={t("servers.characters.roster")} sub={t("servers.characters.lastSaved")}
      actions={<Button disabled={busy} loading={query.isFetching} onClick={refresh}>{t("servers.characters.refresh")}</Button>}>
      {!live ? <p className="k-hint">{t("servers.characters.stopped")}</p>
        : !data.enabled ? <p className="k-hint">{t("servers.characters.inactive")}</p>
        : !data.characters.length ? <p className="k-hint">{t("servers.characters.noCharacters")}</p>
        : data.characters.map(row => <div key={row.key} className="kc-character" data-menu-row="" role="group" aria-label={label(row)}>
          <div><strong>{label(row)}</strong> <span className="k-muted">{row.level == null ? "—" : t("servers.characters.levelN", { level: row.level })}</span>
            <div className="k-hint">{row.profile} · {t("servers.characters.lastSeen", { time: new Date(row.lastSeen).toLocaleString() })}</div>
            {row.pending && <span className="k-hint">{t("servers.characters.queued")}</span>}
          </div>
          <div className="k-row">
            <Button data-menu-action="" disabled={busy} onClick={() => capture(row)}>{t("servers.characters.capture")}</Button>
            <Button data-menu-action="" title={row.pending ? t("servers.characters.queued") : undefined} disabled={busy || row.pending} onClick={() => open({ kind: "reset", row })}>{t("servers.characters.reset")}</Button>
            <Button variant="danger" data-menu-action="" disabled={busy} onClick={() => open({ kind: "delete", row })}>{t("servers.characters.delete")}</Button>
          </div>
        </div>)}
    </Card>
    {draft && <ProfileEditor target={target} levelCap={data.levelCap} skillPointsPerLevel={data.skillPointsPerLevel} draft={draft} mods={data.mods} busy={busy} onClose={close} onSave={upload} />}
    {local && <CaptureLocal live={live} busy={busy} error={error} onClose={close} onCapture={(path, resolve) => perform(async () => {
      const captured = await localCapture(path, nextProfile(data.names), target, resolve);
      setLocal(false);
      setDraft(captured);
    })} />}
    {action && <Modal open locked={busy} onClose={close} title={t(`servers.characters.${action.kind}Title`, { name: label(action.row) })}
      footer={<>
        <Button disabled={busy} onClick={close}>{t("servers.characters.cancel")}</Button>
        <Button variant="danger-fill" disabled={action.kind === "reset" && !selection.length} loading={busy} onClick={confirm}>
          {t(`servers.characters.${action.kind}Confirm`)}
        </Button>
      </>}>
      <div className="kc-stack">
        <p>{t(`servers.characters.${action.kind}Help`)}</p>
        {action.kind === "reset" && <>
          <Toggle label={t("servers.characters.all")} checked={selection.length === parts.length} onChange={on => setSelection(on ? [...parts] : [])} />
          <div className="kc-fields">{parts.map(part => <Toggle key={part} checked={selection.includes(part)} label={t(`servers.characters.${part}`)}
            onChange={on => setSelection(on ? [...selection, part] : selection.filter(p => p !== part))} />)}</div>
        </>}
        {error && <Banner tone="warn" title={error} />}
      </div>
    </Modal>}
  </Page>;
}

function Settings({ data, target, disabled, onSaved }: {
  data: Overview; target: Target; disabled: boolean; onSaved: () => void;
}) {
  const t = useT();
  const [draft, setDraft] = useState<Options | null>(null);
  const [baseline, setBaseline] = useState<Options | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const original = withDefaults(data.options);
  const value = draft ?? original;
  const change = (patch: Partial<Options>) => {
    setDraft({ ...value, ...patch });
    setBaseline(baseline ?? data.options);
    setError("");
  };
  const apply = async () => {
    setBusy(true);
    try {
      await saveOptions(target, value, baseline ?? data.options);
      setDraft(null);
      setBaseline(null);
      toast.ok(t("servers.characters.applied"));
      onSaved();
    } catch (e) { setError(errorText(e)); }
    finally { setBusy(false); }
  };
  const invalid = !data.names.includes(value.profile.default);
  const missing = [...new Set([...Object.values(value.profile.roles ?? {}), ...Object.values(value.profile.players ?? {})]
    .filter(name => !data.names.includes(name)))];
  return <Card title={t("shell.serverNav.serverCharacters")} sub={t("servers.characters.intro")}>
    <div className="kc-stack">
      {data.reason && <Banner tone="warn" title={data.reason} />}
      <Toggle disabled={busy} label={t("servers.characters.enabled")} checked={value.enabled}
        hint={t("servers.characters.fresh")} onChange={enabled => change({ enabled })} />
      <div className="kc-fields">
        <Field label={t("servers.characters.default")} htmlFor="kc-default">
          <Select id="kc-default" disabled={busy} value={value.profile.default} options={invalid ? [value.profile.default, ...data.names] : data.names}
            onChange={v => change({ profile: { ...value.profile, default: v } })} />
        </Field>
        <Field label={t("servers.characters.mode")} htmlFor="kc-mode">
          <Select id="kc-mode" disabled={busy} value={value.mode} onChange={v => change({ mode: v as Options["mode"] })}
            options={["persist", "everyJoin"].map(mode => ({ value: mode, label: t(`servers.characters.${mode}`) }))} />
        </Field>
        <Field label={t("servers.characters.key")} htmlFor="kc-key">
          <Select id="kc-key" disabled={busy} value={value.key} onChange={v => change({ key: v as Options["key"] })}
            options={["character", "account"].map(key => ({ value: key, label: t(`servers.characters.${key}`) }))} />
        </Field>
      </div>
      {!!missing.length && <Banner tone="warn" title={t("servers.characters.missingOverrides", { names: missing.join(", ") })} />}
      {invalid && <Banner tone="warn" title={t("servers.characters.invalidDefault")} />}
      {value.mode === "everyJoin" && <Banner tone="warn" title={t("servers.characters.recreate")} />}
      {value.key !== original.key && <Banner tone="warn" title={t("servers.characters.keyWarning")} />}
      {error && <Banner tone="warn" title={error} />}
      <div className="kc-flex">
        <span className="k-hint">{t("servers.characters.note")}</span>
        {draft && <Button disabled={busy} onClick={() => { setDraft(null); setBaseline(null); setError(""); }}>{t("servers.characters.discard")}</Button>}
        <Button variant="primary" disabled={disabled || !draft || invalid || ((target.live || value.enabled) && !!missing.length)} loading={busy} onClick={apply}>{t("servers.characters.save")}</Button>
      </div>
    </div>
  </Card>;
}

function CaptureLocal({ live, busy, error, onClose, onCapture }: {
  live: boolean; busy: boolean; error: string; onClose: () => void; onCapture: (path: string, resolve: boolean) => void;
}) {
  const t = useT();
  const files = useQuery({ queryKey: ["server-profile-local-saves"], queryFn: api.editorListSaves, gcTime: 0, retry: false });
  const [path, setPath] = useState("");
  const [resolve, setResolve] = useState(false);
  const [browseError, setBrowseError] = useState("");
  const browse = async () => {
    try {
      const paths = await pickPaths({ filters: [{ name: t("servers.characters.file"), extensions: ["ksd"] }], multiple: false, kind: "editorSave" });
      if (paths?.[0]) setPath(paths[0]);
    } catch (e) { setBrowseError(errorText(e)); }
  };
  const saves = files.data ?? [];
  const repeated = duplicates(saves.map(f => f.file));
  const options = saves.map((f, i) => ({ value: f.path, label: repeated.has(f.file)
    ? `${f.file} · ${new Date(f.modified).toLocaleString()} · #${i + 1}` : f.file }));
  if (path && !options.some(o => o.value === path)) options.push({ value: path, label: path.split(/[\\/]/).pop() ?? path });
  return <Modal open locked={busy} title={t("servers.characters.captureLocal")} onClose={onClose} footer={<>
    <Button disabled={busy} onClick={onClose}>{t("servers.characters.cancel")}</Button>
    <Button variant="primary" loading={busy} disabled={!path} onClick={() => onCapture(path, resolve)}>{t("servers.characters.preview")}</Button>
  </>}>
    <div className="kc-stack">
      <p>{t("servers.characters.private")}</p>
      <div className="kc-flex">
        <Select aria-label={t("servers.characters.file")} disabled={busy} value={path} onChange={setPath}
          options={[{ value: "", label: t("servers.characters.choose") }, ...options]} />
        <Button disabled={busy} onClick={browse}>{t("editor.page.openFile")}</Button>
      </div>
      {files.error && <Banner tone="warn" title={errorText(files.error)} />}
      {live && <Toggle checked={resolve} onChange={setResolve} label={t("servers.characters.resolve")} hint={t("servers.characters.resolveHint")} />}
      {(error || browseError) && <Banner tone="warn" title={error || browseError} />}
    </div>
  </Modal>;
}
