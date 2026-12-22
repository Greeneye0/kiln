// Installing mod updates: types and wrappers of the mod_updates_* commands (src-tauri/src/commands/mod_updates.rs;
// kiln_manage::updates::{apply, before, choice, auto, history}; docs/kiln/launcher/contracts.md section 9). Direct
// builds only. The browser mock answers from ./mock.ts.
import { invoke as tauriInvoke } from "@tauri-apps/api/core";
import { isTauri, loadMock, toKilnError, type GameId, type KilnError, type LibraryRef, type ModKind, type ProfileId, type TaskId } from "../api/commands";

export const NEWS_EVENT = "kiln://mod-updates-news";

export type Why = "not-checked" | "not-newer" | "no-checksum" | "needs-newer-kiln" | "not-premium" | "pinned" | "stays" | "undone" | "unavailable";
export type Fit = "compatible" | "incompatible" | "unknown";
export type ChoiceName = "automatic" | "ask" | "stay";

export interface Offer { kind: ModKind; id: string; name: string; from: LibraryRef; version: string; pageUrl: string | null }
export interface Blocked {
  kind: ModKind; id: string; name: string; version: string | null; why: Why; message: string; api: string | null; pageUrl: string | null;
  /** With `api`: where a Kiln that new can be had; null: nowhere yet. */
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
}
export interface ReadyMod { kind: ModKind; id: string; name: string; from: LibraryRef | null; to: LibraryRef; switchOn: boolean }
export interface Ready { profile: ProfileId; created: string; group: string; mods: ReadyMod[]; notes: string[] }
/** `mods`: the keys of its mods. A question (`conflict`) is about the one mod `error.detail.mod`. */
export interface Failed { group: string; names: string[]; mods: string[]; error: KilnError; api: string | null; kiln?: "game" | "launcher" | null }
export interface Switched { profile: ProfileId; group: string; mods: ReadyMod[]; notes: string[]; notActivated: string[]; history: number }
export type Outcome =
  | ({ state: "updated" } & Switched)
  | ({ state: "waiting" } & Ready)
  | ({ state: "failed" } & Failed);
/** Downloaded, and waiting for a yes: it would change `brings`, mods (keys) the player did not choose. */
export type Ask = Ready & { brings: string[] };
export interface UpdateResult { outcomes: Outcome[]; asks: Ask[] }
/** What happened without a click and was not told yet; each once. */
export interface News { notes: string[]; applied: Outcome[] }

export interface HistoryEntry {
  id: number; at: string; profile: ProfileId; names: string[];
  changes: { kind: ModKind; id: string; from: LibraryRef; to: LibraryRef }[];
  added: LibraryRef[]; undone: boolean;
  /** What the player has to know about it beside the versions (an entry of an older Kiln: none). */
  notes: string[];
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
  goBack: { kind: ModKind; id: string; history: number; version: string; hash: string }[];
  queued: Ready[];
  waiting: Waiting[];
  choices: Choices;
  trouble: Trouble;
  /** How many updates "What changed" lists for this profile. */
  updates: number;
  /** Updates that went in by themselves and were not yet said. */
  news: HistoryEntry[];
}

export interface AutoReport { updated: Switched[]; waiting: Waiting[] }
export type Change = { what: "automatic" | "sharedToo"; on: boolean } | { what: "mod"; kind: ModKind; id: string; choice: ChoiceName };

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
