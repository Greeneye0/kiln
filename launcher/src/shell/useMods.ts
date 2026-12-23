// The main list's data and edits (shell/mods.ts builds the rows): the Library of every kind, the loaded profile and its
// client preview, the game folder's mods, the last start's failures, and the switches, which edit the loaded profile
// through its save queue (pages/profiles/useProfileEdit.ts). The backend writes the game's profile.json again after each
// save where the profile is loaded (profile_save), so the next Play, and Steam's own Play button, use it.
import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo, useRef } from "react";
import * as api from "../api/commands";
import type { GameInstall, ModSet, Profile } from "../api/commands";
import { qk, useActiveProfile, useGameStatus, useLaunchState, useLibrary, useProfiles } from "../api/hooks";
import { onProfileSwitch } from "../api/oneActivation";
import { engineStatusKey } from "../components/EngineStatus";
import { useFound } from "../pages/profiles/GameFolder";
import { profileQueueState, useProfileEdit, watchProfileEdits, type Edit } from "../pages/profiles/useProfileEdit";
import {
  applyBulk, buildRows, bulkPlan, changeKey, countLine, crossEngineNames, defaultVersion, displayRows,
  enabledSettingsLeftBehind, hasCompanionOptOut, isCompanionOptedOut, keepModSet, restoreOptOuts, restorePlan, revertBulk,
  setCompanionOptOut, switchOffCompanionMessage,
  type BulkChange, type BulkPlan, type CompanionPair, type ModRow, type ModSetAction, type OptOutChange,
} from "./mods";
import { offerGreeneye } from "./greeneye";
import { useRetained } from "./notices";
import { toast } from "../ui";
import { t, useT } from "../i18n";

/** The profile a player gets when they never made one (kiln_manage::quick::DEFAULT_PROFILE). Loaded, the main screen
 *  does not name it. */
export const DEFAULT_PROFILE = "My mods";
export const isDefaultProfile = (p: { id: string; name: string } | null | undefined) => !!p && (p.id === "my-mods" || p.name === DEFAULT_PROFILE);

/** What a bulk switch ("All on", "All off", the selection's, a restore of a mod set) did, for its Undo. Every later edit of the profile, from any page, reaches the record
 *  through the shared save queue (useProfileEdit's watchers): the mods it changed are `touched`, and the Undo leaves
 *  them as they are. A copy the queue did not save itself (another window, a refetch with news) or a failed save ends
 *  the Undo; so does another profile being loaded, and the backend's copy is read before it writes. */
export interface BulkUndo {
  /** The game whose list made it (null: none). */
  gameId: string | null;
  profileId: string;
  profileName: string;
  created: string;
  changes: BulkChange[];
  optOuts?: OptOutChange[];
  /** The action's own edit (not a touch). */
  edit: Edit;
  touched: Set<string>;
  /** Why the Undo cannot run any more (a failed save, a change from elsewhere, another profile loaded, done already). */
  over: string | null;
}
const undos = new Set<BulkUndo>();
const companionToasts = new Map<BulkUndo, number>();
export function forgetBulkUndo(rec: BulkUndo): void {
  undos.delete(rec);
  const tid = companionToasts.get(rec);
  if (tid !== undefined) {
    companionToasts.delete(rec);
    toast.dismiss(tid);
  }
}
watchProfileEdits({
  onEdit: (profileId, changed, edit) => {
    for (const rec of [...undos]) {
      if (rec.over || rec.profileId !== profileId || edit === rec.edit) continue;
      changed.forEach((k) => rec.touched.add(k));
      if (rec.changes.length > 0 && rec.changes.every((c) => rec.touched.has(changeKey(c)))) {
        if (companionOff?.rec === rec) {
          undos.delete(rec);
          setCompanionOff(null);
        }
        const tid = companionToasts.get(rec);
        if (tid !== undefined) {
          companionToasts.delete(rec);
          undos.delete(rec);
          toast.dismiss(tid);
        }
      }
    }
  },
  onOutside: (profileId) => {
    for (const rec of [...undos]) if (!rec.over && rec.profileId === profileId) {
      rec.over = t("shell.useMods.changedElsewhere", { name: rec.profileName });
      forgetBulkUndo(rec);
      if (companionOff?.rec === rec) setCompanionOff(null);
    }
  },
});
// Another profile loaded in the game ends its Undo, list open or not, also when the first profile is loaded again
// before the Undo is pressed (and while the Undo waits for a save). The same profile's activation keeps it.
onProfileSwitch((gameId, profileId) => {
  for (const rec of [...undos]) {
    if (rec.over || rec.gameId !== gameId || (profileId !== undefined && rec.profileId === profileId)) continue;
    rec.over = t("shell.useMods.notLoadedNow", { name: rec.profileName });
    forgetBulkUndo(rec);
  }
});

export type UndoResult = { ok: true; kept: number } | { ok: false; why: string };

/** One gameplay mod and its declared settings companions watched after switching gameplay off. */
export interface CompanionWatchPair {
  gameplayKey: string;
  settingsKeys: string[];
}

export function companionWatchPairs(pairs: readonly CompanionPair[]): CompanionWatchPair[] {
  return pairs.map((p) => ({
    gameplayKey: p.gameplay.key,
    settingsKeys: p.settings.map((s) => s.key),
  }));
}

/** Actionable notice shown after switching a gameplay mod off while declared settings stay enabled. */
export interface CompanionOffNotice {
  rec: BulkUndo;
  title: string;
  detail: string;
  pairs: CompanionWatchPair[];
}
let companionOff: CompanionOffNotice | null = null;
const companionOffSubs = new Set<() => void>();
export function getCompanionOff(): CompanionOffNotice | null { return companionOff; }
export function setCompanionOff(next: CompanionOffNotice | null): void {
  companionOff = next;
  companionOffSubs.forEach((f) => f());
}
export function subscribeCompanionOff(f: () => void): () => void {
  companionOffSubs.add(f);
  return () => { companionOffSubs.delete(f); };
}
export function companionOffStillApplies(
  notice: Pick<CompanionOffNotice, "pairs"> | readonly CompanionWatchPair[],
  rows: readonly ModRow[],
): boolean {
  const pairs: readonly CompanionWatchPair[] = "pairs" in notice ? notice.pairs : notice;
  return pairs.some(({ gameplayKey, settingsKeys }) => {
    const g = rows.find((r) => r.key === gameplayKey);
    if (!g || g.on) return false;
    return settingsKeys.some((sk) => {
      const s = rows.find((r) => r.key === sk);
      return !!s && s.on && s.settingsFor === gameplayKey;
    });
  });
}
onProfileSwitch((gameId, profileId) => {
  if (companionOff && companionOff.rec.gameId === gameId && (profileId === undefined || companionOff.rec.profileId !== profileId)) {
    forgetBulkUndo(companionOff.rec);
    setCompanionOff(null);
  }
});

export interface UseModsOptions {
  /** "inline": MainList renders the single-toggle companion-off strip above the list.
   *  "toast" (default): Deck and Load Order show a persistent actionable notice dialog/toast. */
  companionOffMode?: "inline" | "toast";
}

export function useMods(game: GameInstall | null, opts?: UseModsOptions) {
  const qc = useQueryClient();
  const gameId = game?.id ?? null;
  const status = useGameStatus(gameId);
  const installed = !!status.data?.runtime.installed;
  const active = useActiveProfile(gameId);
  const profiles = useProfiles();
  const pid = active.data?.profileId ?? null;
  const edit = useProfileEdit(pid ?? "");
  const lib = useLibrary(null);
  const profile = pid && edit.profile?.id === pid ? edit.profile : null;
  const preview = useQuery({ queryKey: qk.resolve(pid ?? "", "client", gameId), queryFn: () => api.profileResolve(pid!, "client", gameId), enabled: !!pid && !!gameId });
  const found = useFound(installed ? gameId : null, pid);
  const launch = useLaunchState(gameId);
  const hasXhl = (lib.data ?? []).some((e) => e.kind === "xhl");
  // EMF mods: kiln/state/emf.json says what kiln-emf decided at the last start (a mod it rejected)
  const hasEmf = (lib.data ?? []).some((e) => e.kind === "emf") || !!profile?.mods.emf?.length;
  // Greeneye mods switched on: the greeneye row says whether GreenEye support is turned off in Runtime
  const hasGreeneye = !!profile?.mods.greeneye?.some((m) => m.enabled);
  const engines = useQuery({ queryKey: engineStatusKey(gameId ?? ""), queryFn: () => api.engineStatus(gameId!), enabled: !!gameId && installed && (hasXhl || hasEmf || hasGreeneye) });
  const xhl = engines.data?.find((s) => s.kind === "xhl")?.prerequisite;
  const engineGreeneye = engines.data?.find((s) => s.kind === "greeneye")?.prerequisite;
  const greeneye = status.data?.runtime.greeneye ?? (!status.data ? engineGreeneye?.greeneye : undefined);
  const greeneyeOff = !status.data && !greeneye && engineGreeneye?.available === false;
  const emfState = engines.data?.find((s) => s.kind === "emf")?.state ?? null;
  // a new start wrote boot.json: read the engines' state files again (kiln-emf writes emf.json in the same run)
  const bootWritten = launch.data?.boot?.written;
  const refetchEngines = engines.refetch;
  const enginesOn = !!gameId && installed && hasEmf;
  useEffect(() => { if (bootWritten && enginesOn) void refetchEngines(); }, [bootWritten, enginesOn, refetchEngines]);
  // mods made before the game's current update (mod_age, 0.2.0-dev.32.17): read again when the Library contents, the
  // game folder's mods or the game's build change (not merely when library_list refetches identical data)
  const libSig = useMemo(
    () => (lib.data ?? []).map((e) => `${e.kind}/${e.id}@${e.versions.map((v) => v.hash).join(",")}`).join("|"),
    [lib.data],
  );
  const foundRefs = useMemo(() => (found.data?.mods ?? []).map((m) => ({ kind: m.kind, path: m.path })), [found.data]);
  // game-folder mods' own art: a refreshed found list keeps the art it has until the new batch is read (no flash to
  // emblems); never another game's art, whose folders may have the same paths
  const icons = useQuery({
    queryKey: ["found_icons", gameId, pid, foundRefs],
    queryFn: () => api.foundIcons(gameId!, pid!),
    enabled: !!gameId && !!pid && installed && foundRefs.length > 0,
    staleTime: 30_000, retry: false,
    placeholderData: (previous, query) => (query?.queryKey[1] === gameId ? keepPreviousData(previous) : undefined),
  });
  const age = useQuery({
    queryKey: ["mod_age", gameId, libSig, foundRefs, status.data?.steamBuild ?? null, status.data?.build?.sha256 ?? null],
    queryFn: () => api.modAge(gameId!, foundRefs), enabled: !!gameId && !!lib.data,
  });
  const retained = useRetained((s) => (gameId ? s.byGame[gameId] : undefined));
  const kiln = installed ? status.data?.runtime.receipt?.runtime.version ?? null : null;
  const lang = useT(); // (changes with the language: the rows carry sentences)
  // an unreadable Library is said as such: never rows that call every mod gone (the profile's entries without it)
  const rows = useMemo(() => lib.error ? [] : buildRows({
    library: lib.data ?? [], profile, preview: preview.data ?? null, found: found.data?.mods ?? [], loaders: found.data?.loaders, foundIcons: icons.data, launch: launch.data ?? null,
    retained: retained ?? [], xhlHost: xhl ? xhl.available : null, greeneye, greeneyeOff, emfState, age: age.data ?? null, kiln,
  }), [lib.error, lib.data, profile, preview.data, found.data, icons.data, launch.data, retained, xhl, greeneye, greeneyeOff, emfState, age.data, kiln, lang]);
  const visibleRows = useMemo(() => displayRows(rows), [rows]);
  const count = useMemo(() => countLine(rows), [rows]);
  const summary = profiles.data?.find((p) => p.id === pid) ?? null;

  // Offer after the save succeeds. A toggle, a pair or a bulk plan each produces exactly one batch.
  const offer = (changes: BulkChange[]) => {
    if (!game) return;
    const ids = changes.filter((c) => c.kind === "greeneye" && c.after.enabled && !c.before?.enabled).map((c) => c.after.id);
    if (!ids.length) return;
    void edit.flush().then((ok) => {
      if (!ok || !profile) return;
      const saved = qc.getQueryData<Profile>(qk.profile(profile.id));
      const items = rows.filter((r) => r.kind === "greeneye" && ids.includes(r.id) && saved?.mods.greeneye?.some((m) => m.enabled && m.id === r.id));
      void offerGreeneye(qc, game, items.map((r) => ({ kind: "greeneye", id: r.id, name: r.name })));
    });
  };
  const switchOn = (r: ModRow, plan: BulkPlan = bulkPlan([r], true, profile)) => {
    if (!plan.change.length && !plan.optOuts?.length) return;
    edit.update((p) => applyBulk(p, plan.change, plan.optOuts));
    offer(plan.change);
  };

  /** Explicitly toggles a paired settings companion on or off (independent opt-out/opt-in).
   *  Never leaves the companion active while its gameplay mod is switched off. */
  const toggleCompanion = (gameplay: ModRow, companion: ModRow, on: boolean) => {
    if (!profile || !companion.kind || companion.found) return;
    const compKind = companion.kind;
    if (!on) {
      edit.update((p) => {
        if ((p.mods[compKind] ?? []).some((m) => m.id === companion.id)) {
          p.mods[compKind] = (p.mods[compKind] ?? []).map((m) => (m.id === companion.id ? { ...m, enabled: false } : m));
        }
        setCompanionOptOut(p, companion.key, true);
      });
      return;
    }
    edit.update((p) => {
      setCompanionOptOut(p, companion.key, false);
      const gameEntry = gameplay.kind ? (p.mods[gameplay.kind] ?? []).find((m) => m.id === gameplay.id) : undefined;
      const list = p.mods[compKind] ?? [];
      const idx = list.findIndex((m) => m.id === companion.id);
      if (gameEntry?.enabled) {
        if (idx >= 0) {
          list[idx] = { ...list[idx], enabled: true };
          p.mods[compKind] = list;
        } else {
          const v = defaultVersion(companion.lib);
          if (v) p.mods[compKind] = [...list, { id: companion.id, version: v.version, hash: v.hash, enabled: true }];
        }
      } else if (idx < 0 && gameEntry) {
        // Gameplay is already listed in the profile (disabled): add companion disabled so turning gameplay on enables both.
        // When gameplay is not in the profile at all, clearing opt-out alone keeps them paired without creating an orphan.
        const v = defaultVersion(companion.lib);
        if (v) p.mods[compKind] = [...list, { id: companion.id, version: v.version, hash: v.hash, enabled: false }];
      }
    });
  };

  /** On: in the loaded profile and enabled. Switching on a mod the profile lacks adds the Library's newest version;
   *  switching off keeps the entry, disabled, so its version, order and settings stay. Paired entries toggle together. */
  const toggle = (r: ModRow, on: boolean) => {
    if (!profile || !r.kind || r.found) return;
    if (r.pairedInto) {
      const gameplay = rows.find((x) => x.key === r.pairedInto);
      if (gameplay) {
        if (!on || gameplay.on) {
          toggleCompanion(gameplay, r, on);
          return;
        }
        // Enabling a paired companion directly (e.g. from Load Order) while gameplay is off enables both together.
        const keyLower = r.key.trim().toLowerCase();
        const gPlan = bulkPlan([gameplay], true, {
          companionOptOuts: (profile.companionOptOuts ?? []).filter((k) => k.trim().toLowerCase() !== keyLower),
        });
        if (!gPlan.change.some((c) => changeKey(c) === gameplay.key)) return;
        const changes = gPlan.change.map((c) => (changeKey(c) === r.key ? { ...c, companion: false } : c));
        if (!changes.some((c) => changeKey(c) === r.key)) {
          if (r.entry) changes.push({ kind: r.kind, before: r.entry, after: { ...r.entry, enabled: true } });
          else {
            const cv = defaultVersion(r.lib);
            if (cv) changes.push({ kind: r.kind, before: null, after: { id: r.id, version: cv.version, hash: cv.hash, enabled: true } });
          }
        }
        edit.update((p) => {
          setCompanionOptOut(p, r.key, false);
          applyBulk(p, changes);
        });
        offer(changes);
        return;
      }
    }
    if (on) { switchOn(r); return; }
    if (!r.entry) return;
    const plan = bulkPlan([r], false, profile);
    if (!plan.change.length && !plan.optOuts?.length) return;
    const switchedOff = rows.filter((x) => plan.change.some((c) => !c.after.enabled && changeKey(c) === x.key));
    const pairs = r.on ? enabledSettingsLeftBehind(switchedOff, rows) : [];
    if (!pairs.length) {
      edit.update((p) => applyBulk(p, plan.change, plan.optOuts));
      return;
    }
    const change: Edit = (p) => { applyBulk(p, plan.change, plan.optOuts); };
    edit.update(change);
    const rec: BulkUndo = {
      gameId, profileId: profile.id, profileName: profile.name, created: profile.created,
      changes: plan.change, optOuts: plan.optOuts, edit: change, touched: new Set(), over: null,
    };
    undos.add(rec);
    const shared = crossEngineNames(rows);
    const { title, detail } = switchOffCompanionMessage(pairs, shared);
    if (opts?.companionOffMode === "inline") {
      if (companionOff) forgetBulkUndo(companionOff.rec);
      setCompanionOff({
        rec,
        title,
        detail,
        pairs: companionWatchPairs(pairs),
      });
    } else {
      const tid = toast.info(title, detail, {
        ms: 0,
        actions: [{ label: t("companions.turnBackOn"), onClick: () => void restoreCompanionToast(rec) }],
        onClosed: () => { companionToasts.delete(rec); },
      });
      companionToasts.set(rec, tid);
    }
  };
  /** Another Library version: a mod in the profile keeps its switch; one the profile lacks goes in with it, on. */
  const setVersion = (r: ModRow, version: string, hash: string) => {
    if (!profile || !r.kind || r.found) return;
    const kind = r.kind;
    if (r.pairedInto) {
      const gameplay = rows.find((x) => x.key === r.pairedInto);
      const gv = gameplay && !gameplay.entry && gameplay.kind ? defaultVersion(gameplay.lib) : undefined;
      edit.update((p) => {
        const compList = p.mods[kind] ?? [];
        const compIdx = compList.findIndex((m) => m.id === r.id);
        if (compIdx >= 0) {
          p.mods[kind] = compList.map((m, i) => (i === compIdx ? { ...m, version, hash } : m));
          return;
        }
        const gKind = gameplay?.kind;
        const gList = gKind ? (p.mods[gKind] ?? []) : [];
        const gameEntry = gKind ? gList.find((m) => m.id === gameplay!.id) : undefined;
        if (gameEntry) {
          setCompanionOptOut(p, r.key, false);
          p.mods[kind] = [...compList, { id: r.id, version, hash, enabled: gameEntry.enabled }];
          return;
        }
        if (gameplay && gKind) {
          const pickedGv = defaultVersion(gameplay.lib);
          if (!pickedGv) return;
          setCompanionOptOut(p, r.key, false);
          p.mods[gKind] = [...gList, { id: gameplay.id, version: pickedGv.version, hash: pickedGv.hash, enabled: true }];
          p.mods[kind] = [...compList, { id: r.id, version, hash, enabled: true }];
        }
      });
      if (!r.entry && gameplay?.kind === "greeneye" && gv) {
        offer([{ kind: "greeneye", before: null, after: { id: gameplay.id, version: gv.version, hash: gv.hash, enabled: true } }]);
      }
      return;
    }
    if (!r.entry) {
      const other = r.lib?.versions.find((v) => v.version === version && v.hash === hash)?.companion;
      const changes: BulkChange[] = [{ kind, before: null, after: { id: r.id, version, hash, enabled: true } }];
      const optOuts: OptOutChange[] = hasCompanionOptOut(profile.companionOptOuts, r.key) ? [{ key: r.key, before: true, after: false }] : [];
      const otherKey = other ? `${other.kind}/${other.id}` : null;
      const otherOptedOut = !!otherKey && (
        hasCompanionOptOut(profile.companionOptOuts, otherKey)
        || (r.pairedCompanion?.key === otherKey && isCompanionOptedOut(profile, r, r.pairedCompanion))
      );
      if (other && !otherOptedOut && !profile.mods[other.kind]?.some((m) => m.id === other.id)) {
        const { kind, id, version, hash } = other;
        changes.push({ kind, before: null, after: { id, version, hash, enabled: true }, companion: true });
      }
      switchOn(r, { change: changes, left: [], ...(optOuts.length ? { optOuts } : {}) });
      return;
    }
    edit.update((p) => { p.mods[kind] = (p.mods[kind] ?? []).map((m) => (m.id === r.id ? { ...m, version, hash } : m)); });
  };
  /** Out of the loaded profile (the Library keeps it). */
  const drop = (r: ModRow) => {
    if (!r.kind) return;
    const kind = r.kind;
    edit.update((p) => {
      const list = p.mods[kind];
      if (list?.some((m) => m.id === r.id)) p.mods[kind] = list.filter((m) => m.id !== r.id);
      setCompanionOptOut(p, r.key, false);
    });
  };
  /** Out of the loaded profile in one save (e.g. a paired gameplay mod and its settings companion). */
  const dropMany = (targets: readonly ModRow[]) => {
    if (!targets.length) return;
    edit.update((p) => {
      for (const r of targets) {
        if (!r.kind) continue;
        const list = p.mods[r.kind];
        if (list?.some((m) => m.id === r.id)) p.mods[r.kind] = list.filter((m) => m.id !== r.id);
        setCompanionOptOut(p, r.key, false);
      }
    });
  };
  /** A bulk switch: every change of `plan` as one edit (one save of the profile), which keeps the set it starts from as
   *  the profile's newest mod set (keepModSet: "Restore the mod set from before …"). */
  const applyPlan = (plan: BulkPlan, what: ModSetAction): BulkUndo | null => {
    if (!profile || (!plan.change.length && !plan.optOuts?.length)) return null;
    const at = new Date().toISOString();
    const change: Edit = (p) => { keepModSet(p, what, at); applyBulk(p, plan.change, plan.optOuts); };
    edit.update(change);
    offer(plan.change);
    const rec: BulkUndo = {
      gameId, profileId: profile.id, profileName: profile.name, created: profile.created,
      changes: plan.change, optOuts: plan.optOuts, edit: change, touched: new Set(), over: null,
    };
    undos.add(rec);
    return rec;
  };
  /** "All on" / "All off" over `shown` (scope: what `shown` is), and the selection's Switch on / Switch off. */
  const setAll = (shown: ModRow[], on: boolean, scope: ModSetAction["scope"] = "all"): { plan: BulkPlan; undo: BulkUndo | null; companionOff: CompanionPair[] } | null => {
    if (!profile) return null;
    const plan = bulkPlan(shown, on, profile);
    const switchedOff = on ? [] : rows.filter((r) => plan.change.some((c) => !c.after.enabled && changeKey(c) === r.key));
    const leftBehind = on ? [] : enabledSettingsLeftBehind(switchedOff, rows);
    const undo = applyPlan(plan, { action: on ? "on" : "off", scope, count: plan.change.filter((c) => !c.companion).length || plan.change.length });
    if (undo && companionOff?.rec.profileId === profile.id && companionOff.rec.gameId === gameId) {
      forgetBulkUndo(companionOff.rec);
      setCompanionOff(null);
    }
    return { plan, undo, companionOff: leftBehind };
  };
  /** "Restore the mod set from before …": the profile as `set` had it (restorePlan), as a bulk switch of its own. */
  const restoreSet = (set: ModSet): { plan: BulkPlan & { gone: number }; undo: BulkUndo | null } | null => {
    if (!profile) return null;
    const plan = restorePlan(profile, set);
    // (kiln#317) never an opt-out key for a companion found in the game folder
    const optOuts = restoreOptOuts(visibleRows, profile, set);
    if (optOuts.length) plan.optOuts = optOuts;
    const undo = applyPlan(plan, { action: "restore", scope: "all", count: plan.change.length });
    if (undo && companionOff?.rec.profileId === profile.id && companionOff.rec.gameId === gameId) {
      forgetBulkUndo(companionOff.rec);
      setCompanionOff(null);
    }
    return { plan, undo };
  };
  /** Undoes a bulk switch's changes in one save, from the list as it is now (call it on the mounted list's useMods).
   *  Leaves the mods touched since; waits for a save still running (the switch's own, often), then refuses when another
   *  profile is loaded, that save failed, or the profile changed elsewhere: the backend's copy must be the one the
   *  queue saved last. */
  const undoAll = async (rec: BulkUndo): Promise<UndoResult> => {
    const no = (why: string): UndoResult => ({ ok: false, why });
    if (rec.over) return no(rec.over);
    if (pid !== rec.profileId || !profile) return no(t("shell.useMods.notLoadedNow", { name: rec.profileName }));
    if (!profileQueueState(rec.profileId).idle || edit.saving) {
      // a failed save also ends the record as "changed elsewhere" (the queue's onOutside): say what happened
      if (!(await edit.flush())) return no(t("shell.useMods.saveFailed"));
    }
    if (rec.over) return no(rec.over);
    let disk: Profile;
    try { disk = await api.profileGet(rec.profileId); } catch (e) { return no(api.toKilnError(e).message); }
    if (rec.over) return no(rec.over);
    const now = profileQueueState(rec.profileId);
    if (!now.idle) return no(t("shell.useMods.stillSaving"));
    if (disk.created !== rec.created || disk.generation !== now.generation) {
      rec.over = t("shell.useMods.changedElsewhere", { name: rec.profileName });
      undos.delete(rec);
      void qc.invalidateQueries({ queryKey: qk.profile(rec.profileId) });
      return no(rec.over);
    }
    rec.over = t("shell.useMods.undoneAlready");
    undos.delete(rec);
    const kept = rec.changes.filter((c) => rec.touched.has(changeKey(c))).length;
    edit.update((p) => { revertBulk(p, rec.changes, rec.touched, rec.optOuts); });
    return { ok: true, kept };
  };
  const liveUndo = useRef(undoAll);
  liveUndo.current = undoAll;
  const restoreCompanionToast = async (rec: BulkUndo) => {
    const res = await liveUndo.current(rec);
    if (!res.ok) toast.info(t("mods.list.cantUndo"), t("mods.list.cantUndoDetail", { why: `${res.why[0].toUpperCase()}${res.why.slice(1)}` }));
    else if (res.kept) toast.info(t("mods.list.undoKept"), t("mods.list.undoKeptDetail", { count: res.kept }));
  };

  const loading = lib.isLoading || active.isLoading || (!!pid && !profile && edit.query.isLoading);
  return {
    rows, displayRows: visibleRows, count, profile, profileId: pid, summary, installed, loading, edit,
    toggle, toggleCompanion, setVersion, drop, dropMany, setAll, restoreSet, undoAll,
    error: lib.error ?? edit.query.error ?? null, found, preview,
  };
}
