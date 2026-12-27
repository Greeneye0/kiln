// Control-port servers (0.2.0-dev.33.2): a Kiln server whose host turned on the control port of Kiln's server image
// (docs/kiln/launcher/control-port.md): one TCP port, TLS 1.3, a login (owner, operator or viewer) proved with
// SCRAM-Argon2id bound to the TLS channel, the server's key pinned (`sha256//<base64>`, curl's --pinnedpubkey form).
// The commands of launcher/src-tauri/src/commands/control.rs and the shapes of the port's `host.*` ops (design section
// 2.2), plus the pure parts the pages use (the form's checks, the state words, which cards a role sees, generated
// passwords). No Docker, no SSH: everything goes through the port.
import { invoke as tauriInvoke } from "@tauri-apps/api/core";
import * as api from "../../api/commands";
import type { LibraryRef, ServerId, ServerInstance, TaskId } from "../../api/commands";

export type ControlRole = "viewer" | "operator" | "owner";
export const ROLES: ControlRole[] = ["viewer", "operator", "owner"];
export const DEFAULT_PORT = 15637;

export interface ControlKdf {
  alg: "argon2id";
  /** KiB */
  m: number;
  t: number;
  p: number;
}

/** kiln_manage::server::control_record::ControlSpec: `<data>/servers/control/<id>/connection.json`. No password. */
export interface ControlSpec {
  host: string;
  port: number;
  user: string;
  /** `sha256//<base64>` of the server's key, kept after the first successful sign-in */
  pin?: string | null;
  /** the login's salt (hex) and KDF, kept with the pin */
  salt?: string | null;
  kdf?: ControlKdf | null;
  /** the server's own name, as it said at the last sign-in */
  name?: string | null;
}

/** What control_probe saw before any login: the key's pin and the port's health. */
export interface ControlProbe {
  /** `host:port` */
  address: string;
  pin: string;
  /** /v1/health's state (null: it answered no state) */
  state: HostState | null;
  /** The pin kept for this server, when it differs (the server's certificate changed). */
  changed: string | null;
}

export type SecretPlace = "keyring" | "memory";

export interface ControlLinked {
  server: ServerInstance;
  secret: SecretPlace;
  status: HostStatus;
}

/** `control_trust`'s answer: `secret` is where the typed password went (null: none typed). */
export interface ControlTrusted {
  spec: ControlSpec;
  secret: SecretPlace | null;
}

export interface ControlInfo {
  spec: ControlSpec;
  hasSecret: boolean;
  keyring: boolean;
}

export type HostState = "running" | "stopped" | "held" | "starting" | "stopping" | "updating";

/** `host.status` */
export interface HostStatus {
  kind: "docker" | "kilnctl";
  state: HostState;
  since?: string | null;
  held: boolean;
  heldBy?: string | null;
  game: { up: boolean; build?: string | null; kiln?: string | null; players?: number | null };
  image?: { tag?: string | null; kiln?: string | null } | null;
  control: { version: string; user: string; role: ControlRole };
  /** the game's last exit: a code, or `{code, at, reason}` */
  lastExit?: number | { code?: number | null; at?: string | null; reason?: string | null } | null;
}

export type HostLogFile = "game" | "kiln" | "manager" | "run";

/** `host.logs` */
export interface HostLog {
  file: HostLogFile;
  lines: string[];
  size: number;
}

export type ModOrigin = "folder" | "server" | "modpack" | "kilnwarden" | "kiln";

/** One of `host.mods` */
export interface HostMod {
  unit: string;
  id: string;
  name: string;
  version?: string | null;
  kind: string;
  enabled: boolean;
  origin: ModOrigin;
  changeable: boolean;
  why?: string | null;
  sha256?: string | null;
  bytes?: number | null;
}

/** One of `host.mods_removed`: a removed mod that can be put back. Two kinds (control::server::host): the host's mods
 *  folder's (Docker's `.kiln-removed`: `name` `<stamp>/<source>`, `unit` the source, `at` the compact stamp
 *  `20261214T000000Z`), and the server's own mod backups (`name` the backup, `at` RFC 3339, `what` remove or replace,
 *  `mods` the mods in it). */
export interface HostRemoved {
  /** what `host.mods_put_back` takes */
  name: string;
  unit?: string | null;
  at?: string | null;
  from?: "folder" | "server" | null;
  what?: string | null;
  mods?: { unit?: string | null; id?: string | null; name?: string | null; version?: string | null }[] | null;
}

/** One of `host.backups` */
export interface HostBackup {
  name: string;
  at: string;
  reason?: string | null;
  gameBuild?: string | null;
  kiln?: string | null;
  bytes: number;
  sha256?: string | null;
}

/** `host.settings_get` */
export interface HostSettings {
  /** enshrouded_server.json */
  settings: Record<string, unknown>;
  /** dotted paths the host's environment sets (they win at every start) */
  locked: string[];
  /** SERVER_CONFIG_MODE (Docker): merge, env or file */
  mode?: string | null;
}

/** One of `host.users` (`{users: [...]}`, served by the daemon itself) */
export interface HostUser {
  name: string;
  role: ControlRole;
  /** how its password was set: generated at first start, from the environment, or set by a login */
  origin?: "generated" | "env" | "set" | null;
  created?: string | null;
  changed?: string | null;
}

/** One of `host.tokens` (`{tokens: [...]}`) */
export interface HostToken {
  id: string;
  name: string;
  role: ControlRole;
  created?: string | null;
  lastUsed?: string | null;
}

/** One line of `host.audit` (`{entries: [...]}`, newest last in the file, but a line the port held back is written
 *  later with its own older `at`: the page sorts them by time). */
export interface HostAudit {
  at: string;
  user?: string | null;
  role?: string | null;
  ip?: string | null;
  op: string;
  /** Without secrets or file contents, and cut by the port: strings end in "…", arrays in a "… n more" item, objects
   *  in a "…" key with the count of the rest, levels past 8 are "…", and args over 4 KiB are only `{"bytes": n}`. */
  args?: unknown;
  ok: boolean;
  code?: string | null;
  /** On a login line: failed sign-ins (of anyone) left out before it (the port writes at most one a second). */
  suppressed?: number | null;
  /** That caller's own refused calls and sign-ins left out before this line (at most one a second, bursts of 60). */
  unlisted?: number | null;
}

export type HostTaskState = "running" | "done" | "failed" | "held";

/** `host.task_get`; a control_task's result. */
export interface HostTask {
  id: string;
  kind: string;
  state: HostTaskState;
  stage?: string | null;
  progress?: number | null;
  message?: string | null;
  result?: unknown;
  error?: { code?: string; detail?: unknown } | null;
  by?: string | null;
  started?: string | null;
  ended?: string | null;
}

async function callX<T>(cmd: string, args: Record<string, unknown>): Promise<T> {
  try {
    return api.isTauri() ? await tauriInvoke<T>(cmd, args) : await (await api.loadMock()).mockInvoke<T>(cmd, args);
  } catch (e) {
    throw api.toKilnError(e);
  }
}

/** The port's key and health, before any login (`serverId`: a linked server, to compare with its pin). */
export const controlProbe = (host: string, port: number, serverId: ServerId | null = null) => callX<ControlProbe>("control_probe", { host, port, serverId });
/** Signs in (the spec's pin must be the server's: never a login to another key) and links. `name` null: the server's
 *  own name. */
export const controlAdd = (name: string | null, spec: ControlSpec, secret: string, remember: boolean) =>
  callX<ControlLinked>("control_add", { name, spec, secret, remember });
/** Signs in again with a changed connection (`secret` null: the kept one) and keeps it. */
export const controlUpdate = (serverId: ServerId, name: string | null, spec: ControlSpec, secret: string | null, remember: boolean) =>
  callX<ControlLinked>("control_update", { serverId, name, spec, secret, remember });
export const controlGet = (serverId: ServerId) => callX<ControlInfo>("control_get", { serverId });
/** Signs in with this password, then keeps it (keyring when `remember`). */
export const controlSecret = (serverId: ServerId, secret: string, remember: boolean) => callX<SecretPlace>("control_secret", { serverId, secret, remember });
/** The player's yes to a changed key: signs in to `pin` (shown to them) with `secret` (the password just typed, when the
 *  password prompt met the changed key; null: the kept one), and only a sign-in that worked keeps the pin, and then the
 *  typed password (`remember`: in the keyring). */
export const controlTrust = (serverId: ServerId, pin: string, secret: string | null = null, remember = false) =>
  callX<ControlTrusted>("control_trust", { serverId, pin, secret, remember });
/** One op, its `data` (host.* and Kiln.Admin's). */
export const controlCall = <T = unknown>(serverId: ServerId, op: string, args: Record<string, unknown> = {}) => callX<T>("control_call", { serverId, op, args });
/** The port's list ops answer an object holding the list, never a bare list (crates/kiln-manage control::server:
 *  host/mod.rs and its backends, core_op): the op and the key of its list. unit/control-server.test.ts checks that the
 *  browser mock answers each one this way. */
export const HOST_LISTS = {
  "host.mods": "mods",
  "host.mods_removed": "removed",
  "host.backups": "backups",
  "host.users": "users",
  "host.tokens": "tokens",
  "host.audit": "entries",
} as const;
export type HostListOp = keyof typeof HOST_LISTS;

/** The list in a list op's answer (`HOST_LISTS`). No list there: none (`[]`); anything else under the key, or an answer
 *  that is no object: an error the card shows, never an empty list. */
export function hostListOf<T>(op: HostListOp, data: unknown): T[] {
  const key = HOST_LISTS[op];
  if (data != null && typeof data === "object" && !Array.isArray(data)) {
    const list = (data as Record<string, unknown>)[key];
    if (Array.isArray(list)) return list as T[];
    if (list == null) return [];
  }
  throw new Error(`The server answered ${op} in a shape this launcher does not read (no "${key}" list).`);
}
export const hostList = <T>(serverId: ServerId, op: HostListOp, args: Record<string, unknown> = {}) =>
  controlCall<unknown>(serverId, op, args).then((d) => hostListOf<T>(op, d));
export const hostMods = (serverId: ServerId) => hostList<HostMod>(serverId, "host.mods");
export const hostRemoved = (serverId: ServerId) => hostList<HostRemoved>(serverId, "host.mods_removed");
export const hostBackups = (serverId: ServerId) => hostList<HostBackup>(serverId, "host.backups");
/** Task: one op; one that answers `{task}` is followed to its end. Result: HostTask (or the op's data). */
export const controlTask = (serverId: ServerId, op: string, args: Record<string, unknown>, title: string) =>
  callX<TaskId>("control_task", { serverId, op, args, title });
/** Task: a file of this PC uploaded (progress), then `op` with `{...args, upload}`. Result: as controlTask's. */
export const controlUploadOp = (serverId: ServerId, path: string, op: string, args: Record<string, unknown>, title: string) =>
  callX<TaskId>("control_upload_op", { serverId, path, op, args, title });
/** Task: Library entries packed and uploaded, each one `host.mods_add`. Result: HostTask[] */
export const controlModsAddLibrary = (serverId: ServerId, entries: LibraryRef[]) => callX<TaskId>("control_mods_add_library", { serverId, entries });
/** Task: a file of an area saved to `dest` on this PC (a broken download resumes). Result: `{path, bytes}` */
export const controlDownload = (serverId: ServerId, area: string, path: string, dest: string) => callX<TaskId>("control_download", { serverId, area, path, dest });
/** A login's new password: the verifier is made here, the password never goes to the server. Answers "memory" only
 *  when the keyring kept one's own old password and refused the new one. */
export const controlSetPassword = (serverId: ServerId, user: string, password: string) => callX<SecretPlace | null>("control_set_password", { serverId, user, password });
export const controlUserAdd = (serverId: ServerId, name: string, role: ControlRole, password: string) => callX<null>("control_user_add", { serverId, name, role, password });

export const ck = {
  info: (id: ServerId) => ["control_get", id] as const,
  status: (id: ServerId) => ["control_status", id] as const,
  mods: (id: ServerId) => ["control_mods", id] as const,
  removed: (id: ServerId) => ["control_mods_removed", id] as const,
  backups: (id: ServerId) => ["control_backups", id] as const,
  settings: (id: ServerId) => ["control_settings", id] as const,
  users: (id: ServerId) => ["control_users", id] as const,
  tokens: (id: ServerId) => ["control_tokens", id] as const,
  audit: (id: ServerId) => ["control_audit", id] as const,
};

// ---------------------------------------------------------------- pure parts (unit/control-server.test.ts)

export interface ControlForm {
  host: string;
  port: number;
  user: string;
  secret: string;
  name: string;
}

export type ControlFormProblem = "host" | "port" | "user" | "secret" | "name";

export const blankControlForm = (): ControlForm => ({ host: "", port: DEFAULT_PORT, user: "owner", secret: "", name: "" });

/** `host:port` typed in the host box (a pasted address): the host and the port, else null. `[::1]:15637` works. */
export function splitAddress(text: string): { host: string; port: number } | null {
  const t = text.trim();
  const v6 = /^\[([^\]]+)\]:(\d{1,5})$/.exec(t);
  const m = v6 ?? /^([^:\s]+):(\d{1,5})$/.exec(t);
  if (!m) return null;
  const port = Number(m[2]);
  return port >= 1 && port <= 65535 ? { host: m[1], port } : null;
}

/** What keeps the form from being sent (the backend checks again). `editing`: an empty password keeps the kept one. */
export function controlFormProblems(f: ControlForm, editing = false): ControlFormProblem[] {
  const out: ControlFormProblem[] = [];
  const h = f.host.trim();
  if (!h || h !== f.host || h.length > 253 || h.startsWith("-") || /[\s/\\@?#]/.test(h)) out.push("host");
  if (!Number.isInteger(f.port) || f.port < 1 || f.port > 65535) out.push("port");
  if (!userNameOk(f.user.trim())) out.push("user");
  if (!f.secret && !editing) out.push("secret");
  if (f.name.trim().length > 64) out.push("name");
  return out;
}

/** The connection a sign-in sends (no password in it): the pin the player was shown. */
export function controlSpecOf(f: ControlForm, pin: string | null, kept?: ControlSpec | null): ControlSpec {
  const same = !!kept && kept.host === f.host.trim() && kept.port === f.port && kept.user === f.user.trim();
  return { host: f.host.trim(), port: f.port, user: f.user.trim(), pin, salt: same ? kept!.salt ?? null : null, kdf: same ? kept!.kdf ?? null : null, name: kept?.name ?? null };
}

export function formOfControl(name: string, s: ControlSpec): ControlForm {
  return { host: s.host, port: s.port, user: s.user, secret: "", name };
}

/** A pin as the page shows it: the scheme, then the key's hash in groups (easier to compare with a log line). */
export function pinGroups(pin: string): string[] {
  const body = pin.startsWith("sha256//") ? pin.slice(8) : pin;
  return body.match(/.{1,4}/g) ?? [];
}

/** A changed key in a command's failure (`consent_required` with `detail.pin`): the new pin and the kept one. */
export function pinChangeOf(e: unknown): { pin: string; was: string | null } | null {
  const k = e as { code?: string; detail?: { pin?: string; was?: string | null } } | null;
  return k?.code === "consent_required" && typeof k.detail?.pin === "string" ? { pin: k.detail.pin, was: k.detail.was ?? null } : null;
}

/** The port's refusal past its 256 logins or 256 tokens (`refused`, 409). */
export function isFull(e: unknown): boolean {
  const k = e as { code?: string; detail?: { portCode?: string; status?: number } } | null;
  return k?.detail?.portCode === "refused" && k.detail.status === 409;
}

/** A command that needs the password the launcher does not keep. */
export function needsSecret(e: unknown): boolean {
  const k = e as { code?: string; detail?: { needSecret?: boolean } } | null;
  return k?.code === "auth_failed" && !!k.detail?.needSecret;
}

/** The port's wait before the next sign-in (429 `Retry-After`: failed logins, logins waiting, or too many from this
 *  network), in seconds, if this is one. */
export function retryAfter(e: unknown): number | null {
  const k = e as { code?: string; detail?: { retryAfter?: number } } | null;
  return typeof k?.detail?.retryAfter === "number" ? k.detail.retryAfter : null;
}

/** The port had no place to sign the connection in (503 `full`): this login holds its 16 connections, or the server is
 *  full. The request did nothing; the backend already waited and tried again (1 s, 3 s) before saying it. */
export function serverFull(e: unknown): boolean {
  const k = e as { detail?: { portCode?: string } } | null;
  return k?.detail?.portCode === "full";
}

/** How long a page's read waits before it asks a full server again (seconds; the last one repeats): it keeps asking
 *  while the page is open, and says so in plain words, never as an error. */
export const FULL_RETRY_S = [2, 5, 10, 20, 30] as const;

/** The query options of a page's read: a full server is asked again after FULL_RETRY_S's waits, anything else is not
 *  (the page says it, and Try again reads it). */
export const whenFull = {
  // `Error` (react-query's default error type), so a query's `error` keeps that type
  retry: (_n: number, e: Error) => serverFull(e),
  retryDelay: (n: number) => FULL_RETRY_S[Math.min(n, FULL_RETRY_S.length - 1)] * 1000,
};

/** A read waiting for room on a full server (it asks again by itself): the page shows the plain words, no error. */
export function fullRetrying(q: { isFetching: boolean; failureReason: unknown }): boolean {
  return q.isFetching && serverFull(q.failureReason);
}

/** A failure the page can say in plain words (the i18n key under servers.control.problem and its values), else null
 *  (then the backend's own sentence is the text): an upload the port refused while it was going out (too slow or
 *  broken off) or stopped because its login was signed out, a download cut on the way, no answer, too slow, not a
 *  control port, the port's wait after failed or too many sign-ins (429 with its `Retry-After`, in minutes from 2
 *  minutes on), a server with no place left for this login (503 `full`: the launcher waited and tried again first),
 *  busy (503 `busy`, tried again first, or this launcher's own calls to the server at their limit), a clash with the
 *  server's state (409), signed out. */
export function controlProblem(e: unknown): { key: string; vars?: Record<string, string | number> } | null {
  const k = e as { code?: string; detail?: { portCode?: string; retryAfter?: number; upload?: string; download?: string } } | null;
  const wait = retryAfter(e);
  const port = k?.detail?.portCode;
  if (k?.detail?.upload === "broke") return { key: "servers.control.problem.uploadBroke" };
  if (k?.detail?.upload === "signedOut") return { key: "servers.control.problem.uploadSignedOut" };
  if (k?.detail?.download === "cut") return { key: "servers.control.problem.downloadCut" };
  if (serverFull(e)) return { key: "servers.control.problem.full" };
  if (wait != null || port === "rate_limited") {
    const s = Math.max(1, Math.round(wait ?? 5));
    return s >= 120 ? { key: "servers.control.problem.waitLong", vars: { m: Math.ceil(s / 60) } } : { key: "servers.control.problem.wait", vars: { s } };
  }
  if (k?.code === "timeout") return { key: "servers.control.problem.timeout" };
  if (port === "network" || port === "closed" || (k?.code === "network" && !port)) return { key: "servers.control.problem.unreachable" };
  if (port === "tls" || port === "unsupported" || k?.code === "unsupported") return { key: "servers.control.problem.notPort" };
  if (port === "busy") return { key: "servers.control.problem.busy" };
  if (port === "conflict") return { key: "servers.control.problem.conflict" };
  if (port === "auth_required") return { key: "servers.control.problem.signedOut" };
  return null;
}

/** The audit's lines newest first by their time (`at`): the port may write a held-back line after newer ones. Lines
 *  with the same time, or a time that does not read, keep the file's order (later in the file is newer). */
export function auditNewestFirst(entries: HostAudit[]): HostAudit[] {
  const time = (a: HostAudit) => {
    const t = Date.parse(a.at);
    return Number.isFinite(t) ? t : -Infinity;
  };
  return entries.map((a, i) => ({ a, i, t: time(a) })).sort((x, y) => y.t - x.t || y.i - x.i).map((x) => x.a);
}

/** An audit line's args as one short line of text, as the port kept them (its cuts "…", "… n more", `{"bytes": n}`
 *  show as they came), or null when there are none. Longer than `max` characters: cut here too, with "…". */
export function auditArgsText(args: unknown, max = 160): string | null {
  if (args == null) return null;
  if (typeof args === "object" && !Array.isArray(args) && Object.keys(args as object).length === 0) return null;
  let text: string;
  try {
    text = typeof args === "string" ? args : JSON.stringify(args);
  } catch {
    return null;
  }
  if (text == null) return null;
  const chars = [...text];
  return chars.length > max ? `${chars.slice(0, max).join("")}…` : text;
}

export type Tone = "ok" | "warn" | "idle" | "err";

/** The host's state as the page shows it: its tone and the i18n key under servers.control.state. */
export function hostStateWord(s: Pick<HostStatus, "state" | "held"> | null | undefined): { tone: Tone; word: HostState | "unknown" } {
  if (!s) return { tone: "idle", word: "unknown" };
  if (s.held || s.state === "held") return { tone: "warn", word: "held" };
  switch (s.state) {
    case "running": return { tone: "ok", word: "running" };
    case "starting": case "stopping": case "updating": return { tone: "warn", word: s.state };
    case "stopped": return { tone: "idle", word: "stopped" };
    default: return { tone: "idle", word: "unknown" };
  }
}

/** What the role may do on the page (the port refuses the rest anyway; design section 5). */
export function can(role: ControlRole | null | undefined) {
  const op = role === "operator" || role === "owner";
  const own = role === "owner";
  return {
    /** start, stop, restart, update, mods, settings, backups (create, import, restore), configs */
    operate: op,
    /** logins, tokens, the audit log, backup delete, the manager log */
    own,
    /** download backups and saves */
    download: op,
  };
}

/** The log files a host has, for the role (the port's `logs` area rule): game and kiln for everyone; kilnctl's run log
 *  (kilnctl hosts) for operators and the owner; the manager's (Docker) for the owner. */
export function logFiles(kind: HostStatus["kind"] | undefined, role: ControlRole | null | undefined): HostLogFile[] {
  const out: HostLogFile[] = ["game", "kiln"];
  if (kind === "kilnctl" && (role === "operator" || role === "owner")) out.push("run");
  if (kind === "docker" && role === "owner") out.push("manager");
  return out;
}

/** The start/stop countdown choices (seconds): a pick, never a typed number. */
export const COUNTDOWNS = [0, 30, 60, 120, 300] as const;
/** How many log lines to read: a pick. */
export const LOG_LINES = [200, 1000, 5000] as const;

/** Mods by what can be changed first, then by name; a mod the host owns (modpack, Kilnwarden, Kiln) last. */
export function modOrder(ms: HostMod[]): HostMod[] {
  const rank = (m: HostMod) => (m.changeable ? 0 : m.origin === "folder" || m.origin === "server" ? 1 : 2);
  return [...ms].sort((a, b) => rank(a) - rank(b) || a.name.localeCompare(b.name));
}

/** The i18n key of why a mod cannot be changed (the port's `why`, known words; else the text itself). */
export function whyKey(why: string | null | undefined, origin: ModOrigin): string | null {
  if (why === "host-folder-read-only") return "servers.control.mods.why.readOnly";
  if (!why && (origin === "modpack" || origin === "kilnwarden" || origin === "kiln")) return `servers.control.mods.why.${origin}`;
  return null;
}

/** Whether a dotted settings path is locked by the host's environment (a parent's lock covers its keys). */
export function isLocked(locked: string[], path: string): boolean {
  return locked.some((l) => l === path || path.startsWith(`${l}.`));
}

/** The settings the page edits (enshrouded_server.json); the rest stays as the server has it. */
export const SETTINGS_FIELDS = ["name", "slotCount", "gameSettingsPreset", "enableVoiceChat", "enableTextChat"] as const;
export const PRESETS = ["Default", "Relaxed", "Hard", "Survival", "Custom"] as const;

/** The changes to send (`host.settings_set` takes one path and value each), unlocked ones only. */
export function settingsChanges(before: Record<string, unknown>, after: Record<string, unknown>, locked: string[]): { path: string; value: unknown }[] {
  return SETTINGS_FIELDS.filter((k) => !isLocked(locked, k) && JSON.stringify(before[k]) !== JSON.stringify(after[k])).map((k) => ({ path: k, value: after[k] }));
}

/** Password floor for a login the owner makes (design section 3: at least 12 characters). */
export const MIN_PASSWORD = 12;

/** The server's own alphabet for generated passwords (control-port.md section 3): lowercase and digits without
 *  look-alikes (no 0, 1, i, l, o), easy to read out and to type on a phone. */
const ALPHABET = "23456789abcdefghjkmnpqrstuvwxyz";

/** A generated password as the server makes its own: 24 characters in groups of 4 (about 119 bits). */
export function generatePassword(random: (n: number) => Uint8Array = (n) => crypto.getRandomValues(new Uint8Array(n))): string {
  const out: string[] = [];
  // rejection sampling: no bias toward the first letters
  const limit = 256 - (256 % ALPHABET.length);
  while (out.length < 24) {
    for (const b of random(32)) {
      if (b < limit && out.length < 24) out.push(ALPHABET[b % ALPHABET.length]);
    }
  }
  return out.join("").match(/.{4}/g)!.join("-");
}

/** A login name, the port's own rule (control::proto::valid_user_name; checked there again): 1 to 64 of A-Z, a-z, 0-9,
 *  ".", "_" and "-", not starting with "." or "-". */
export function userNameOk(n: string): boolean {
  return /^[A-Za-z0-9_][A-Za-z0-9._-]{0,63}$/.test(n);
}

/** A token's name, the port's own rule (auth_store::add_token): 1 to 64 characters, not only spaces, no control
 *  characters. */
export function tokenNameOk(n: string): boolean {
  // eslint-disable-next-line no-control-regex
  return n.trim().length > 0 && [...n].length <= 64 && !/[\u0000-\u001f\u007f-\u009f]/.test(n);
}

/** A removed mod as the put-back list names it: the mods in a server's mod backup, else the host folder's source
 *  (`kiln/old-maps`), else its name. */
export function removedLabel(r: HostRemoved): string {
  const mods = (r.mods ?? []).map((m) => m.name || m.id).filter((n): n is string => !!n);
  return mods.length ? mods.join(", ") : r.unit || r.name;
}

/** When a mod was removed, as RFC 3339: the host folder's compact stamp (`20261214T093000Z`, `-2` for a second one
 *  that second) is turned into one; anything else as it came. */
export function removedAt(r: HostRemoved): string | null {
  const m = /^(\d{4})(\d{2})(\d{2})T(\d{2})(\d{2})(\d{2})Z(?:-\d+)?$/.exec(r.at ?? "");
  return m ? `${m[1]}-${m[2]}-${m[3]}T${m[4]}:${m[5]}:${m[6]}Z` : r.at ?? null;
}

/** What a host task's record tells the player: a held or failed task its `message` (the why); a done one what its
 *  result says (`message`, else its `notes`), never the line of its last stage ("checking for updates", "making a
 *  backup"), which the port leaves in `message` when a task ends (control::server::tasks). */
export function taskSaid(r: HostTask | null | undefined): string | null {
  if (!r) return null;
  if (r.state !== "done") return r.message || null;
  const res = (r.result ?? null) as { message?: unknown; notes?: unknown } | null;
  if (typeof res?.message === "string" && res.message.trim()) return res.message;
  const all: unknown = res?.notes;
  const notes = Array.isArray(all) ? all.filter((n): n is string => typeof n === "string" && !!n.trim()) : [];
  return notes.length ? notes.join(" ") : null;
}

/** The last exit as text ("exit 1", "exit 75 (restart)"), or null. */
export function lastExitText(x: HostStatus["lastExit"]): string | null {
  if (x == null) return null;
  if (typeof x === "number") return `exit ${x}`;
  if (x.code == null) return x.reason ?? null;
  return x.reason ? `exit ${x.code} (${x.reason})` : `exit ${x.code}`;
}
