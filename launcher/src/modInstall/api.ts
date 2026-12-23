// Installing mod updates: types and wrappers of the mod_updates_* commands (src-tauri/src/commands/mod_updates.rs;
// kiln_manage::updates::{apply, before, choice, auto, history}; docs/kiln/launcher/contracts.md section 9). Direct
// builds only. The browser mock answers from ./mock.ts.
import { invoke as tauriInvoke } from "@tauri-apps/api/core";
import { isTauri, loadMock, toKilnError, type GameId, type KilnError, type LibraryRef, type ModKind, type ProfileId, type ServerId, type TaskId } from "../api/commands";

export const NEWS_EVENT = "kiln://mod-updates-news";

export type Why = "not-checked" | "not-newer" | "no-checksum" | "needs-newer-kiln" | "not-premium" | "pinned" | "stays" | "undone" | "unavailable"
  | "needs-stop" | "by-hand" | "asks-first";
export type Fit = "compatible" | "incompatible" | "unknown";
export type ChoiceName = "automatic" | "ask" | "stay";

export interface Offer { kind: ModKind; id: string; name: string; from: LibraryRef; version: string; pageUrl: string | null }
export interface Blocked {
  kind: ModKind; id: string; name: string; version: string | null; why: Why; message: string; api: string | null; pageUrl: string | null;
  /** The versions of Kiln it asks for, when the game's Kiln is too old for them. */
  needsKiln?: string;
  /** With `api` or `needsKiln`: where a Kiln that new can be had; null: nowhere yet. */
  kiln?: "game" | "launcher" | null;
}
export interface PlanMod {
  kind: ModKind; id: string; name: string; from: LibraryRef; version: string;
  source: { provider: "github" | "nexus" | "crucible" | "library"; packName?: string };
  fit: Fit; side: "server" | "client" | "both" | null; sharedWithServer: boolean; published: string | null; size: number | null;
  dataTooBig: boolean; confirmed: boolean; pageUrl: string | null;
  /** What its author wrote about this version: plain text, at most 20,000 characters. */
  notes: string | null;
}
export interface Group { id: string; mods: PlanMod[] }
export interface Plan {
  profile: ProfileId; groups: Group[]; blocked: Blocked[]; running: GameId | null; serverBound: boolean; keepsNone: boolean; downloadBytes: number;
  /** A server's plan: how it would go in. */
  live?: Reach;
}
export interface ReadyMod { kind: ModKind; id: string; name: string; from: LibraryRef | null; to: LibraryRef; switchOn: boolean }
export interface Ready { profile: ProfileId; created: string; group: string; mods: ReadyMod[]; notes: string[] }
/** `mods`: the keys of its mods. A question (`conflict`) is about the one mod `error.detail.mod`. `kiln`: it needs a
 *  newer Kiln (`api`, or `error.detail.needsKiln`), and where that can be had; null: nowhere yet. */
export interface Failed { group: string; names: string[]; mods: string[]; error: KilnError; api: string | null; kiln?: "game" | "launcher" | null }
export interface Switched { profile: ProfileId; group: string; mods: ReadyMod[]; notes: string[]; notActivated: string[]; history: number }
export type Outcome =
  | ({ state: "updated" } & Switched)
  | ({ state: "waiting" } & Ready)
  | ({ state: "failed" } & Failed);
/** Downloaded, and waiting for a yes: it would change `brings`, mods (keys) the player did not choose. */
export type Ask = Ready & { brings: string[]; joins?: JoinAsk[] };
/** `handOver` and `live`: a server's (a rented one gets its downloads through its own page's plan). */
export interface UpdateResult { outcomes: Outcome[]; asks: Ask[]; handOver?: Ready[]; live?: Reach }
/** What happened without a click and was not told yet; each once. */
export interface News { notes: string[]; applied: Outcome[] }

export interface HistoryEntry {
  id: number; at: string; profile: ProfileId; names: string[];
  changes: { kind: ModKind; id: string; from: LibraryRef; to: LibraryRef }[];
  added: LibraryRef[]; undone: boolean;
  /** What the player has to know about it beside the versions (an entry of an older Kiln: none). */
  notes: string[];
  /** A server's entry: what became of it. */
  server?: Pick<ServerEntry, "state" | "how" | "problems" | "automatic" | "backOf" | "backup" | "part" | "quiet"> & {
    /** Names of the mods it takes off the server: a way back from an update that had added them. */
    removed: string[];
  };
}
export type DataState = "none" | "same" | "changed" | "noCopy";
export interface PreviewMod {
  kind: ModKind; id: string; name: string; from: string; to: string; settings: boolean; data: DataState;
  /** The other profiles that share this mod's data. */
  dataAlso: string[];
}
/** `leaves`: the names of mods the update had added, which go again. */
export interface UndoPreview { possible: boolean; whyNot: string | null; mods: PreviewMod[]; leaves: string[] }
export interface Undone {
  profile: ProfileId; history: number; mods: { kind: ModKind; id: string; name: string; version: string | null }[];
  notes: string[]; notActivated: string[];
}

export type Rule = "switched-off" | "not-chosen" | "server-bound" | "server-elsewhere" | "pack-brings" | "pack-copy" | "from-nexus" | "game-open"
  | "busy" | "not-checked" | "same-version" | "not-compatible" | "other-source" | "other-owner" | "other-author" | "brings-another"
  | "shared-with-server" | "data-too-big" | "no-way-back" | "no-date" | "future-date" | "wrong-clock" | "just-seen" | "too-new" | "group-waits";
export interface Waiting { profile: ProfileId; kind: ModKind; id: string; name: string; version: string | null; rules: Rule[]; blocked: Why | null; with: string | null }

export interface Choices { automatic: boolean; sharedToo: boolean; servers: string[]; mods: Record<string, ChoiceName> }
export type Trouble = "newer" | "unreadable" | null;
export interface Settings { choices: Choices; trouble: Trouble }

/** Everything the mod list says about updates for one profile. */
export interface Rows {
  offered: Offer[];
  blocked: Blocked[];
  packs: { kind: ModKind; id: string; pack: string; managed: boolean }[];
  goBack: { kind: ModKind; id: string; history: number; version: string; hash: string; to?: string }[];
  queued: Ready[];
  waiting: Waiting[];
  choices: Choices;
  trouble: Trouble;
  /** How many updates "What changed" lists for this profile. */
  updates: number;
  /** Updates that went in by themselves and were not yet said. */
  news: HistoryEntry[];
  server?: ServerState;
}

export interface AutoReport { updated: Switched[]; waiting: Waiting[]; servers?: { id: ServerId; name: string; count: number }[] }
export type Change = { what: "automatic" | "sharedToo"; on: boolean } | { what: "mod"; kind: ModKind; id: string; choice: ChoiceName }
  | { what: "server"; id: ServerId; on: boolean };

/** A mod's name in `groups`, `choices.mods`, `dataFromBefore`. */
export const keyOf = (m: { kind: string; id: string }) => `${m.kind}/${m.id}`;

async function call<T>(cmd: string, args: Record<string, unknown> = {}): Promise<T> {
  try {
    return isTauri() ? await tauriInvoke<T>(cmd, args) : await (await loadMock()).mockInvoke<T>(cmd, args);
  } catch (e) {
    throw toKilnError(e);
  }
}

export const rows = (gameId: GameId, profile: ProfileId) => call<Rows>("mod_updates_rows", { gameId, profile });
export const plan = (gameId: GameId, profile: ProfileId, mods: string[] | null, confirmed: string[]) =>
  call<Plan>("mod_updates_plan", { gameId, profile, mods, confirmed });
export const update = (gameId: GameId, plan: Plan, groups: string[] | null) => call<TaskId>("mod_updates_update", { gameId, plan, groups });
export const switchReady = (gameId: GameId, ready: Ready) => call<Outcome>("mod_updates_switch", { gameId, ready });
export const applyQueued = (gameId: GameId) => call<Outcome[]>("mod_updates_apply_queued", { gameId });
export const cancel = (profile: ProfileId, group: string) => call<boolean>("mod_updates_cancel", { profile, group });
export const history = (profile: ProfileId) => call<HistoryEntry[]>("mod_updates_history", { profile });
export const undoPreview = (history: number) => call<UndoPreview>("mod_updates_undo_preview", { history });
export const undo = (gameId: GameId, history: number, dataFromBefore: string[]) => call<Undone>("mod_updates_undo", { gameId, history, dataFromBefore });
export const settings = () => call<Settings>("mod_updates_settings");
export const set = (change: Change) => call<Choices>("mod_updates_set", { change });
export const told = (ids: number[]) => call<void>("mod_updates_told", { ids });
export const manage = (profile: ProfileId, kind: ModKind, id: string, on: boolean) => call<void>("mod_updates_manage", { profile, kind, id, on });
export const automatic = (gameId: GameId, profile: ProfileId) => call<TaskId>("mod_updates_auto", { gameId, profile });
export const news = () => call<News>("mod_updates_news");

// ---------------------------------------------------------------- servers (kiln_manage::updates::apply::server)
// A server stands where a profile does, as `@server.<id>`: rows, plan, update, switch, history and set answer for it.

const SERVER_PREFIX = "@server.";
export const serverProfile = (id: ServerId): ProfileId => `${SERVER_PREFIX}${id}`;
export const serverOf = (profile: ProfileId): ServerId | null => (profile.startsWith(SERVER_PREFIX) ? profile.slice(SERVER_PREFIX.length) : null);

/** How an update gets to the server: live at its next start, written into its stopped folder, or over a rented host's
 *  file access. */
export type Reach = "staged" | "direct" | "rented";
export type ServerProblem = "silent" | "tooOld" | "refused" | "diskFull" | "rights" | "part" | "needsStop" | "busy";
export type EntryState = "waiting" | "done" | "half" | "taken-back" | "went-back";
/** A mod that did not load after the start; `why`: what the server says, maybe nothing. */
export interface Problem { name: string; why: string }
export interface ServerEntry {
  id: number; at: string; how: Reach; automatic: boolean; state: EntryState; problems: Problem[]; notes: string[]; told: boolean;
  backup: string | null; backOf: number | null;
  /** While it waits: maybe not all of it is on the server. */
  part: boolean;
  /** After a start: names of the mods that are there, without the server saying that they loaded. */
  quiet: string[];
  /** `removed`: it is taken off the server. */
  mods: { kind: ModKind; id: string; name: string; folder: string; from: LibraryRef | null; to: LibraryRef; switchedOn: boolean; removed: boolean }[];
}
export interface ServerState {
  id: ServerId;
  reach: Reach | null;
  problem: { kind: ServerProblem | null; message: string; said: string | null } | null;
  /** The server is on this PC: it may update by itself (`auto`, its own switch). */
  canAuto: boolean;
  auto: boolean;
  /** Waits for a start. */
  pending: ServerEntry[];
  /** Went in and not yet said. */
  report: ServerEntry[];
}
/** `settingsBack`: whether the settings from before can be put back now, once the server is stopped, or never by Kiln (a
 *  server on another computer). `settingsKept`: the folder on this PC that has them. */
export interface ServerPreview { entry: ServerEntry; how: Reach; settingsDiffer: boolean; settingsBack: "now" | "stop" | "by-hand"; settingsKept: string }
/** A mod that changes characters, or only the world, when players join. */
export interface JoinAsk { id: string; name: string; what: string; whatIn?: Record<string, string> | null; world?: boolean | null }

export const serverTold = (serverId: ServerId, ids: number[]) => call<void>("mod_updates_server_told", { serverId, ids });
export const serverPreview = (gameId: GameId, serverId: ServerId, history: number) =>
  call<ServerPreview>("mod_updates_server_preview", { gameId, serverId, history });
/** `settings` null: take back what still waits for a start; else go back with those settings. */
export const serverBack = (gameId: GameId, serverId: ServerId, history: number, settings: "keep" | "before" | null) =>
  call<ServerEntry>("mod_updates_server_back", { gameId, serverId, history, settings });
export const serverWritten = (serverId: ServerId, ready: Ready[], backup: string | null) =>
  call<void>("mod_updates_server_written", { serverId, ready, backup });
export const serverWentBack = (serverId: ServerId, history: number) => call<void>("mod_updates_server_went_back", { serverId, history });
