// Update marks on a server's Mods page (0.2.0-dev.33.2, SirVulpin, Nexus 301: a host should see which of the server's mods
// have a newer version without opening each mod's page). Nothing here asks a provider: the marks read the one shared
// update result (shell/modUpdates.tsx, the `updates_check` command over the Library's mods, read offline until the
// player presses "Check for updates", as the main mod list does). A server mod is checked through its Library entry
// (same kind and id), so a mod on the server and in the player's own list is checked once and both pages show that one
// answer. A server mod with no Library entry has no source the check trusts (the player's mapping, an install receipt,
// a manifest's `updates`: all kept per Library entry) and is "not checked".
//
// Two newer versions can be known: one already in the Library (the Library pane's Update and the row's Update put it on
// the server through the server's own add flow) and one only online (the same notice as the main list: a link to its
// page, or a Crucible pack's Install into the Library, after which the Library one applies). Versions are ordered as the
// check orders the Library's copies (kiln_manage::bundle::compare_versions): semantic version precedence, then the
// build's first part; versions that are not semantic versions by their text.
//
// Pure, for the unit tests (unit/server-mod-updates.test.ts); the marks are ServerModsPanes.tsx's ServerUpdateMark and
// ServerUpdateLine, used by ServerModsPage.tsx (a server on this PC, or its folder on another PC through a shared path)
// and RentedServer.tsx (a rented server: the update is one plan). A server kind whose files the launcher can't write
// (`updateBlock`) shows the marks with what to do instead. Seam for the control-port kind (0.2.0-dev.33.2, its own
// page): render the same marks from its mod list and give them its own Update.
import type { LibraryEntry, LibraryRef, LibraryVersion, ServerInstance, ServerMod } from "../../api/commands";
import { compareVersions, hasUpdate, offeredFor, type CheckReport, type ModUpdateStatus } from "../../api/updates";
import { defaultVersion } from "../../shell/mods";

const text = (a: string, b: string): -1 | 0 | 1 => (a < b ? -1 : a > b ? 1 : 0);
/** The first part of a version's build metadata (`1.2.0+20261214.abc` -> `20261214`). */
const buildHead = (v: string) => (v.includes("+") ? v.slice(v.indexOf("+") + 1).split(".")[0] : "");

/** The order of two versions as the update check orders a Library entry's copies (kiln_manage::bundle::compare_versions):
 *  by semantic version, then by the build's first part; by their text when either is not a semantic version. */
export function versionOrder(a: string, b: string): -1 | 0 | 1 {
  const c = compareVersions(a.split("+")[0], b.split("+")[0]);
  if (c === null) return text(a, b);
  return c || text(buildHead(a), buildHead(b));
}

/** Whether `a` comes after `b` in that order. */
export const isNewer = (a: string | null | undefined, b: string | null | undefined): boolean => !!a && !!b && versionOrder(a, b) > 0;

/** The version of a server's copy: its manifest's, else the Library version it was copied from (by hash). */
export function serverVersion(m: Pick<ServerMod, "version" | "source">, entry?: LibraryEntry | null): string | null {
  if (m.version) return m.version;
  const hash = m.source?.hash;
  return (hash && entry?.versions.find((v) => v.hash === hash)?.version) || m.source?.version || null;
}

/** The copy of a mod on the server that counts: the one that loads (a .kiln beside a folder of the same id does not). */
export function servingCopy<T extends Pick<ServerMod, "enabled" | "folderConflict">>(copies: T[]): T | undefined {
  return copies.find((m) => m.enabled && !m.folderConflict) ?? copies.find((m) => !m.folderConflict) ?? copies[0];
}

/** A server mod as the update check sees it: its Library entry (kind and id), or none (not checked). */
export interface CheckTarget<M extends Pick<ServerMod, "id" | "kind"> = ServerMod> {
  mod: M;
  entry: LibraryEntry | null;
}

/** The server's mods mapped onto the check: each with the Library entry the shared result checks it through (same kind
 *  and id; null: no entry, not checked), and the entries the check covers for this server, once each. */
export function checkTargets<M extends Pick<ServerMod, "id" | "kind">>(mods: M[], library: LibraryEntry[]): { targets: CheckTarget<M>[]; entries: LibraryEntry[]; unchecked: M[] } {
  const targets = mods.map((mod) => ({ mod, entry: library.find((e) => e.kind === (mod.kind ?? "kiln") && e.id === mod.id) ?? null }));
  const entries = [...new Set(targets.map((x) => x.entry).filter((e): e is LibraryEntry => !!e))];
  return { targets, entries, unchecked: targets.filter((x) => !x.entry).map((x) => x.mod) };
}

/** What a server mod can be updated to. */
export interface ServerModUpdate {
  /** The server copy's version, as compared (null: unknown). */
  from: string | null;
  /** The Library's version for a server (its newest, the server's copy of it when there are two) when it comes after the
   *  server's: Update puts it on. */
  library: LibraryVersion | null;
  /** The shared check's notice when a newer version than both is out and not in the Library yet. */
  online: ModUpdateStatus | null;
  /** The version the mark names: the newest of the two. */
  to: string;
}

/** Whether a status's newer version is something for the server's copy at `from`. The check compared it with the
 *  Library's newest copy (`installedVersion`): a server copy at or below that one is behind it too; otherwise the
 *  versions themselves must say so. Versions that can't be compared leave the check's word standing (offeredFor). */
function onlineFor(s: ModUpdateStatus, from: string): boolean {
  if (!hasUpdate(s)) return false;
  if (compareVersions(s.candidateVersion ?? "", from) !== null) return offeredFor(s, from);
  return versionOrder(from, s.installedVersion) <= 0;
}

/** What the row of server mod `m` says: a newer version in the Library, a newer one online, both, or nothing (null: up to
 *  date as far as is known, or not checked). `entry`: its Library entry; `report`: the shared update result. */
export function serverModUpdate(m: Pick<ServerMod, "version" | "source">, entry: LibraryEntry | null, report: CheckReport | undefined): ServerModUpdate | null {
  if (!entry) return null;
  const from = serverVersion(m, entry);
  const best = defaultVersion(entry, "server") ?? null;
  const library = best && best.hash !== m.source?.hash && from && isNewer(best.version, from) ? best : null;
  const status = report?.mods.find((s) => s.libraryRef.kind === entry.kind && s.libraryRef.id === entry.id);
  const cand = status?.candidateVersion ?? null;
  // a candidate the Library already has (or one below what it has) is the Library's to offer
  const inLibrary = !!cand && entry.versions.some((v) => v.version === cand || (!v.kept && compareVersions(v.version, cand) !== null && versionOrder(v.version, cand) >= 0));
  const online = status && from && onlineFor(status, from) && !inLibrary && (!library || !cand || versionOrder(cand, library.version) > 0) ? status : null;
  if (!library && !online) return null;
  return { from, library, online, to: online ? (cand ?? library?.version ?? "") : library!.version };
}

/** The Library ref Update puts on the server. */
export const updateRef = (entry: Pick<LibraryEntry, "kind" | "id">, v: Pick<LibraryVersion, "version" | "hash">): LibraryRef => ({ kind: entry.kind, id: entry.id, version: v.version, hash: v.hash });

/** Why the launcher can't put a newer version on this server itself (null: it can, through the server's add flow or a
 *  rented server's plan). `remote`: its files are on another computer, reached over SSH. A server folder on another PC
 *  through a shared path is a folder like any other here. */
export function updateBlock(srv: Pick<ServerInstance, "kind" | "runner"> | undefined): "remote" | null {
  if (!srv) return null;
  if (srv.runner === "rented") return null;
  return srv.kind === "remote" || srv.runner === "remote" ? "remote" : null;
}

/** How many of a server's mods have a mark: for the page's line. */
export const markCount = (marks: (ServerModUpdate | null)[]) => marks.filter(Boolean).length;
