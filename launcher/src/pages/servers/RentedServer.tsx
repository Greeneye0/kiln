// A rented server's page (AlphaNovaLight, 0.2.0-dev.31.33): what its host's file access shows (rented_status: Kiln from
// its receipt, whose dinput8.dll, the mods, the last boot, Kilnwarden), and every change as a plan the player reads before
// anything is written: add mods (a drop, or Add mods: the Library's import, as on a server on this PC), switch one off or
// on, remove one (a copy is kept), put a backup back, install or update Kiln from a runtime bundle. Writing a plan backs
// up first (rented_apply). No process control: the host starts, stops and restarts it from its own panel (linked when
// the player gave it), and Kilnwarden, when installed, is named for live control. Missing password: asked; a host key or
// certificate that changed: shown with both fingerprints before it is trusted again.
// (0.2.0-dev.32.25) The Mods card is the server Mods page's two panes (ServerModsPanes.tsx): the server's mods beside
// the Library, a drag between them, several picked at once, a right click (or ···) per mod with Switch on/off,
// Update to…, Remove, Copy its remote path, Copy id; "Match a profile…". Each is one plan (a `change` request: removals,
// then adds) with the same asks as on a server on this PC (a mod that changes skill costs coming off, one that changes
// characters going on, a copy put there by hand replaced); a removal's toast has Undo (its backup put back, a plan).
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Copy, GripVertical, MoreHorizontal } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { LibraryVersion, ServerAddItem, ServerAddPlan, ServerMod, TaskId } from "../../api/commands";
import { qk, useLibrary } from "../../api/hooks";
import { Badge, Banner, Button, Card, ConfirmDanger, EmptyState, Field, IconButton, Menu, Modal, Skeleton, TextInput, Toggle, displayTaskTitle, fmtBytes, pickPaths, runTask, toast, undoAction, type MenuItem } from "../../ui";
import {
  AskHost, CheckUpdatesButton, DragChip, EffectBadges, LibraryPane, MatchDialog, PaneDrop, ServerUpdateMark, VersionDialog, askFirst, useModDrag, useServerUpdates,
  type DragLoad, type PaneName,
} from "./ServerModsPanes";
import {
  addAsk, askEmpty, askOf, entryKey, entryOf, isAdmin, joinAsk, libraryRefused, libraryRows, modKey, modName, modPath, refOf, removalAsk, targetOf, updateChoices, useModsActing, withReplaced,
  type LibraryRow,
} from "./serverModsModel";
import { actOn } from "./serverModsFlows";
import { checkTargets, serverModUpdate } from "./serverModUpdates";
import { copyText } from "./ServerFolder";
import { useT } from "../../i18n";
import { rentedTaken, rentedWrote, ServerRowUpdate, ServerUpdates, useRentedHandOver, useServerModInstall, type RowMod } from "../../modInstall";
import { DropLeftOut, LeftOutBanner, PICK, useServerDrop } from "./ServerModsDrop";
import { leftOutOf, type LeftOutPart } from "./serverAddMods";
import { sk, useServer } from "./serverApi";
import { RentedLinkDialog, TrustCard } from "./RentedLink";
import { WorldResetCardView } from "../../admin/pages/WorldResetCard";
import ServerPlayersPack from "./ServerPlayersPack";
import {
  changeCounts, changePath, kilnOffer, needsSecret, needsStopped, rentedApply, rentedBackups, rentedDiscard, rentedDropPlan, rentedGet, rentedKilnPlan, rentedOpenPanel,
  rentedPlan, rentedSecret, rentedStatus, rentedTrust, rk, trustOf, unreachable,
  type Change, type RentedApplied, type RentedPlan, type RentedRequest, type RentedStatus, type TrustRequest,
} from "./rentedApi";

type Phase = "reading" | "ready" | "secret" | "trust" | "failed";

function opWord(c: Change, t: ReturnType<typeof useT>): string {
  return t(`servers.rented.plan.op.${c.op}`);
}

/** The plan, before anything is written. */
function PlanReview({ plan, onWrite, onCancel, busy }: { plan: RentedPlan; onWrite: () => void; onCancel: () => void; busy: boolean }) {
  const t = useT();
  const [stopped, setStopped] = useState(false);
  const stop = needsStopped(plan);
  const n = changeCounts(plan.changes);
  const empty = plan.changes.length === 0;
  return (
    <Modal open onClose={busy ? () => {} : onCancel} locked={busy} width={640} title={displayTaskTitle(plan.title, t)}
      footer={<>
        <Button variant="ghost" onClick={onCancel} disabled={busy}>{empty ? t("common.close") : t("common.cancel")}</Button>
        {!empty && <Button variant="primary" onClick={onWrite} loading={busy} disabled={stop && !stopped} data-testid="rented-write">{t("servers.rented.plan.write")}</Button>}
      </>}>
      <div className="k-stack" data-testid="rented-plan">
        {!empty && (
          <p>{t("servers.rented.plan.summary", { add: n.add, replace: n.replace, remove: n.remove, move: n.move, switch: n.switch, bytes: fmtBytes(plan.uploadBytes) })}</p>
        )}
        <ul className="k-rented-changes" aria-label={t("servers.rented.plan.changes")}>
          {plan.changes.map((c, i) => (
            <li key={i} data-op={c.op}>
              <Badge tone={c.op === "remove" ? "warn" : c.op === "add" ? "ok" : "info"}>{opWord(c, t)}</Badge>{" "}
              <code className="k-mono">{changePath(c)}</code>
              {"bytes" in c && c.bytes > 0 && <span className="k-hint"> {fmtBytes(c.bytes)}</span>}
            </li>
          ))}
        </ul>
        {!empty && <p className="k-hint">{t("servers.rented.plan.backup")}</p>}
        {plan.bootOldKiln && (
          <Banner tone="warn" title={t("servers.rented.plan.bootOldKilnTitle")}>
            {t("servers.rented.plan.bootOldKiln", { mods: plan.bootOldKiln.mods.join(", "), kiln: plan.bootOldKiln.kiln, needs: plan.bootOldKiln.needs })}
          </Banner>
        )}
        {plan.notes.map((x, i) => <p key={i} className="k-hint">{x}</p>)}
        {stop && !empty && (
          <Toggle checked={stopped} onChange={setStopped} label={t("servers.rented.plan.stopped")} hint={t("servers.rented.plan.stoppedHint")} />
        )}
      </div>
    </Modal>
  );
}

/** A drop's mods, where each would go (or why not): the first step of adding. */
function DropReview({ plan, onNext, onCancel }: { plan: ServerAddPlan; onNext: () => void; onCancel: () => void }) {
  const t = useT();
  const go = plan.items.filter((i) => i.action === "new" || i.action === "update");
  const leftOut = leftOutOf(plan);
  return (
    <Modal open onClose={onCancel} width={600} title={t("servers.rented.drop.title")}
      footer={<><Button variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
        <Button variant="primary" onClick={onNext} disabled={!go.length} data-testid="rented-drop-next">{t("servers.rented.drop.next", { count: go.length })}</Button></>}>
      <div className="k-stack" style={{ gap: 12 }}>
        <ul className="k-rented-changes" data-testid="rented-drop">
          {plan.items.filter((i) => i.action !== "refused").map((i) => (
            <li key={`${i.entry.kind}/${i.entry.id}`}>
              <Badge tone={i.action === "same" ? "idle" : "ok"}>{t(`servers.rented.drop.${i.action}`)}</Badge>{" "}
              <strong>{i.name}</strong> {i.entry.version}
              {i.to && <> <code className="k-mono">{i.to}</code></>}
              {i.reason && <div className="k-hint">{i.reason}</div>}
            </li>
          ))}
        </ul>
        {/* (0.2.0-dev.32.3) a dropped modpack: what stays off the server and why, as on a server on this PC */}
        <DropLeftOut plan={plan} parts={leftOut} testid="rented-drop-left-out" />
        {plan.notes.map((x, i) => <p key={i} className="k-hint">{x}</p>)}
      </div>
    </Modal>
  );
}

function SecretPrompt({ id, onDone, onCancel, keyring }: { id: string; onDone: () => void; onCancel: () => void; keyring: boolean }) {
  const t = useT();
  const [s, setS] = useState("");
  const [remember, setRemember] = useState(keyring);
  const [busy, setBusy] = useState(false);
  const save = async () => {
    setBusy(true);
    try { await rentedSecret(id, s, remember); onDone(); } catch (e) { toast.error(e, t("servers.rented.secret.failed")); } finally { setBusy(false); }
  };
  return (
    <Modal open onClose={onCancel} title={t("servers.rented.secret.title")}
      footer={<><Button variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button><Button variant="primary" onClick={() => void save()} disabled={!s} loading={busy} data-testid="rented-secret-save">{t("servers.rented.secret.use")}</Button></>}>
      <div className="k-stack">
        <p>{t("servers.rented.secret.text")}</p>
        <Field label={t("servers.rented.link.password")}>
          <TextInput type="password" value={s} onChange={(e) => setS(e.target.value)} autoComplete="current-password" data-testid="rented-secret" />
        </Field>
        <Toggle checked={remember} onChange={setRemember} disabled={!keyring} label={t("servers.rented.link.remember")} hint={keyring ? t("servers.rented.link.rememberHint") : t("servers.rented.secret.noKeyring")} />
      </div>
    </Modal>
  );
}

/** (0.2.0-dev.33.2) One page per rented server: opening another one builds a new page, so a change under way on one
 *  (its asks, its plan) never shows on another's or writes there. */
export default function RentedServer({ id }: { id: string }) {
  return <RentedServerPage key={id} id={id} />;
}

function RentedServerPage({ id }: { id: string }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const srv = useServer(id);
  const info = useQuery({ queryKey: rk.info(id), queryFn: () => rentedGet(id) });
  const bundles = useQuery({ queryKey: qk.runtimeList, queryFn: api.runtimeList });
  const backups = useQuery({ queryKey: rk.backups(id), queryFn: () => rentedBackups(id) });
  const [status, setStatus] = useState<RentedStatus | null>(null);
  const [phase, setPhase] = useState<Phase>("reading");
  const [failure, setFailure] = useState<{ title: string; text: string } | null>(null);
  const [trust, setTrust] = useState<TrustRequest | null>(null);
  const [plan, setPlan] = useState<RentedPlan | null>(null);
  const [drop, setDrop] = useState<ServerAddPlan | null>(null);
  const [leftOut, setLeftOut] = useState<LeftOutPart[]>([]);
  useEffect(() => { setLeftOut([]); }, [id]);
  const [writing, setWriting] = useState(false);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [removeMod, setRemoveMod] = useState<string | null>(null);
  const [retry, setRetry] = useState<(() => void) | null>(null);
  // (dev.32.25) the two panes: the Library, what is picked on each side, the version picker, Match a profile
  const lib = useLibrary(null);
  const [lq, setLq] = useState("");
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const [libPicked, setLibPicked] = useState<Set<string>>(new Set());
  const [version, setVersion] = useState<{ title: string; name: string; choices: { version: LibraryVersion; current: boolean }[]; onPick: (v: LibraryVersion) => void } | null>(null);
  const [matching, setMatching] = useState(false);

  /** A command's failure: the password to ask, a key to trust, or the message under `title` (what was being done:
   *  "could not reach the server" only when the connection itself failed, see `unreachable`). */
  const failed = useCallback((e: unknown, again: () => void, title?: string) => {
    if (needsSecret(e)) { setRetry(() => again); setPhase("secret"); return; }
    const tr = trustOf(e);
    if (tr) { setTrust(tr); setRetry(() => again); setPhase("trust"); return; }
    toast.error(e, title ?? t("servers.rented.failed"));
    return e;
  }, [t]);

  const read = useCallback(async () => {
    setPhase("reading");
    try {
      setStatus(await runTask<RentedStatus>(() => rentedStatus(id), { quiet: true }));
      setPhase("ready");
    } catch (e) {
      const title = unreachable(e) ? t("servers.rented.failed") : t("servers.rented.readFailed");
      if (failed(e, () => void read(), title)) { setFailure({ title, text: (e as { message?: string }).message ?? String(e) }); setPhase("failed"); }
    }
  }, [id, failed, t]);
  useEffect(() => { void read(); }, [read]);

  /** A plan for what mod updates handed to this page (downloads to write, a backup to put back): once it is written,
   *  the server's list of updates says so. `plan`: its id, once there is one. */
  const handing = useRef<{ plan: string | null; done: (backup: string | null) => Promise<void> } | null>(null);
  /** The title of a failed plan (a drop's first step too): nothing was written, and the server may well have answered. */
  const planTitle = (e: unknown) => unreachable(e) ? t("servers.rented.failed") : t("servers.rented.planFailed");
  const planWith = async (start: () => Promise<TaskId>, request?: RentedRequest): Promise<boolean> => {
    setBusy(true);
    try {
      const next = await runTask<RentedPlan>(start, { quiet: true });
      if (handing.current && !handing.current.plan) handing.current.plan = next.id;
      setPlan(next);
      return true;
    } catch (e) {
      // (dev.32.25) the plan needs a yes (a copy put there by hand, a mod that changes skill costs or characters):
      // asked, then planned again as a change with the player's yes
      const more = askOf(e);
      if (more && request?.kind === "enable") {
        setBusy(false);
        const a = await askFirst({ what: request.enabled ? "on" : "off", server: name, ask: more, others: 0 });
        if (a !== "yes") return false;
        const yes: RentedRequest = { ...request, options: { skillCosts: true, changesCharacters: true } };
        return planWith(() => rentedPlan(id, yes));
      }
      if (more && request && (request.kind === "add" || request.kind === "change")) {
        setBusy(false);
        const add = request.kind === "add" ? request.entries : request.add;
        const remove = request.kind === "change" ? request.remove : [];
        const a = await askFirst({ what: more.skillCosts.length ? "remove" : "add", server: name, ask: more, others: 0 });
        if (a !== "yes") return false;
        const yes: RentedRequest = { kind: "change", add, remove, replaceByHand: true, changesCharacters: true, removeOptions: { byHand: true, skillCosts: true } };
        return planWith(() => rentedPlan(id, yes));
      }
      failed(e, () => void planWith(start, request), planTitle(e));
      return false;
    } finally { setBusy(false); }
  };
  const ask = (request: RentedRequest) => planWith(() => rentedPlan(id, request), request);
  const write = async () => {
    if (!plan) return;
    setWriting(true);
    try {
      const r = await runTask<RentedApplied | RentedStatus>(() => rentedApply(id, plan.id), { quiet: true });
      const applied = "status" in r && "plan" in r ? r : null;
      setStatus(applied ? applied.status : (r as RentedStatus));
      // (dev.32.25) a removal's backup: Undo plans putting it back
      const backup = applied?.backup;
      const undo = backup && (plan.what === "remove" || plan.what === "change");
      toast.ok(t("servers.rented.plan.written"), t("servers.rented.plan.restartHost"),
        undo ? { ms: 20_000, actions: [undoAction(() => void ask({ kind: "restore", backup }), t("servers.mods.undo"))] } : {});
      setPlan(null);
      const handed = handing.current;
      handing.current = null;
      if (handed && handed.plan === plan.id) await handed.done(backup ?? null);
      qc.invalidateQueries({ queryKey: rk.backups(id) });
    } catch (e) {
      // the message names the file and the step the host refused (or stopped answering at), and what to do
      failed(e, () => void write(), t("servers.rented.writeFailed"));
      setPlan(null);
      void read();
    } finally { setWriting(false); }
  };
  const cancel = async () => { handing.current = null; setPlan(null); try { await rentedDiscard(id); } catch { /* the next read drops it too */ } };
  const onPaths = async (paths: string[]) => {
    if (!paths.length) return;
    setBusy(true);
    try { setDrop(await runTask<ServerAddPlan>(() => rentedDropPlan(id, paths), { quiet: true })); } catch (e) { failed(e, () => void onPaths(paths), planTitle(e)); } finally { setBusy(false); }
  };
  const dz = useServerDrop((p) => void onPaths(p), phase === "ready" && !plan && !drop && !busy);
  const spec = info.data?.spec;
  const offer = kilnOffer(bundles.data, status?.kiln?.version ?? null);
  const name = srv.data?.name ?? id;
  const kilnWord = !status ? "" : status.kiln ? t("servers.rented.kiln.installed", { version: status.kiln.version })
    : status.loader === "kiln" ? t("servers.rented.kiln.byHand", { version: status.loaderVersion ?? "?" })
    : status.loader === "none" ? t("servers.rented.kiln.none") : t("servers.rented.kiln.otherLoader", { loader: status.loader });
  const otherLoader = !!status && status.loader !== "none" && status.loader !== "kiln";

  // ---------------------------------------------------------------- (dev.32.25) the Mods card's two panes
  const mods = status?.mods ?? [];
  const library = lib.data ?? [];
  const libAll = useMemo(() => libraryRows(library, mods), [library, mods]);
  const libShown = useMemo(() => (lq ? libraryRows(library, mods, lq) : libAll), [library, mods, lq, libAll]);
  const libRefused = useMemo(() => libraryRefused(library, lq), [library, lq]);
  // (0.2.0-dev.33.2) an Update or Add under way on this server (its check, its asks, its plan), from this page or one
  // built before it: one at a time per server (serverModsModel.ts useModsActing)
  const acting = useModsActing((s) => !!s.ids[id]);
  const canWrite = phase === "ready" && !busy && !plan && !acting;
  const writeHint = canWrite ? undefined : t("contextMenu.busy");
  // (0.2.0-dev.33.2) update marks from the shared check (read offline until "Check for updates"); Update is one plan
  const checked = useMemo(() => checkTargets(mods, library), [mods, library]);
  const updates = useServerUpdates(checked.entries);
  /** A server mod's mark and the Library entry it is the same mod as (serverModUpdates.ts libraryMatch). None for
   *  Kiln.Admin, nor for a .kiln that a folder of the same id beats (it doesn't load: the folder has the mark). */
  const markOf = (m: ServerMod) => {
    const entry = checked.targets.find((x) => x.mod === m)?.entry ?? null;
    const mark = entry && !isAdmin(m) && !m.folderConflict ? serverModUpdate(m, entry, updates.data) : null;
    return mark && entry ? { mark, entry } : null;
  };
  /** (0.2.0-dev.33.2) A dropped plan's mods onto the server, one change at a time per server as a Library add is. An
   *  update of a copy that changes characters when players join asks first, also when the dropped version no longer
   *  says so (withReplaced; the backend's plan asks only about the new version); the rest is the plan's own asks. */
  const dropOn = async (items: ServerAddItem[]) => {
    let go = withReplaced(items, mods).filter((i) => i.action === "new" || i.action === "update");
    const chars = go.filter((i) => !!i.effects?.changesCharacters);
    if (!chars.length) return ask({ kind: "add", entries: go.map((i) => i.entry) });
    const asks = addAsk(chars);
    const a = await askFirst({ what: "add", server: name, ask: asks, others: go.length - chars.length });
    if (!a) return;
    if (a === "keep") go = go.filter((i) => !i.effects?.changesCharacters);
    if (!go.length) return;
    return ask({ kind: "change", add: go.map((i) => i.entry), remove: [], replaceByHand: asks.byHand.length > 0, changesCharacters: a === "yes" });
  };
  // mod updates (0.2.0-dev.33.x): P4's button and words per mod. What it downloads for a rented server comes back here
  // and is written through this page's plan, like a dropped file.
  const rowMod = (m: ServerMod): RowMod => {
    const version = m.version ?? m.source?.version;
    return { kind: m.kind ?? "kiln", id: m.id, entry: version ? { version, hash: m.source?.hash ?? "" } : null };
  };
  const installRows = useMemo(() => mods.filter((m) => !isAdmin(m) && !m.folderConflict).map(rowMod), [mods]);
  const mi = useServerModInstall(id, installRows);
  const handed = useRentedHandOver(id);
  useEffect(() => {
    if (!canWrite) return;
    const { ready, back } = handed;
    if (ready) {
      rentedTaken(id, "ready");
      handing.current = { plan: null, done: (backup) => rentedWrote(qc, id, { ready, backup }) };
      void (async () => {
        try {
          const items = await api.serverModsCheck(id, ready.flatMap((r) => r.mods.map((m) => m.to)));
          if (!(await actOn(id, () => dropOn(items)))) handing.current = null;
        } catch (e) {
          handing.current = null;
          toast.error(e, t("servers.rented.planFailed"));
        }
      })();
    } else if (back) {
      rentedTaken(id, "back");
      handing.current = { plan: null, done: () => rentedWrote(qc, id, { history: back.history }) };
      void actOn(id, () => ask({ kind: "restore", backup: back.backup })).then((planned) => { if (!planned) handing.current = null; });
    }
  }, [handed.ready, handed.back, canWrite]);
  const remotePath = (m: ServerMod) => `${(spec?.dir ?? "").replace(/\/+$/, "")}/${modPath(m)}`;
  /** Library rows onto the server: the check (what each does), the asks, then one plan. One at a time per server: a
   *  second Update or Add meanwhile says to wait (serverModsFlows.ts actOn; the marks and buttons are off meanwhile). */
  const addRows = (list: LibraryRow[]) => actOn(id, () => addRowsNow(list));
  const addRowsNow = async (list: LibraryRow[]) => {
    const refs = list.filter((r) => r.version && r.state !== "notNeeded").map((r) => refOf(r.entry, r.version!));
    if (!refs.length) return;
    let items: ServerAddItem[];
    // (0.2.0-dev.33.2) an update of a copy that changes characters asks as an add of such a mod does
    setBusy(true);
    try { items = withReplaced(await api.serverModsCheck(id, refs), mods); } catch (e) { toast.error(e, t("servers.rented.planFailed")); return; } finally { setBusy(false); }
    const refused = items.filter((i) => i.action === "refused");
    let go = items.filter((i) => i.action === "new" || i.action === "update");
    setLeftOut(leftOutOf({ items, skipped: [] }));
    if (!go.length) { if (!refused.length) toast.info(t("servers.mods.alreadyThere", { server: name }), items.map((i) => i.name).join(", ")); return; }
    const asks = addAsk(go);
    if (!askEmpty(asks)) {
      const a = await askFirst({ what: "add", server: name, ask: asks, others: go.filter((i) => !i.effects?.changesCharacters).length });
      if (!a) return;
      if (a === "keep") go = go.filter((i) => !i.effects?.changesCharacters);
    }
    if (!go.length) return;
    if (await ask({ kind: "change", add: go.map((i) => i.entry), remove: [], replaceByHand: asks.byHand.length > 0, changesCharacters: go.some((i) => !!i.effects?.changesCharacters) })) setLibPicked(new Set());
  };
  /** Server mods off: the asks (skill costs: keep it?), then one plan (the write keeps a backup; its toast has Undo). */
  const removeMods = async (list: ServerMod[], askedByHand = false) => {
    if (list.some(isAdmin)) toast.info(t("servers.mods.adminStays"), t("servers.mods.adminWhy"));
    let go = list.filter((m) => !isAdmin(m));
    if (!go.length) return;
    const asks = removalAsk(go);
    if (askedByHand) asks.byHand = [];
    let skill = false;
    if (!askEmpty(asks)) {
      const a = await askFirst({ what: "remove", server: name, ask: asks, others: go.filter((m) => !m.effects?.skillCosts?.length).length });
      if (!a) return;
      if (a === "keep") go = go.filter((m) => !m.effects?.skillCosts?.length);
      else skill = asks.skillCosts.length > 0;
    }
    if (!go.length) return;
    if (await ask({ kind: "change", add: [], remove: go.map(targetOf), removeOptions: { byHand: true, skillCosts: skill } })) setPicked(new Set());
  };
  const switchOne = async (m: ServerMod, on: boolean) => {
    if (!on && isAdmin(m)) { toast.info(t("servers.mods.adminStays"), t("servers.mods.adminWhy")); return; }
    const options: { skillCosts?: boolean; changesCharacters?: boolean } = {};
    if (!on && m.effects?.skillCosts?.length) {
      const a = await askFirst({ what: "off", server: name, ask: { byHand: [], skillCosts: [{ id: m.id, name: modName(m), where: m.effects.skillCosts }], changesCharacters: [] }, others: 0 });
      if (a !== "yes") return;
      options.skillCosts = true;
    }
    if (on && m.effects?.changesCharacters) {
      const a = await askFirst({ what: "on", server: name, ask: { byHand: [], skillCosts: [], changesCharacters: [joinAsk(m.id, modName(m), m.effects)] }, others: 0 });
      if (a !== "yes") return;
      options.changesCharacters = true;
    }
    // (the backend checks the mirror's files again: a list older than them asks in planWith)
    void ask({ kind: "enable", folder: m.folder, enabled: on, ...(options.skillCosts || options.changesCharacters ? { options } : {}) });
  };
  const pickVersion = (title: string, nm: string, choices: { version: LibraryVersion; current: boolean }[], go: (v: LibraryVersion) => void) =>
    setVersion({ title, name: nm, choices, onPick: (v) => { setVersion(null); go(v); } });
  const updateTo = (m: ServerMod) => {
    const e = entryOf(library, m);
    if (!e) return;
    pickVersion(t("servers.mods.version.title", { name: modName(m) }), modName(m), updateChoices(e, m), (v) => void addRows([{ entry: e, version: v, onServer: [m], state: "other" }]));
  };
  const otherVersion = (l: LibraryRow) => {
    const m = l.onServer[0] ?? null;
    pickVersion(t("servers.mods.version.addTitle", { name: l.entry.name, server: name }), l.entry.name,
      m ? updateChoices(l.entry, m) : l.entry.versions.map((v) => ({ version: v, current: false })), (v) => void addRows([{ ...l, version: v, state: m ? "other" : "add" }]));
  };
  const drag = useModDrag((load: DragLoad, to: PaneName) => {
    if (!canWrite) return;
    if (load.from === "library" && to === "server") void addRows(libAll.filter((r) => load.keys.includes(entryKey(r.entry))));
    if (load.from === "server" && to === "library") void removeMods(mods.filter((m) => load.keys.includes(modKey(m))));
  });
  const pickedMods = mods.filter((m) => picked.has(modKey(m)));
  const loadOf = (m: ServerMod): DragLoad | null => {
    if (!canWrite || isAdmin(m)) return null;
    const keys = picked.has(modKey(m)) ? pickedMods.filter((x) => !isAdmin(x)).map(modKey) : [modKey(m)];
    return { from: "server", keys, label: keys.length > 1 ? t("servers.mods.dragMany", { count: keys.length }) : modName(m) };
  };
  const menuFor = (m: ServerMod): MenuItem[] => {
    const admin = isAdmin(m);
    const e = entryOf(library, m);
    return [
      { label: m.enabled ? t("servers.mods.menu.off") : t("servers.mods.menu.on"), disabled: !canWrite || (admin && m.enabled), title: admin ? t("servers.mods.adminWhy") : writeHint, onSelect: () => void switchOne(m, !m.enabled) },
      { label: t("servers.mods.menu.updateTo"), disabled: !canWrite || !e || e.versions.length === 0, title: writeHint ?? (!e?.versions.length ? t("contextMenu.version") : undefined), onSelect: () => updateTo(m) },
      { label: t("servers.mods.menu.remove"), danger: true, disabled: !canWrite || admin, title: admin ? t("servers.mods.adminWhy") : writeHint ?? t("servers.mods.menu.removeHint"), onSelect: () => void removeMods([m]) },
      { label: t("servers.mods.menu.copyRemote"), sep: true, onSelect: () => void copyText(remotePath(m), t("servers.mods.menu.pathCopied")) },
      { label: t("servers.mods.menu.copyId"), onSelect: () => void copyText(m.id, t("servers.mods.menu.idCopied")) },
    ];
  };

  return (
    <div className="k-page k-page-fill k-server k-rented" data-testid="rented-server">
      <div className="k-stop"><a className="k-link k-scrumb" href="#/servers" onClick={(e) => { e.preventDefault(); nav("/servers"); }}>{t("servers.frame.allServers")}</a></div>
      <div className="k-shead">
        <div>
          <h1>{name} <Badge tone="info">{t("servers.runner.rented")}</Badge></h1>
          <p className="k-hint k-row" style={{ gap: 4 }}>
            <span data-testid="rented-connection" data-menu-copy={spec ? `${spec.host}:${spec.dir}` : status?.connection}>{status?.connection ?? (spec ? `${spec.protocol}://${spec.user}@${spec.host}:${spec.port}${spec.dir}` : "")}</span>
            {spec && <IconButton size="s" label={t("servers.rented.copyFolder")} icon={<Copy />} onClick={() => void copyText(`${spec.host}:${spec.dir}`, t("servers.folder.copied"))} />}
          </p>
        </div>
        <div className="k-row" style={{ gap: 8 }}>
          <Button onClick={() => void read()} loading={phase === "reading"} data-testid="rented-refresh">{t("servers.rented.refresh")}</Button>
          <Button onClick={() => setEditing(true)} disabled={!spec}>{t("servers.rented.edit")}</Button>
          <Button variant="danger" onClick={() => setRemoving(true)}>{t("common.remove")}</Button>
        </div>
      </div>
      {/* (0.2.0-dev.33.18, peter) the body scrolls under the head (base.css .k-server-body): it was cut off at the window's edge */}
      <div className="k-server-page k-stack k-server-body">
        <Banner tone="info" title={t("servers.rented.hostTitle")}
          actions={spec?.panelUrl ? <Button size="s" data-menu-link={spec.panelUrl} onClick={() => void rentedOpenPanel(id).catch((e) => toast.error(e))} data-testid="rented-panel">{t("servers.rented.openPanel")}</Button> : undefined}>
          {t("servers.rented.hostText")}
          {status?.kilnwarden && <> {status.kilnwardenUrl ? t("servers.rented.kilnwardenAt", { version: status.kilnwarden }) : t("servers.rented.kilnwarden", { version: status.kilnwarden })}
            {status.kilnwardenUrl && <> <Button size="s" variant="ghost" data-menu-link={status.kilnwardenUrl} onClick={() => void api.appOpenUrl(status.kilnwardenUrl!)} data-testid="rented-kilnwarden">{t("servers.rented.openKilnwarden")}</Button></>}</>}
        </Banner>
        {phase === "reading" && !status && <Skeleton lines={4} />}
        {phase === "failed" && <Banner tone="err" title={failure?.title ?? t("servers.rented.failed")} actions={<Button size="s" onClick={() => void read()}>{t("servers.activity.tryAgain")}</Button>}>{failure?.text}</Banner>}
        {phase === "trust" && trust && (
          <TrustCard trust={trust} onCancel={() => { setTrust(null); setPhase(status ? "ready" : "failed"); }} onTrust={async () => {
            // saving the key in the server's record on this PC: no connection is made, so never "could not reach"
            try { await rentedTrust(id, trust); qc.invalidateQueries({ queryKey: rk.info(id) }); setTrust(null); retry?.(); } catch (e) { toast.error(e, t("servers.rented.trust.failed")); }
          }} />
        )}
        {status && (
          <>
            <Card title={t("servers.rented.kiln.title")} sub={kilnWord}
              actions={offer && !otherLoader ? (
                <Button variant={offer.update || !status.kiln ? "primary" : "secondary"} onClick={() => void planWith(() => rentedKilnPlan(id, offer.version))} disabled={busy} data-testid="rented-kiln">
                  {status.kiln ? (offer.update ? t("servers.rented.kiln.update", { version: offer.version }) : t("servers.rented.kiln.repair")) : t("servers.rented.kiln.install", { version: offer.version })}
                </Button>) : undefined}>
              {otherLoader && <p>{t("servers.rented.kiln.otherText")}</p>}
              {!offer && <p className="k-hint">{t("servers.rented.kiln.noBundle")}{" "}
                <Button size="s" variant="ghost" onClick={() => nav("/runtime")} data-testid="rented-runtime">{t("servers.goRuntime")}</Button></p>}
              {status.lastBoot && <p className="k-hint">{t("servers.rented.kiln.lastBoot", { when: status.lastBoot })}</p>}
            </Card>
            <Card title={t("servers.rented.mods.title")} sub={t("servers.rented.mods.sub", { count: status.mods.length })}
              actions={<div className="k-row" style={{ gap: 8 }}>
                <CheckUpdatesButton />
                <Button onClick={() => setMatching(true)} disabled={!canWrite} data-testid="match-profile">{t("servers.mods.match.button")}</Button>
                <Button onClick={async () => { const p = await pickPaths(PICK); if (p?.length) void onPaths(p); }} disabled={busy} data-testid="rented-add">{t("servers.rented.mods.add")}</Button>
              </div>}>
              <ServerUpdates mi={mi} />
              <LeftOutBanner title={t("servers.mods.leftOutTitle", { server: name, count: leftOut.length })} parts={leftOut} testid="rented-left-out" onDismiss={() => setLeftOut([])} />
              <div className="k-srv-panes k-rented-panes">
                <div ref={drag.zone("server")} className="k-srv-pane k-srv-own" data-testid="server-pane">
                  <div ref={dz.ref} {...dz.props} className={"k-rented-drop" + (dz.over ? " over" : "")} data-drop="rented" data-testid="rented-dropzone">
                    {pickedMods.length > 0 && (
                      <div className="k-srv-pickbar" role="toolbar" aria-label={t("servers.mods.picked")}>
                        <span>{t("servers.mods.pickedCount", { count: pickedMods.length })}</span>
                        <span className="k-spacer" />
                        <Button size="s" variant="danger" disabled={!canWrite} onClick={() => void removeMods(pickedMods)}>{t("servers.mods.removePicked", { count: pickedMods.length })}</Button>
                        <Button size="s" variant="ghost" onClick={() => setPicked(new Set())}>{t("servers.mods.clearPicked")}</Button>
                      </div>
                    )}
                    {status.mods.length === 0 ? <EmptyState title={t("servers.rented.mods.none")} hint={t("servers.rented.mods.dropHint")} /> : (
                      // (0.2.0-dev.33.18, peter) card rows as the Library's beside them and a server on this PC's: the pick box,
                      // the switch, then the name with its grip; Remove and the ··· menu at the row's end (it was a bare list)
                      <ul className="k-list k-rented-mods" aria-label={t("servers.mods.serverMods")}>
                        {status.mods.map((m) => {
                          const k = modKey(m);
                          const admin = isAdmin(m);
                          const up = markOf(m);
                          return (
                            <li key={k} data-folder={m.folder} className={"k-list-item" + (picked.has(k) ? " picked" : "")} {...drag.source(() => loadOf(m), !canWrite || admin)}>
                              {!admin ? <input type="checkbox" className="k-check" checked={picked.has(k)} aria-label={t("servers.mods.pickNamed", { name: modName(m) })}
                                onChange={(e) => { const next = new Set(picked); if (e.target.checked) next.add(k); else next.delete(k); setPicked(next); }} /> : <span className="k-check-gap" />}
                              <Toggle checked={m.enabled} disabled={busy || (admin && m.enabled)} aria-label={t("servers.rented.mods.switch", { name: m.id })}
                                onChange={(on) => void switchOne(m, on)} />
                              <span className="k-rented-mod-name">
                                {/* the grip and the id stay on one line; a long id ends in "…" (its whole id in the title) */}
                                <span className="k-rented-mod-id">
                                  {!admin && canWrite && <span className="k-drag-grip" aria-hidden><GripVertical size={14} /></span>}
                                  <strong title={m.id}>{m.id}</strong>
                                </span>
                                {m.version && <span className="k-mono k-muted k-srv-mod-ver">{m.version}</span>}
                                {!admin && !m.folderConflict && <ServerRowUpdate mi={mi} mod={rowMod(m)} players={m.clients === "mod"} disabled={!canWrite}
                                  fallback={up && <ServerUpdateMark mark={up.mark} name={modName(m)} server={name} block={null} disabled={!canWrite}
                                    onUpdate={(v) => void addRows([{ entry: up.entry, version: v, onServer: [m], state: "newer" }])} />} />}
                                <span className="k-hint">{m.source ? t("servers.rented.mods.synced") : t("servers.rented.mods.byHand")}</span>
                                <EffectBadges skillCosts={m.effects?.skillCosts} changesCharacters={m.effects?.changesCharacters} changesCharactersIn={m.effects?.changesCharactersIn} world={m.effects?.changesWorldOnly} />
                              </span>
                              <span className="k-spacer" />
                              <Button size="s" variant="ghost" onClick={() => setRemoveMod(m.folder)} disabled={busy || admin} data-testid={`rented-remove-${m.folder}`}>{t("common.remove")}</Button>
                              <Menu label={t("servers.mods.moreFor", { name: modName(m) })} icon={<MoreHorizontal />} size="s" items={menuFor(m)} />
                            </li>
                          );
                        })}
                      </ul>
                    )}
                    <p className="k-hint">{t("servers.rented.mods.dropHint")}</p>
                  </div>
                  <PaneDrop at={drag.at} pane="server" text={t("servers.mods.dropAdd", { server: name })} />
                </div>
                <LibraryPane server={name} rows={libShown} all={libAll} total={libAll.length} loading={lib.isLoading} q={lq} onQ={setLq} picked={libPicked} onPicked={setLibPicked}
                  onAdd={(list) => void addRows(list)} onVersions={otherVersion} onShow={(l) => nav(`/?filter=${encodeURIComponent(l.entry.name)}`)} remote refused={libRefused} drag={drag} disabled={!canWrite} />
              </div>
              {status.leftovers.length > 0 && <p className="k-hint">{t("servers.rented.mods.leftovers", { count: status.leftovers.length })}</p>}
            </Card>
            <Card title={t("servers.rented.backups.title")} sub={t("servers.rented.backups.sub")}>
              {!backups.data?.length ? <p className="k-hint">{t("servers.rented.backups.none")}</p> : (
                <ul className="k-list k-rented-mods">
                  {backups.data.map((b) => (
                    <li key={b.name} className="k-list-item">
                      <span><strong>{b.title}</strong> <span className="k-hint">{b.created}</span></span>
                      <span className="k-spacer" />
                      <Button size="s" variant="ghost" data-menu-action="" data-menu-danger="" disabled={busy} onClick={() => void ask({ kind: "restore", backup: b.name })}>{t("servers.rented.backups.putBack")}</Button>
                    </li>
                  ))}
                </ul>
              )}
            </Card>
          </>
        )}
        {/* (0.2.0-dev.32.37 review) The pack code for players: its mods as read from the host, its settings read over the
            connection (read only; the launcher keeps only their game settings of enshrouded_server.json) */}
        {status && <ServerPlayersPack id={id} name={name} rented />}
        {/* (0.2.0-dev.32.37) Reset world: the game host's panel does it (the launcher writes only kiln/ and mods/ there) */}
        <WorldResetCardView reset={{ kind: "rented", name, running: false, busy: false, reset: async () => false,
          openPanel: spec?.panelUrl ? () => void rentedOpenPanel(id).catch((e) => toast.error(e)) : undefined }} />
      </div>
      {plan && <PlanReview plan={plan} busy={writing} onWrite={() => void write()} onCancel={() => void cancel()} />}
      {drop && <DropReview plan={drop} onCancel={() => setDrop(null)} onNext={() => {
        const items = drop.items;
        setLeftOut(leftOutOf(drop));
        setDrop(null);
        void actOn(id, () => dropOn(items));
      }} />}
      {version && <VersionDialog title={version.title} name={version.name} choices={version.choices} onPick={version.onPick} onClose={() => setVersion(null)} />}
      {matching && <MatchDialog id={id} server={name} onServer={mods} onClose={() => setMatching(false)} onApply={async (_, c) => (await actOn(id, () => ask({
        kind: "change", add: c.add, remove: c.remove, replaceByHand: c.addItems.some((i) => i.byHand), changesCharacters: c.addItems.some((i) => !!i.effects?.changesCharacters),
        removeOptions: { byHand: c.removals.some((m) => m.byHand), skillCosts: c.removals.some((m) => !!m.effects?.skillCosts?.length) },
      }))) === true} />}
      <AskHost />
      <DragChip at={drag.at} />
      {phase === "secret" && <SecretPrompt id={id} keyring={info.data?.keyring ?? false} onCancel={() => setPhase(status ? "ready" : "failed")}
        onDone={() => { setPhase(status ? "ready" : "reading"); qc.invalidateQueries({ queryKey: rk.info(id) }); retry?.(); }} />}
      {editing && spec && <RentedLinkDialog open={editing} onClose={() => { setEditing(false); void read(); }} editing={{ id, name, spec }} />}
      <ConfirmDanger open={!!removeMod} onClose={() => setRemoveMod(null)} title={t("servers.rented.mods.removeTitle", { folder: removeMod ?? "" })}
        message={t("servers.rented.mods.removeText")} word={removeMod ?? ""} action={t("servers.rented.mods.planRemove")} relaxable
        onConfirm={async () => {
          const f = removeMod;
          setRemoveMod(null);
          // (dev.32.25) one plan with the asks of the Mods page (a mod that changes skill costs: keep it?); the dialog
          // was the yes for a copy put there by hand
          const m = mods.find((x) => x.folder === f);
          if (m) void removeMods([m], true);
        }} />
      <ConfirmDanger open={removing} onClose={() => setRemoving(false)} title={t("servers.head.removeTitle")} message={t("servers.rented.removeText")}
        word={id} action={t("common.remove")} onConfirm={async () => {
          try {
            await api.serverRemove(id, false);
            toast.ok(t("servers.head.removed", { name }), t("servers.rented.removedNote"));
            qc.invalidateQueries({ queryKey: sk.list });
            nav("/servers");
          } catch (e) { toast.error(e, t("servers.head.notRemoved")); throw e; }
        }} />
    </div>
  );
}
