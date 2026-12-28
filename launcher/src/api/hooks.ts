// TanStack Query hooks over commands.ts. Pages use these; the shell mounts useBackendEvents()
// once so backend events refresh the right queries.
import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import { create } from "zustand";
import * as api from "./commands";
import type { Distribution, GameId, GameInstall, ModKind, ProfileId } from "./commands";
import { distributionOf } from "./distribution";
import { profileSwitched } from "./oneActivation";
import { notifyActivation } from "../shell/notices";
import { captureGameActiveEpoch, noteGameRunning, noteGameStopped, syncKnownClientGames } from "../shell/gameActive";

/** Query keys, one place. */
export const qk = {
  appInfo: ["app_info"] as const,
  settings: ["app_settings"] as const,
  games: ["game_list"] as const,
  gameStatus: (g: GameId) => ["game_status", g] as const,
  startSetup: (g: GameId) => ["game_start_get", g] as const,
  launchState: (g: GameId) => ["launch_state", g] as const,
  runtimeList: ["runtime_list"] as const,
  /** Below runtimeList: whatever reads the list again reads this again too. */
  runtimeOld: ["runtime_list", "old"] as const,
  runtimeStatus: (g: GameId) => ["runtime_status", g] as const,
  profiles: ["profile_list"] as const,
  profile: (p: ProfileId) => ["profile_get", p] as const,
  resolve: (p: ProfileId, side: api.RunSide, g: GameId | null = null) => ["profile_resolve", p, side, g] as const,
  active: (g: GameId) => ["profile_active", g] as const,
  library: (k: ModKind | null) => ["library_list", k] as const,
  configs: (t: api.ConfigTarget) => ["config_list", t] as const,
  config: (t: api.ConfigTarget, f: string) => ["config_read", t, f] as const,
  configTexts: (t: api.ConfigTarget, f: string) => ["config_texts", t, f] as const,
  nativeState: (t: api.ConfigTarget) => ["config_native_state", t] as const,
  kilnJson: (g: GameId) => ["config_kiln_read", g] as const,
  logs: (t: api.LogTarget) => ["logs_list", t] as const,
  crashes: (t: api.LogTarget) => ["logs_crash_reports", t] as const,
  saves: (g: GameId) => ["saves_list", g] as const,
  saveSlots: (g: GameId) => ["saves_slots", g] as const,
  /** Under `saves`: whatever refetches the save files refetches this too. */
  saveOldCopies: (g: GameId) => ["saves_list", g, "old"] as const,
  backupSlots: (g: GameId, b: string) => ["saves_backup_slots", g, b] as const,
  saveArchives: (g: GameId) => ["saves_archives", g] as const,
  saveArchiveSlots: (g: GameId, a: string) => ["saves_archive_slots", g, a] as const,
  profileSaves: (g: GameId) => ["saves_profile_status", g] as const,
  saveTransferSummary: (g: GameId) => ["saves_transfer_summary", g] as const,
  voxelEnvelope: (g: GameId) => ["saves_voxel_envelope", g] as const,
  backups: (g: GameId) => ["saves_backups", g] as const,
  pending: (g: GameId) => ["modpack_pending", g] as const,
  lastServer: (g: GameId) => ["last_server_get", g] as const,
  dataFolder: ["data_folder_get"] as const,
  dataFolderSize: ["data_folder_size"] as const,
  memoryNotice: (g: GameId | null, p: ProfileId | null = null) => ["memory_notice_get", g, p] as const,
};

// ---------------------------------------------------------------- selected game (persisted)

interface GameSel { gameId: GameId | null; setGameId: (id: GameId | null) => void }
export const useGameSel = create<GameSel>((set) => ({
  gameId: typeof localStorage !== "undefined" ? localStorage.getItem("kiln.gameId") : null,
  setGameId: (id) => { if (id) localStorage.setItem("kiln.gameId", id); else localStorage.removeItem("kiln.gameId"); set({ gameId: id }); },
}));

export const useAppInfo = () => useQuery({ queryKey: qk.appInfo, queryFn: api.appInfo, staleTime: Infinity, retry: false });
/** This build's distribution (api/distribution.ts): "direct" updates itself, "nexus" never does (no update UI at all).
 *  null until app_info answers: show neither the update UI nor the Nexus line then. */
export function useDistribution(): Distribution | null {
  const info = useAppInfo();
  return info.data ? distributionOf(info.data) : null;
}
/** Nexus stays hidden and idle until the backend explicitly enables this build. */
export function useNexusEnabled() {
  const info = useAppInfo();
  return info.isSuccess && info.data?.nexusEnabled === true;
}
export const useSettings = () => useQuery({ queryKey: qk.settings, queryFn: api.appSettingsGet });
export const useGames = () => useQuery({ queryKey: qk.games, queryFn: api.gameList });
/** The data folder in use (fixed until the launcher restarts; the start-up gate, shell/DataFolderGate.tsx, fills it). */
export const useDataFolder = () => useQuery({ queryKey: qk.dataFolder, queryFn: api.dataFolderGet, staleTime: Infinity, retry: false });
/** Its size, measured on its own (the path shows at once). */
export const useDataFolderSize = (enabled = true) =>
  useQuery({ queryKey: qk.dataFolderSize, queryFn: api.dataFolderSize, staleTime: 60_000, retry: false, enabled });

/** The selected client install (falls back to the default game, then the first client). */
export function useGame(): { game: GameInstall | null; games: GameInstall[]; loading: boolean; error: unknown } {
  const games = useGames();
  const settings = useSettings();
  const sel = useGameSel((s) => s.gameId);
  const list = games.data ?? [];
  const clients = list.filter((g) => g.kind === "client");
  const game = clients.find((g) => g.id === sel) ?? clients.find((g) => g.id === settings.data?.defaultGameId) ?? clients[0] ?? null;
  return { game, games: list, loading: games.isLoading, error: games.error };
}

// ---------------------------------------------------------------- polling

/** The launcher window has the focus and is shown. False while the game (or anything else) is in front: the launcher's
 *  own polls slow down then (usePoll); backend events (kiln://game, kiln://last-server) still refresh at once. */
const windowActive = () => typeof document === "undefined" || (!document.hidden && document.hasFocus());
export const useWindowActive = create<{ active: boolean }>(() => ({ active: windowActive() }));
if (typeof window !== "undefined") {
  const update = () => useWindowActive.setState({ active: windowActive() });
  window.addEventListener("focus", update);
  window.addEventListener("blur", update);
  document.addEventListener("visibilitychange", update);
}

/** A poll interval: `ms` while the window is active; no polling at all while it is minimized, hidden or unfocused
 *  (a player's report 2026-11-20: the launcher's game-folder checks every few seconds, minimized, kept a slow drive
 *  busy enough that Explorer took a minute). Backend events (kiln://game: start, stop, the game's state files, a
 *  profile written again) still refresh at once, and focusing the window again refetches what it shows
 *  (`useRefetchOnFocus`). */
export function usePoll(ms: number): number | false {
  const active = useWindowActive((s) => s.active);
  return active ? ms : false;
}

/** How often a focused window looks at the game folder (game_status, the engine and found-mod checks): the backend's
 *  events say what changes in between. */
export const GAME_POLL_MS = 30_000;

/** Mount once (the shell): the window coming back to the front refetches the queries on screen once (at most every
 *  5 s), since nothing polled while it was away. */
export function useRefetchOnFocus() {
  const qc = useQueryClient();
  useEffect(() => {
    let last = 0;
    return useWindowActive.subscribe((s, prev) => {
      if (!s.active || prev.active || Date.now() - last < 5000) return;
      last = Date.now();
      void qc.refetchQueries({ type: "active", stale: true });
    });
  }, [qc]);
}

function isNonClientGame(qc: QueryClient | null, g: GameId): boolean {
  const list = qc?.getQueryData<api.GameInstall[]>(qk.games);
  return !!list?.some((x) => x.id === g && x.kind !== "client");
}

async function fetchGameStatus(g: GameId, qc?: QueryClient): Promise<api.GameStatus> {
  const epoch = captureGameActiveEpoch(g);
  const st = await api.gameStatus(g);
  if (!isNonClientGame(qc ?? null, g)) {
    noteGameRunning(g, !!st.running, { flush: !!st.running, ifEpoch: epoch });
  }
  return st;
}

export function useGameStatus(g: GameId | null | undefined) {
  const qc = useQueryClient();
  return useQuery({ queryKey: qk.gameStatus(g ?? ""), queryFn: () => fetchGameStatus(g!, qc), enabled: !!g, refetchInterval: usePoll(GAME_POLL_MS) });
}

/** launch_state polls only while the game runs (or is not known to be stopped): kiln.log's error count grows then.
 *  A game that is not running writes none of its files, and its start, stop and state files arrive as kiln://game,
 *  which refetches this query (invalidateGame). */
export function useLaunchState(g: GameId | null | undefined) {
  const qc = useQueryClient();
  // the same game_status query, read without a timer of its own
  const running = useQuery({ queryKey: qk.gameStatus(g ?? ""), queryFn: () => fetchGameStatus(g!, qc), enabled: !!g, select: (s) => s.running,
    refetchOnMount: false, refetchOnWindowFocus: false }).data;
  const poll = usePoll(5000);
  return useQuery({ queryKey: qk.launchState(g ?? ""), queryFn: () => api.launchState(g!), enabled: !!g, refetchInterval: running === false ? false : poll });
}
/** What kiln-eml does before the game's window exists (`launch_prestart`), polled every 1.5 s while `on` (the game is
 *  starting, or runs and Kiln has not booted yet): null when nothing, or the sentence for the launch status. */
export const usePreStart = (g: GameId | null | undefined, on: boolean) =>
  useQuery({ queryKey: ["launch_prestart", g ?? ""] as const, queryFn: () => api.launchPrestart(g!), enabled: !!g && on, refetchInterval: 1500 });
/** What the start is doing (`launch_progress`), every second while `on` (a start of this launcher is pending or under
 *  way, or the game runs) and the answer is not final; a game event refetches it (invalidateGame). It keeps polling
 *  while the window is hidden or unfocused: the game takes the display exactly then. With nothing to show while the
 *  game runs (a start from Steam with a runtime that writes no progress.json) every 5 s; once final, not at all. */
export const useStartTimeline = (g: GameId | null | undefined, on: boolean, running = false) =>
  useQuery({ queryKey: ["launch_progress", g ?? ""] as const, queryFn: () => api.launchProgress(g!), enabled: !!g && on, refetchIntervalInBackground: true,
    refetchInterval: (q) => {
      const d = q.state.data;
      if (d && ["ready", "idle", "failed", "ended", "legacy"].includes(d.phase)) return false;
      return d === null && running ? 5000 : 1000;
    } });
export const useProfiles = () => useQuery({ queryKey: qk.profiles, queryFn: api.profileList });
export const useProfile = (p: ProfileId | null | undefined) => useQuery({ queryKey: qk.profile(p ?? ""), queryFn: () => api.profileGet(p!), enabled: !!p });
export const useActiveProfile = (g: GameId | null | undefined) =>
  useQuery({ queryKey: qk.active(g ?? ""), queryFn: () => api.profileActive(g!), enabled: !!g });
export const useLibrary = (kind: ModKind | null = null) => useQuery({ queryKey: qk.library(kind), queryFn: () => api.libraryList(kind) });

/** Shows `profileId` (null: no profile) as the game's active profile at once, before the activation answers: Play's
 *  name, the mouth and the Profiles list read these two queries. Await it before the command; the returned function
 *  puts the old values back when the activation fails. */
export async function showActive(qc: QueryClient, g: GameId, profileId: ProfileId | null): Promise<() => void> {
  // a refetch that started before the activation must not land on top of it
  await qc.cancelQueries({ queryKey: qk.active(g) });
  await qc.cancelQueries({ queryKey: qk.profiles });
  const before = qc.getQueryData<api.Activation | null>(qk.active(g));
  const list = qc.getQueryData<api.ProfileSummary[]>(qk.profiles);
  qc.setQueryData<api.Activation | null>(qk.active(g), profileId
    ? { generation: 0, pathMode: "z", profileJson: "", copied: 0, fingerprint: "", ...before, gameId: g, profileId, activated: new Date().toISOString() }
    : null);
  if ((before?.profileId ?? null) !== profileId) profileSwitched(g, profileId);
  if (list) {
    qc.setQueryData<api.ProfileSummary[]>(qk.profiles, list.map((p) => ({
      ...p, active: p.id === profileId ? [...p.active.filter((x) => x !== g), g] : p.active.filter((x) => x !== g),
    })));
  }
  return () => {
    qc.setQueryData(qk.active(g), before ?? null);
    if ((before?.profileId ?? null) !== profileId) profileSwitched(g, before?.profileId ?? null);
    if (list) qc.setQueryData(qk.profiles, list);
  };
}

// ---------------------------------------------------------------- the last runtime change per game

/** An install, update, rollback or uninstall started on Runtime, kept for this session so its outcome stays in view
 *  after the page is left: Runtime shows it until dismissed, Play shows a failure. */
export interface RuntimeChange {
  /** "Update to 0.2.0-dev+20261106.f1ad110", "Uninstall" */
  what: string;
  /** The bundle version it puts in (null: uninstall). */
  version: string | null;
  taskId: api.TaskId | null;
  state: "running" | "done" | "failed";
  error: api.KilnError | null;
  at: number;
}
interface RuntimeChanges { last: Record<GameId, RuntimeChange>; put: (g: GameId, c: RuntimeChange) => void; clear: (g: GameId) => void }
export const useRuntimeChanges = create<RuntimeChanges>((set, get) => ({
  last: {},
  put: (g, c) => set({ last: { ...get().last, [g]: c } }),
  clear: (g) => { const { [g]: _, ...rest } = get().last; set({ last: rest }); },
}));

/** Refetches everything about a game (after install, activation, launch). */
export function invalidateGame(qc: QueryClient, g: GameId, opts?: { skipStatus?: boolean }) {
  // the game list too: an install's id changes once Kiln is installed (path hash -> receipt id)
  // (cook_plan: which mods need a cook follows the profile in the game and the game's build)
  const keys = [
    qk.games,
    ...(opts?.skipStatus ? [] : [qk.gameStatus(g)]),
    qk.launchState(g), qk.runtimeStatus(g), qk.active(g), qk.pending(g), qk.profiles,
    qk.saves(g), qk.saveSlots(g), qk.saveArchives(g), qk.profileSaves(g), qk.saveTransferSummary(g), qk.voxelEnvelope(g), qk.backups(g),
    ["cook_plan", g], ["launch_progress", g], ["launch_crash_skips", { game: g }], ["memory_notice_get", g],
  ];
  for (const k of keys) qc.invalidateQueries({ queryKey: k });
  // Drop cached archive slot occupancy immediately on activation/save changes so RestoreArchiveModal
  // never shows or confirms against another profile's slots while refetching.
  void qc.resetQueries({ queryKey: ["saves_archive_slots", g] });
  // Native compatibility follows this game's installed runtime, which an install or rollback can change without
  // changing its id. Keep other games' and unbound previews separate (the game is last in qk.resolve).
  qc.invalidateQueries({ queryKey: ["profile_resolve"], predicate: (q) => q.queryKey[3] === g });
}

/** Narrow invalidation for boot state-file events (boot.json, mods.json, native.json): avoids invalidating saves,
 *  backups, archives, profiles and the game list up to 4x in rapid succession during a single game boot. */
function invalidateBootFiles(qc: QueryClient, g: GameId, skipStatus: boolean) {
  const keys = [
    ...(skipStatus ? [] : [qk.gameStatus(g)]),
    qk.launchState(g),
    qk.runtimeStatus(g),
    ["launch_progress", g],
    ["launch_crash_skips", { game: g }],
  ];
  for (const k of keys) qc.invalidateQueries({ queryKey: k });
}

/** Stores a complete status read that did not come from the query itself (a backend event, a direct call). It replaces
 *  an older poll still in flight, and clears that poll's failure: setQueryData alone keeps `failureReason`, so a page
 *  that asks whether the last read failed (shell/partialMode.ts featureRead) would go on showing the old error.
 *  Nothing says whether this status or the poll it replaces looked later (events are delivered after they are computed),
 *  so a replaced poll is read again: a newer status, or a failure that is still there, shows after all. */
export function acceptStatus(qc: QueryClient, queryKey: readonly ["game_status" | "server_status", string], status: api.GameStatus | api.ServerStatus) {
  const query = qc.getQueryCache().find({ queryKey });
  const reading = !!query && query.state.fetchStatus !== "idle";
  if (reading) void query.cancel({ revert: true });
  qc.setQueryData(queryKey, status);
  if (query?.state.fetchFailureCount) query.setState({ fetchFailureCount: 0, fetchFailureReason: null });
  if (reading) void qc.invalidateQueries({ queryKey, exact: true });
}

/** Mount once (the shell): backend events refresh queries. */
export function useBackendEvents() {
  const qc = useQueryClient();
  useRefetchOnFocus();
  const games = useGames();
  // Seed running status for all known client installs (including non-selected installs already running at startup),
  // prune removed installs, and ignore non-client (dedicated server) installs in the active-game tracker (KR-PQ84).
  useEffect(() => {
    if (!games.isSuccess) return;
    const clientIds = games.data.filter((g) => g.kind === "client").map((g) => g.id);
    const nonClientIds = games.data.filter((g) => g.kind !== "client").map((g) => g.id);
    syncKnownClientGames(clientIds, nonClientIds);
    for (const gid of clientIds) {
      void qc.ensureQueryData({
        queryKey: qk.gameStatus(gid),
        queryFn: () => fetchGameStatus(gid, qc),
        staleTime: 5_000,
      }).catch(() => {});
    }
  }, [games.isSuccess, games.data, qc]);
  useEffect(() => {
    const offs: (() => void)[] = [];
    let live = true;
    const add = (p: Promise<() => void>) => p.then((f) => (live ? offs.push(f) : f()));
    add(api.onKilnEvent("kiln://game", (e) => {
      if (!isNonClientGame(qc, e.gameId)) {
        if (e.kind === "started") {
          noteGameRunning(e.gameId, true, { flush: true });
        } else if (e.kind === "stopped") {
          noteGameStopped(e.gameId);
        } else if (e.status) {
          noteGameRunning(e.gameId, !!e.status.running, { flush: !!e.status.running });
        } else if (e.kind === "progress" && e.pid != null) {
          noteGameRunning(e.gameId, true, { flush: true });
        }
      }
      // the running game wrote progress.json: the start is looked at again, also when the window had stopped following
      // it (a decision such as No Kiln is then re-checked against what Kiln says); nothing else is refetched
      if (e.kind === "progress") {
        void qc.fetchQuery({ queryKey: ["launch_progress", e.gameId], queryFn: () => api.launchProgress(e.gameId), staleTime: 0 }).catch(() => {});
        return;
      }
      if (e.kind === "stopped") {
        qc.setQueryData(["launch_progress", e.gameId], null);
        qc.setQueryData<api.BootState | undefined>(qk.launchState(e.gameId), (old) => (old ? { ...old, preferSystem32: null } : old));
      } else if (e.kind === "started") {
        qc.setQueryData<api.StartTimeline | null | undefined>(["launch_progress", e.gameId], (old) => (old?.preferSystem32 ? null : old));
        qc.setQueryData<api.BootState | undefined>(qk.launchState(e.gameId), (old) => (old?.preferSystem32 ? { ...old, preferSystem32: null } : old));
      }
      if (e.status) acceptStatus(qc, qk.gameStatus(e.gameId), e.status);
      // An event's own status spares the game_status refetch only where the active-game tracker took that status as
      // is. "started" and "stopped" mark the game running or stopped whatever their status says, and a late one (a
      // "started" after the game already stopped) is corrected by the refetch's fetchGameStatus (KR-PQ84): they keep it.
      const statusIsTaken = !!e.status && e.kind !== "started" && e.kind !== "stopped";
      if (e.kind === "boot" || e.kind === "mods" || e.kind === "native") {
        invalidateBootFiles(qc, e.gameId, statusIsTaken);
      } else {
        invalidateGame(qc, e.gameId, { skipStatus: statusIsTaken });
      }
    }));
    add(api.onKilnEvent("kiln://last-server", (e) => {
      qc.invalidateQueries({ queryKey: qk.pending(e.gameId) });
      qc.invalidateQueries({ queryKey: qk.lastServer(e.gameId) });
    }));
    // a profile written again after an edit, a change outside the launcher or at start-up: what it kept in the game
    // folder waits in the backend until taken here, so a re-apply before this listener existed is shown too, once
    const take = () => api.activationNotices().then((list) => list.forEach((a) => { notifyActivation(a); invalidateGame(qc, a.gameId); })).catch(() => {});
    add(api.onKilnEvent("kiln://activation", () => void take()).then((off) => { void take(); return off; }));
    return () => { live = false; offs.forEach((f) => f()); };
  }, [qc]);
}
