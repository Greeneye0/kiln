// The cards of a control-port server's page (0.2.0-dev.33.2, ControlServer.tsx): Mods (each with its origin: the host's
// mods folder, the server's own, or the host's modpack, Kilnwarden or Kiln, which the launcher does not change, and why
// not; add from the Library or a file, switch off or on, remove, put a removed one back; they load at the next start),
// Backups (create, import, restore, download, delete for the owner), Settings (enshrouded_server.json; the keys the
// host's environment sets are locked), and Access for the owner (logins with their roles, passwords made on this PC
// and never sent, tokens for scripts shown once, the audit log). Roles are picked, never typed.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Copy, Lock, MoreHorizontal, RefreshCw } from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import type { LibraryEntry, LibraryRef } from "../../api/commands";
import { useLibrary } from "../../api/hooks";
import { Badge, Banner, Button, Card, ConfirmDanger, EmptyState, Field, IconButton, Menu, Modal, Segmented, Slider, Skeleton, TextInput, Toggle, fmtAgo, fmtBytes, pickPaths, runTask, toast } from "../../ui";
import { saveDialog } from "../../ui/dialogFolder";
import { t as tr, useT } from "../../i18n";
import { toKilnError } from "../../api/commands";
import { copyText } from "./ServerFolder";
import { backupReason, presetLabel } from "./settingsWords";
import { LeftOutBanner } from "./ServerModsDrop";
import type { LeftOutPart } from "./serverAddMods";
import { SERVER_KINDS } from "./serverModsModel";
import {
  MIN_PASSWORD, PRESETS, ROLES, auditArgsText, auditNewestFirst, can, ck, controlCall, controlProblem, controlDownload, controlModsAddLibrary, controlSetPassword, controlTask, controlUploadOp, controlUserAdd,
  fullRetrying, generatePassword, hostBackups, hostList, hostMods, hostRemoved, isFull, isLocked, modOrder, removedAt, removedLabel, settingsChanges, taskSaid, tokenNameOk, userNameOk, whenFull, whyKey,
  type ControlRole, type HostAudit, type HostBackup, type HostMod, type HostSettings, type HostStatus, type HostTask, type HostToken, type HostUser,
} from "./controlApi";

/** A command's failure with the plain words first (no answer, the port's wait, busy, a clash, signed out), then the
 *  backend's own sentence; anything else as it came. For toast.error. */
export function controlFailure(e: unknown): unknown {
  const k = toKilnError(e);
  const p = controlProblem(k);
  return p ? { ...k, message: `${tr(p.key, p.vars)} (${k.message})` } : k;
}

/** A read waiting for room on a full server (503 `full`; it asks again by itself, controlApi's whenFull): the plain
 *  words, never an error. The page's status read shows this banner, once per page. */
export function FullNote({ q }: { q: { isFetching: boolean; failureReason: unknown } }) {
  const t = useT();
  return fullRetrying(q) ? <div data-testid="control-full-retrying"><Banner tone="warn">{t("servers.control.problem.fullRetrying")}</Banner></div> : null;
}

/** The same words as a quiet line inside one card, so a page whose cards all wait for room shows one warning (the
 *  status read's FullNote), not one per card. */
function CardFullNote({ q }: { q: { isFetching: boolean; failureReason: unknown } }) {
  const t = useT();
  return fullRetrying(q) ? <p className="k-muted" role="status" data-testid="control-card-full-retrying">{t("servers.control.problem.fullRetrying")}</p> : null;
}

/** A card's first read: its skeleton, or the plain words while a full server is asked again. */
function Loading({ q, lines = 3 }: { q: { isFetching: boolean; failureReason: unknown }; lines?: number }) {
  return fullRetrying(q) ? <CardFullNote q={q} /> : <Skeleton lines={lines} />;
}

/** runTask with the failure said in plain words (controlFailure). */
export async function controlRunTask<R>(start: () => Promise<string>, opts: { done?: string; failed: string; onRefused?: (task: HostTask) => void }): Promise<R> {
  try {
    return await runTask<R>(start, { done: opts.done, quiet: true });
  } catch (e) {
    const error = toKilnError(e);
    const task = (error.detail as { task?: HostTask } | null)?.task;
    if (opts.onRefused && task?.state === "failed" && controlTaskLeftOut([task]).length) opts.onRefused(task);
    else if (error.code !== "canceled") toast.error(controlFailure(e), opts.failed);
    throw e;
  }
}

/** Runs a host op as a task the page follows; a task the host ended `held` (an update of an unverified game build) is
 *  said as a warning, not as done. */
export async function hostTask(id: string, op: string, args: Record<string, unknown>, title: string, done: string, failed: string): Promise<HostTask | null> {
  try {
    const r = await controlRunTask<HostTask>(() => controlTask(id, op, args, title), { failed });
    if (r?.state === "held") toast.info(title, taskSaid(r) ?? undefined);
    else toast.ok(done, taskSaid(r) ?? undefined);
    return r;
  } catch {
    return null;
  }
}

const ORIGIN_TONE: Record<HostMod["origin"], "ok" | "info" | "idle" | "warn"> = { folder: "ok", server: "info", modpack: "idle", kilnwarden: "idle", kiln: "idle" };

/** The newest copy of a Library entry a server can take (a server kind, not client-only), as a ref. */
function serverRef(e: LibraryEntry): LibraryRef | null {
  if (!SERVER_KINDS.includes(e.kind)) return null;
  const v = [...e.versions].filter((x) => x.side !== "client").sort((a, b) => (a.imported < b.imported ? 1 : -1))[0];
  return v ? { kind: e.kind, id: e.id, version: v.version, hash: v.hash } : null;
}

/** Extracts any parts left out by a control-port `host.mods_add` task result (refused items or Docker leftOut lines). */
export function controlTaskLeftOut(tasks: (HostTask | null | undefined)[]): LeftOutPart[] {
  const out: LeftOutPart[] = [];
  for (const task of tasks) {
    const res = (task?.state === "failed" ? task.error?.detail : task?.result) as { refused?: { name?: string; why?: string | null }[]; leftOut?: string[] } | undefined;
    if (!res || typeof res !== "object") continue;
    for (const r of Array.isArray(res.refused) ? res.refused : []) {
      if (!r || typeof r.name !== "string" || (r.why != null && typeof r.why !== "string")) continue;
      const name = r.name || "mod";
      out.push({ key: `ref:${name}:${out.length}`, name, reason: r.why ?? null, source: "refused" });
    }
    for (const line of Array.isArray(res.leftOut) ? res.leftOut : []) {
      if (typeof line !== "string") continue;
      const sep = line.indexOf(": ");
      const name = sep > 0 ? line.slice(0, sep) : line;
      const reason = sep > 0 ? line.slice(sep + 2) : null;
      out.push({ key: `lo:${line}:${out.length}`, name, reason, source: "refused" });
    }
  }
  return out;
}

/** "Add from the Library": the Library's server-side mods as cards to pick (several at once). */
function LibraryPick({ have, onAdd, onCancel }: { have: Set<string>; onAdd: (refs: LibraryRef[]) => void; onCancel: () => void }) {
  const t = useT();
  const lib = useLibrary();
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const rows = useMemo(() => (lib.data ?? []).map((e) => ({ e, ref: serverRef(e) })).filter((r): r is { e: LibraryEntry; ref: LibraryRef } => !!r.ref), [lib.data]);
  const flip = (k: string) => setPicked((p) => { const n = new Set(p); if (n.has(k)) n.delete(k); else n.add(k); return n; });
  return (
    <Modal open onClose={onCancel} width={640} title={t("servers.control.mods.libraryTitle")}
      footer={<><Button variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
        <Button variant="primary" disabled={!picked.size} data-testid="control-library-add"
          onClick={() => onAdd(rows.filter((r) => picked.has(`${r.e.kind}/${r.e.id}`)).map((r) => r.ref))}>{t("servers.control.mods.addPicked", { count: picked.size })}</Button></>}>
      {lib.isLoading ? <Skeleton lines={4} /> : !rows.length ? <EmptyState title={t("servers.control.mods.libraryEmpty")} /> : (
        <div className="k-version-cards" role="group" aria-label={t("servers.control.mods.libraryTitle")} data-testid="control-library">
          {rows.map(({ e, ref }) => {
            const k = `${e.kind}/${e.id}`;
            const on = picked.has(k);
            return (
              <button key={k} type="button" role="checkbox" aria-checked={on} className={"k-version-card" + (on ? " on" : "")} onClick={() => flip(k)} data-testid={`control-library-${e.id}`}>
                <span className="k-row" style={{ gap: 8, width: "100%" }}><strong>{e.name}</strong><span className="k-spacer" /><span className="k-mono k-muted">{ref.version}</span></span>
                <span className="k-hint">{have.has(e.id) ? t("servers.control.mods.replaces") : t(`servers.control.mods.kind`, { kind: e.kind })}</span>
              </button>
            );
          })}
        </div>
      )}
    </Modal>
  );
}

export function ModsCard({ id, name, status, onRestart }: { id: string; name: string; status: HostStatus; onRestart: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const may = can(status.control.role);
  // read again when the launcher comes back to the front: the host may have changed the server's mods folder by hand
  // (the image syncs it when the list is read)
  const mods = useQuery({ queryKey: ck.mods(id), queryFn: () => hostMods(id), ...whenFull, refetchOnWindowFocus: true });
  const removed = useQuery({ queryKey: ck.removed(id), queryFn: () => hostRemoved(id), ...whenFull, enabled: may.operate });
  const [busy, setBusy] = useState<string | null>(null);
  const [removing, setRemoving] = useState<HostMod | null>(null);
  const [library, setLibrary] = useState(false);
  const [putBack, setPutBack] = useState(false);
  const [leftOut, setLeftOut] = useState<LeftOutPart[]>([]);
  useEffect(() => { setLeftOut([]); }, [id]);
  const changed = (title: string) => {
    qc.invalidateQueries({ queryKey: ck.mods(id) });
    qc.invalidateQueries({ queryKey: ck.removed(id) });
    // Kiln mods load at the next start: offer the restart (with its countdown) while the game runs
    toast.ok(title, t("servers.control.mods.nextStart"), status.game.up && may.operate ? { ms: 20_000, actions: [{ label: t("servers.control.panel.restart"), onClick: onRestart }] } : {});
  };
  const op = async (key: string, opName: string, args: Record<string, unknown>, done: string) => {
    setBusy(key);
    try { await controlCall(id, opName, args); changed(done); } catch (e) { toast.error(controlFailure(e), t("servers.control.mods.failed")); } finally { setBusy(null); }
  };
  const addFile = async () => {
    const paths = await pickPaths({ multiple: true, kind: "addMods", title: t("servers.control.mods.addFile"), filters: [{ name: "Mods", extensions: ["kiln", "zip", "dll"] }] });
    const completed: HostTask[] = [];
    for (const p of paths ?? []) {
      const r = await controlRunTask<HostTask>(() => controlUploadOp(id, p, "host.mods_add", {}, t("servers.control.mods.sending", { file: p.split(/[\\/]/).pop() ?? p })),
        { failed: t("servers.control.mods.failed"), onRefused: (task) => completed.push(task) }).catch(() => null);
      if (r) {
        completed.push(r);
        changed(t("servers.control.mods.added", { name: p.split(/[\\/]/).pop() ?? p }));
      }
    }
    if (paths?.length) setLeftOut(controlTaskLeftOut(completed));
  };
  const addLibrary = async (refs: LibraryRef[]) => {
    setLibrary(false);
    const r = await controlRunTask<HostTask[]>(() => controlModsAddLibrary(id, refs),
      { failed: t("servers.control.mods.failed"), onRefused: (task) => setLeftOut(controlTaskLeftOut([task])) }).catch(() => null);
    if (r) {
      setLeftOut(controlTaskLeftOut(r));
      changed(t("servers.control.mods.addedMany", { count: refs.length }));
    }
  };
  const list = modOrder(mods.data ?? []);
  const have = new Set(list.map((m) => m.id));
  return (
    <Card title={t("servers.control.mods.title")} data-testid="control-mods" sub={mods.data ? t("servers.control.mods.sub", { count: list.length }) : undefined}
      actions={<div className="k-row" style={{ gap: 8 }}>
        <IconButton size="s" label={t("common.refresh")} icon={<RefreshCw />} disabled={mods.isFetching} data-testid="control-mods-refresh"
          onClick={() => { void mods.refetch(); if (may.operate) void removed.refetch(); }} />
        {may.operate && <>
          <Button onClick={() => setLibrary(true)} data-testid="control-mods-library">{t("servers.control.mods.fromLibrary")}</Button>
          <Button onClick={() => void addFile()} data-testid="control-mods-file">{t("servers.control.mods.addFile")}</Button>
          {!!removed.data?.length && <Button variant="ghost" onClick={() => setPutBack(true)} data-testid="control-mods-putback">{t("servers.control.mods.putBack", { count: removed.data.length })}</Button>}
        </>}
      </div>}>
      <LeftOutBanner title={t("servers.control.mods.leftOutTitle", { count: leftOut.length })} parts={leftOut} testid="control-left-out" onDismiss={() => setLeftOut([])} />
      {mods.isLoading ? <Loading q={mods} /> : mods.error ? <Banner tone="err" title={t("servers.control.mods.readFailed")}>{(mods.error as { message?: string }).message}</Banner> : !list.length ? (
        <EmptyState title={t("servers.control.mods.none")} />
      ) : (
        <ul className="k-control-list">
          {list.map((m) => {
            const why = whyKey(m.why, m.origin);
            const change = m.changeable && may.operate;
            return (
              <li key={m.unit} data-testid={`control-mod-${m.id}`} data-origin={m.origin}>
                <span className="k-stack" style={{ gap: 2 }}>
                  <span><strong>{m.name}</strong> <span className="k-mono k-muted">{m.version ?? ""}</span>{" "}
                    <Badge tone={ORIGIN_TONE[m.origin]} title={t(`servers.control.mods.originHint.${m.origin}`)}>{t(`servers.control.mods.origin.${m.origin}`)}</Badge>
                    {!m.enabled && <> <Badge tone="warn">{t("servers.control.mods.off")}</Badge></>}</span>
                  {!m.changeable && <span className="k-hint" data-testid="control-mod-why"><Lock size={12} /> {why ? t(why) : m.why}</span>}
                </span>
                <span className="k-spacer" />
                {change && <Toggle checked={m.enabled} label={t("servers.control.mods.on")} disabled={busy === m.unit}
                  onChange={(v) => void op(m.unit, "host.mods_set_enabled", { unit: m.unit, on: v }, v ? t("servers.control.mods.switchedOn", { name: m.name }) : t("servers.control.mods.switchedOff", { name: m.name }))} />}
                {change && <Button size="s" variant="ghost" data-menu-action="" data-menu-danger="" onClick={() => setRemoving(m)} disabled={!!busy} data-testid={`control-mod-remove-${m.id}`}>{t("common.remove")}</Button>}
              </li>
            );
          })}
        </ul>
      )}
      <p className="k-hint">{status.kind === "docker" ? t("servers.control.mods.dockerNote") : t("servers.control.mods.kilnctlNote")}</p>
      {library && <LibraryPick have={have} onCancel={() => setLibrary(false)} onAdd={(r) => void addLibrary(r)} />}
      {putBack && (
        <Modal open onClose={() => setPutBack(false)} title={t("servers.control.mods.putBackTitle")} footer={<Button variant="ghost" onClick={() => setPutBack(false)}>{t("common.close")}</Button>}>
          <ul className="k-control-list" data-testid="control-removed">
            {(removed.data ?? []).map((r) => (
              <li key={`${r.name}-${r.at ?? ""}`}>
                <span><strong>{removedLabel(r)}</strong> {r.at && <span className="k-hint">{t("servers.control.mods.removedAt", { when: fmtAgo(removedAt(r)) })}</span>}</span>
                <span className="k-spacer" />
                <Button size="s" onClick={() => { setPutBack(false); void op(`put:${r.name}`, "host.mods_put_back", { name: r.name }, t("servers.control.mods.putBackDone", { name: removedLabel(r) })); }}
                  data-testid={`control-putback-${r.name}`}>{t("servers.control.mods.putBackOne")}</Button>
              </li>
            ))}
          </ul>
        </Modal>
      )}
      <ConfirmDanger open={!!removing} onClose={() => setRemoving(null)} title={t("servers.control.mods.removeTitle", { name: removing?.name ?? "", server: name })}
        message={t("servers.control.mods.removeText")} word={removing?.id ?? ""} action={t("common.remove")} relaxable
        onConfirm={async () => { const m = removing!; setRemoving(null); await op(m.unit, "host.mods_remove", { unit: m.unit }, t("servers.control.mods.removed", { name: m.name })); }} />
    </Card>
  );
}

export function BackupsCard({ id, name, status }: { id: string; name: string; status: HostStatus }) {
  const t = useT();
  const qc = useQueryClient();
  const may = can(status.control.role);
  const q = useQuery({ queryKey: ck.backups(id), queryFn: () => hostBackups(id), ...whenFull });
  const [busy, setBusy] = useState<string | null>(null);
  const [restore, setRestore] = useState<HostBackup | null>(null);
  const [drop, setDrop] = useState<HostBackup | null>(null);
  const again = () => { qc.invalidateQueries({ queryKey: ck.backups(id) }); qc.invalidateQueries({ queryKey: ck.status(id) }); };
  const create = async () => {
    setBusy("create");
    await hostTask(id, "host.backup_create", { reason: "launcher" }, t("servers.control.backups.creating", { name }), t("servers.control.backups.created"), t("servers.control.backups.failed"));
    setBusy(null); again();
  };
  const importOne = async () => {
    const paths = await pickPaths({ kind: "file", title: t("servers.control.backups.import"), filters: [{ name: "Backups", extensions: ["zst", "tar", "gz", "zip"] }] });
    const p = paths?.[0];
    if (!p) return;
    setBusy("import");
    await controlRunTask(() => controlUploadOp(id, p, "host.backup_import", {}, t("servers.control.backups.importing")), { done: t("servers.control.backups.imported"), failed: t("servers.control.backups.failed") }).catch(() => null);
    setBusy(null); again();
  };
  const download = async (b: HostBackup) => {
    const dest = await saveDialog({ kind: "file", fileName: b.name, title: t("servers.control.backups.download") });
    if (!dest) return;
    await controlRunTask(() => controlDownload(id, "backups", b.name, dest), { done: t("servers.control.backups.downloaded", { name: b.name }), failed: t("servers.control.backups.failed") }).catch(() => null);
  };
  const list = [...(q.data ?? [])].sort((a, b) => (a.at < b.at ? 1 : -1));
  return (
    <Card title={t("servers.control.backups.title")} data-testid="control-backups" sub={q.data ? t("servers.control.backups.sub", { count: list.length }) : undefined}
      actions={may.operate ? <div className="k-row" style={{ gap: 8 }}>
        <Button onClick={() => void importOne()} loading={busy === "import"} disabled={!!busy} data-testid="control-backup-import">{t("servers.control.backups.import")}</Button>
        <Button variant="primary" onClick={() => void create()} loading={busy === "create"} disabled={!!busy} data-testid="control-backup-create">{t("servers.control.backups.create")}</Button>
      </div> : undefined}>
      {q.isLoading ? <Loading q={q} /> : q.error ? (
        <div data-testid="control-backups-failed"><Banner tone="err" title={t("servers.control.backups.readFailed")}>{(q.error as { message?: string }).message}</Banner></div>
      ) : !list.length ? <EmptyState title={t("servers.control.backups.none")} /> : (
        <ul className="k-control-list">
          {list.map((b) => (
            <li key={b.name} data-testid={`control-backup-${b.name}`}>
              <span className="k-stack" style={{ gap: 2 }}>
                <span><strong>{fmtAgo(b.at)}</strong> {b.reason && <Badge tone="idle">{backupReason(b.reason)}</Badge>} <span className="k-hint">{fmtBytes(b.bytes)}</span></span>
                <span className="k-hint k-mono">{[b.name, b.kiln && `Kiln ${b.kiln}`, b.gameBuild && `build ${b.gameBuild}`].filter(Boolean).join(" · ")}</span>
              </span>
              <span className="k-spacer" />
              {may.operate && <Menu label={t("servers.control.backups.more", { name: b.name })} icon={<MoreHorizontal />} size="s" items={[
                { label: t("servers.control.backups.restore"), onSelect: () => setRestore(b) },
                { label: t("servers.control.backups.download"), onSelect: () => void download(b) },
                ...(may.own ? [{ label: t("common.delete"), danger: true, sep: true, onSelect: () => setDrop(b) }] : []),
              ]} />}
            </li>
          ))}
        </ul>
      )}
      <ConfirmDanger open={!!restore} onClose={() => setRestore(null)} title={t("servers.control.backups.restoreTitle", { name })}
        message={t(status.game.up ? "servers.control.backups.restoreTextUp" : "servers.control.backups.restoreText", { when: restore ? fmtAgo(restore.at) : "" })}
        word={name} action={t("servers.control.backups.restore")}
        onConfirm={async () => {
          const b = restore!;
          setRestore(null);
          await hostTask(id, "host.backup_restore", { name: b.name }, t("servers.control.backups.restoring", { name }), t("servers.control.backups.restored"), t("servers.control.backups.failed"));
          again();
        }} />
      <ConfirmDanger open={!!drop} onClose={() => setDrop(null)} title={t("servers.control.backups.deleteTitle")} message={drop?.name} word={drop?.name ?? ""} action={t("common.delete")} relaxable
        onConfirm={async () => { const b = drop!; setDrop(null); try { await controlCall(id, "host.backup_delete", { name: b.name }); again(); } catch (e) { toast.error(controlFailure(e), t("servers.control.backups.failed")); } }} />
    </Card>
  );
}

export function SettingsCard({ id, status }: { id: string; status: HostStatus }) {
  const t = useT();
  const qc = useQueryClient();
  const may = can(status.control.role);
  const q = useQuery({ queryKey: ck.settings(id), queryFn: () => controlCall<HostSettings>(id, "host.settings_get"), ...whenFull });
  const [edit, setEdit] = useState<Record<string, unknown>>({});
  const [busy, setBusy] = useState(false);
  useEffect(() => { if (q.data) setEdit({ ...q.data.settings }); }, [q.data]);
  if (!q.data) return <Card title={t("servers.control.settings.title")}>{q.error ? <p className="k-hint">{(q.error as { message?: string }).message}</p> : <Loading q={q} />}</Card>;
  const { settings, locked } = q.data;
  const changes = settingsChanges(settings, edit, locked);
  const off = (k: string) => !may.operate || isLocked(locked, k) || busy;
  const lock = (k: string) => isLocked(locked, k) ? <span className="k-hint" data-testid={`control-locked-${k}`}><Lock size={12} /> {t("servers.control.settings.locked")}</span> : null;
  const save = async () => {
    setBusy(true);
    try {
      for (const c of changes) await controlCall(id, "host.settings_set", c);
      toast.ok(t("servers.control.settings.saved"), t("servers.control.settings.nextStart"));
    } catch (e) { toast.error(controlFailure(e), t("servers.control.settings.failed")); } finally {
      setBusy(false);
      // also after a failure: the settings sent before it are the server's now, and the form compares against them
      qc.invalidateQueries({ queryKey: ck.settings(id) });
    }
  };
  const set = (k: string, v: unknown) => setEdit((e) => ({ ...e, [k]: v }));
  return (
    <Card title={t("servers.control.settings.title")} data-testid="control-settings" sub={q.data.mode ? t("servers.control.settings.mode", { mode: q.data.mode }) : undefined}
      actions={may.operate ? <Button variant="primary" onClick={() => void save()} disabled={!changes.length} loading={busy} data-testid="control-settings-save">{t("common.save")}</Button> : undefined}>
      <div className="k-stack">
        <Field label={t("servers.settings.name")}>
          <TextInput value={String(edit.name ?? "")} onChange={(e) => set("name", e.target.value)} disabled={off("name")} data-testid="control-setting-name" />
        </Field>
        {lock("name")}
        <Field label={t("servers.settings.playerSlots")}>
          <Slider value={Number(edit.slotCount ?? 16)} min={1} max={16} integer onCommit={(v) => set("slotCount", v)} disabled={off("slotCount")} aria-label={t("servers.settings.playerSlots")} />
        </Field>
        {lock("slotCount")}
        <Field label={t("servers.settings.preset")}>
          {off("gameSettingsPreset") ? <span>{presetLabel(String(edit.gameSettingsPreset ?? "Default"))}</span> : (
            <Segmented<string> aria-label={t("servers.settings.preset")} value={String(edit.gameSettingsPreset ?? "Default")} onChange={(v) => set("gameSettingsPreset", v)}
              options={PRESETS.map((p) => ({ id: p, label: presetLabel(p) }))} />
          )}
        </Field>
        {lock("gameSettingsPreset")}
        <Toggle checked={!!edit.enableVoiceChat} onChange={(v) => set("enableVoiceChat", v)} disabled={off("enableVoiceChat")} label={t("servers.control.settings.voice")} />
        {lock("enableVoiceChat")}
        <Toggle checked={!!edit.enableTextChat} onChange={(v) => set("enableTextChat", v)} disabled={off("enableTextChat")} label={t("servers.control.settings.text")} />
        {lock("enableTextChat")}
        <p className="k-hint">{t("servers.control.settings.hint")}</p>
      </div>
    </Card>
  );
}

/** A role, picked: viewer, operator, owner, each with what it may do. */
function RolePick({ value, onChange }: { value: ControlRole; onChange: (r: ControlRole) => void }) {
  const t = useT();
  return (
    <div className="k-stack" style={{ gap: 4 }}>
      <Segmented<ControlRole> aria-label={t("servers.control.access.role")} value={value} onChange={onChange}
        options={ROLES.map((r) => ({ id: r, label: t(`servers.control.role.${r}`) }))} />
      <span className="k-hint" data-testid="control-role-what">{t(`servers.control.access.roleWhat.${value}`)}</span>
    </div>
  );
}

/** A password field with Make one (a generated one, shown so it can be copied and given on). */
function NewPassword({ value, onChange }: { value: string; onChange: (v: string) => void }) {
  const t = useT();
  const [shown, setShown] = useState(false);
  return (
    <Field label={t("servers.control.access.password")} hint={t("servers.control.access.passwordHint", { min: MIN_PASSWORD })}
      error={value && value.length < MIN_PASSWORD ? t("servers.control.access.passwordShort", { min: MIN_PASSWORD }) : undefined}>
      <div className="k-row" style={{ gap: 6 }}>
        <TextInput type={shown ? "text" : "password"} value={value} onChange={(e) => { setShown(false); onChange(e.target.value); }} autoComplete="new-password" mono={shown} data-testid="control-new-password" />
        <Button size="s" onClick={() => { onChange(generatePassword()); setShown(true); }} data-testid="control-generate">{t("servers.control.access.generate")}</Button>
        {shown && value && <IconButton size="s" label={t("servers.control.access.copy")} icon={<Copy />} onClick={() => void copyText(value, t("servers.control.access.copied"))} />}
      </div>
    </Field>
  );
}

/** A login's new password; `own`: the signed-in login's (the kept password follows it). */
export function PasswordDialog({ id, user, own = false, onClose }: { id: string; user: string; own?: boolean; onClose: () => void }) {
  const t = useT();
  const [pw, setPw] = useState("");
  const [busy, setBusy] = useState(false);
  const save = async () => {
    setBusy(true);
    try {
      const kept = await controlSetPassword(id, user, pw);
      toast.ok(t("servers.control.access.passwordSet", { user }));
      if (kept === "memory") toast.info(t("servers.control.secret.title"), t("servers.rented.link.memoryNote"));
      onClose();
    } catch (e) { toast.error(controlFailure(e), t("servers.control.access.failed")); } finally { setBusy(false); }
  };
  return (
    <Modal open onClose={onClose} title={own ? t("servers.control.access.myPassword") : t("servers.control.access.passwordFor", { user })}
      footer={<><Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" disabled={pw.length < MIN_PASSWORD} loading={busy} onClick={() => void save()} data-testid="control-password-save">{t("common.save")}</Button></>}>
      <div className="k-stack">
        <p className="k-hint">{t("servers.control.access.passwordNever")}</p>
        <NewPassword value={pw} onChange={setPw} />
      </div>
    </Modal>
  );
}

export function AccessCard({ id, status, pin, address }: { id: string; status: HostStatus; pin: string | null; address: string | null }) {
  const t = useT();
  const qc = useQueryClient();
  // the daemon serves these itself, wrapped: {users}, {tokens}, {entries}
  const users = useQuery({ queryKey: ck.users(id), queryFn: () => hostList<HostUser>(id, "host.users"), ...whenFull });
  const tokens = useQuery({ queryKey: ck.tokens(id), queryFn: () => hostList<HostToken>(id, "host.tokens"), ...whenFull });
  const [audit, setAudit] = useState(false);
  // newest first by time: a line the port held back is written later with its own, older time
  const log = useQuery({ queryKey: ck.audit(id), queryFn: async () => auditNewestFirst(await hostList<HostAudit>(id, "host.audit", { limit: 50 })), ...whenFull, enabled: audit });
  const [adding, setAdding] = useState<"user" | "token" | null>(null);
  const [newName, setNewName] = useState("");
  const [newRole, setNewRole] = useState<ControlRole>("operator");
  const [newPw, setNewPw] = useState("");
  const [busy, setBusy] = useState(false);
  const [made, setMade] = useState<string | null>(null);
  const [pwFor, setPwFor] = useState<string | null>(null);
  const [dropUser, setDropUser] = useState<HostUser | null>(null);
  const [dropToken, setDropToken] = useState<HostToken | null>(null);
  const open = (k: "user" | "token") => { setAdding(k); setNewName(""); setNewRole(k === "token" ? "viewer" : "operator"); setNewPw(""); setMade(null); };
  const add = async () => {
    setBusy(true);
    try {
      if (adding === "user") {
        await controlUserAdd(id, newName, newRole, newPw);
        toast.ok(t("servers.control.access.userAdded", { name: newName }));
        qc.invalidateQueries({ queryKey: ck.users(id) });
        setAdding(null);
      } else {
        const r = await controlCall<HostToken & { token: string }>(id, "host.token_add", { name: newName, role: newRole });
        setMade(r.token);
        qc.invalidateQueries({ queryKey: ck.tokens(id) });
      }
    } catch (e) {
      // a token's name is its own (the port answers 409 for one in use); a server keeps 256 logins and 256 tokens
      const k = toKilnError(e);
      const said = isFull(k) ? t(adding === "token" ? "servers.control.access.tokensFull" : "servers.control.access.usersFull")
        : adding === "token" && k.code === "conflict" ? t("servers.control.access.tokenTaken") : null;
      toast.error(said ? { ...k, message: said } : controlFailure(e), t("servers.control.access.failed"));
    } finally { setBusy(false); }
  };
  const drop = async (op: string, args: Record<string, unknown>, key: readonly unknown[]) => {
    try { await controlCall(id, op, args); qc.invalidateQueries({ queryKey: key }); } catch (e) { toast.error(controlFailure(e), t("servers.control.access.failed")); }
  };
  // the port's own rules: a login is 1 to 64 of A-Z, a-z, 0-9, '.', '_', '-'; a token's name 1 to 64 characters
  const nameFine = adding === "token" ? tokenNameOk(newName) : userNameOk(newName);
  const nameBad = !!newName && !nameFine;
  const ready = nameFine && (adding === "token" || newPw.length >= MIN_PASSWORD);
  return (
    <Card title={t("servers.control.access.title")} data-testid="control-access" sub={t("servers.control.access.sub")}
      actions={<div className="k-row" style={{ gap: 8 }}>
        <Button onClick={() => open("token")} data-testid="control-token-add">{t("servers.control.access.addToken")}</Button>
        <Button variant="primary" onClick={() => open("user")} data-testid="control-user-add">{t("servers.control.access.addUser")}</Button>
      </div>}>
      {!users.data && <CardFullNote q={users} />}
      {(users.error || tokens.error) && <div data-testid="control-access-failed"><Banner tone="err" title={t("servers.control.access.readFailed")}>{((users.error ?? tokens.error) as { message?: string }).message}</Banner></div>}
      <h3>{t("servers.control.access.users")}</h3>
      <ul className="k-control-list" data-testid="control-users">
        {(users.data ?? []).map((u) => (
          <li key={u.name} data-testid={`control-user-${u.name}`}>
            <span><strong className="k-mono">{u.name}</strong> <Badge tone={u.role === "owner" ? "ember" : u.role === "operator" ? "info" : "idle"}>{t(`servers.control.role.${u.role}`)}</Badge>
              {u.name === status.control.user && <span className="k-hint"> {t("servers.control.access.you")}</span>}</span>
            <span className="k-spacer" />
            <Button size="s" variant="ghost" onClick={() => setPwFor(u.name)}>{t("servers.control.access.setPassword")}</Button>
            {u.name !== status.control.user && <Button size="s" variant="ghost" onClick={() => setDropUser(u)} data-testid={`control-user-remove-${u.name}`}>{t("common.remove")}</Button>}
          </li>
        ))}
      </ul>
      <h3>{t("servers.control.access.tokens")}</h3>
      {tokens.data && !tokens.data.length ? <p className="k-hint">{t("servers.control.access.noTokens")}</p> : (
        <ul className="k-control-list" data-testid="control-tokens">
          {(tokens.data ?? []).map((x) => (
            <li key={x.id} data-testid={`control-token-${x.name}`}>
              <span><strong className="k-mono">{x.name}</strong> <Badge tone="idle">{t(`servers.control.role.${x.role}`)}</Badge>
                <span className="k-hint"> {x.lastUsed ? t("servers.control.access.lastUsed", { when: fmtAgo(x.lastUsed) }) : t("servers.control.access.neverUsed")}</span></span>
              <span className="k-spacer" />
              <Button size="s" variant="ghost" onClick={() => setDropToken(x)}>{t("common.remove")}</Button>
            </li>
          ))}
        </ul>
      )}
      <p className="k-hint">{t("servers.control.access.tokensHint")}</p>
      <Button size="s" variant="ghost" onClick={() => setAudit((a) => !a)} data-testid="control-audit-toggle">{audit ? t("servers.control.access.auditHide") : t("servers.control.access.auditShow")}</Button>
      {audit && (log.isLoading ? <Loading q={log} /> : (
        <ul className="k-control-list k-control-audit" data-testid="control-audit">
          {(log.data ?? []).map((a, i) => {
            // one line here; the whole args (the port keeps at most 4 KiB) on hover
            const args = auditArgsText(a.args);
            return (
              <li key={i}><Badge tone={a.ok ? "ok" : "err"}>{a.ok ? "ok" : a.code ?? "failed"}</Badge> <span className="k-mono">{a.op}</span>
                {args && <span className="k-mono k-control-audit-args" title={auditArgsText(a.args, 4200) ?? undefined} data-testid="control-audit-args">{args}</span>}
                <span className="k-hint"> {[a.user, a.ip, fmtAgo(a.at),
                  !!a.suppressed && t("servers.control.access.auditSuppressed", { count: a.suppressed }),
                  !!a.unlisted && t("servers.control.access.auditUnlisted", { count: a.unlisted })].filter(Boolean).join(" · ")}</span></li>
            );
          })}
        </ul>
      ))}
      {adding && (
        <Modal open onClose={() => setAdding(null)} title={adding === "user" ? t("servers.control.access.addUser") : t("servers.control.access.addToken")}
          footer={made ? <Button variant="primary" onClick={() => setAdding(null)}>{t("common.close")}</Button> : <>
            <Button variant="ghost" onClick={() => setAdding(null)}>{t("common.cancel")}</Button>
            <Button variant="primary" disabled={!ready} loading={busy} onClick={() => void add()} data-testid="control-add-save">{t("common.add")}</Button></>}>
          {made ? (
            <div className="k-stack" data-testid="control-token-made">
              <Banner tone="warn" title={t("servers.control.access.tokenOnce")}>{t("servers.control.access.tokenOnceText")}</Banner>
              <p className="k-row" style={{ gap: 4 }}><code className="k-mono k-control-token" data-testid="control-token-value">{made}</code>
                <IconButton size="s" label={t("servers.control.access.copy")} icon={<Copy />} onClick={() => void copyText(made, t("servers.control.access.copied"))} /></p>
              {pin && <p className="k-hint">{t("servers.control.access.tokenCurl")}</p>}
              {pin && <code className="k-mono k-control-log">{`curl --pinnedpubkey '${pin}' -k -H 'Authorization: Bearer ${made}' https://${address ?? "HOST:PORT"}/v1/op/host.status -X POST -d '{}'`}</code>}
            </div>
          ) : (
            <div className="k-stack">
              <Field label={t("servers.control.access.name")} hint={t(adding === "token" ? "servers.control.access.tokenNameHint" : "servers.control.access.nameHint")}
                error={nameBad ? t(adding === "token" ? "servers.control.access.tokenNameBad" : "servers.control.access.nameBad") : undefined}>
                <TextInput value={newName} onChange={(e) => setNewName(e.target.value)} mono={adding !== "token"} spellCheck={false} autoComplete="off" data-testid="control-add-name" />
              </Field>
              <Field label={t("servers.control.access.role")}><RolePick value={newRole} onChange={setNewRole} /></Field>
              {adding === "user" && <NewPassword value={newPw} onChange={setNewPw} />}
              {adding === "user" && <p className="k-hint">{t("servers.control.access.passwordNever")}</p>}
            </div>
          )}
        </Modal>
      )}
      {pwFor && <PasswordDialog id={id} user={pwFor} own={pwFor === status.control.user} onClose={() => setPwFor(null)} />}
      <ConfirmDanger open={!!dropUser} onClose={() => setDropUser(null)} title={t("servers.control.access.removeUser", { name: dropUser?.name ?? "" })}
        message={t("servers.control.access.removeUserText")} word={dropUser?.name ?? ""} action={t("common.remove")}
        onConfirm={async () => { const u = dropUser!; setDropUser(null); await drop("host.user_remove", { name: u.name }, ck.users(id)); }} />
      <ConfirmDanger open={!!dropToken} onClose={() => setDropToken(null)} title={t("servers.control.access.removeToken", { name: dropToken?.name ?? "" })}
        message={t("servers.control.access.removeTokenText")} word={dropToken?.name ?? ""} action={t("common.remove")} relaxable
        onConfirm={async () => { const x = dropToken!; setDropToken(null); await drop("host.token_remove", { id: x.id }, ck.tokens(id)); }} />
    </Card>
  );
}
