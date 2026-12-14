// Update marks on a server's Mods page (0.2.0-dev.33.2, SirVulpin, Nexus 301: a host should see which of the server's mods
// have a newer version without opening each mod's page). Nothing here asks a provider: the marks read the one shared
// update result (shell/modUpdates.tsx, the `updates_check` command over the Library's mods, read offline until the
// player presses "Check for updates", as the main mod list does). A server mod is checked through the Library entry it
// is the same mod as (`libraryMatch`: the entry its copy came from, or for a copy put there by hand the entry of its own
// manifest id; never a name), so a mod on the server and in the player's own list is checked once and both pages show
// that one answer. A server mod with no such entry has no source the check trusts (the player's mapping, an install
// receipt, a manifest's `updates`: all kept per Library entry) and is "not checked".
//
// Two newer versions can be known: one already in the Library (the Library pane's Update and the row's Update put it on
// the server through the server's own add flow) and one only online (the same notice as the main list: a link to its
// page, or a Crucible pack's Install into the Library, after which the Library one applies). "Newer" is the update
// check's own rule (kiln_manage::updates::github_select::compare): semantic version precedence, a pre-release below its
// release, build metadata not compared. A version that is not a semantic version can't be ordered: it gets no mark, so a
// mark never offers a downgrade.
//
// Pure, for the unit tests (unit/server-mod-updates.test.ts); the marks are ServerModsPanes.tsx's ServerUpdateMark and
// ServerUpdateLine, used by ServerModsPage.tsx (a server on this PC, or its folder on another PC through a shared path)
// and RentedServer.tsx (a rented server: the update is one plan). A server kind whose files the launcher can't write
// (`updateBlock`) shows the marks with what to do instead. Seam for the control-port kind (0.2.0-dev.33.2, its own
// page): render the same marks from its mod list and give them its own Update.
import type { LibraryEntry, LibraryVersion, ModKind, ServerInstance, ServerMod } from "../../api/commands";
import { compareVersions, hasUpdate, offeredFor, type CheckReport, type ModUpdateStatus } from "../../api/updates";
import { defaultVersion } from "../../shell/mods";
import { isRemote } from "./serverAddMods";

/** kiln_manage::semver reads a version's major, minor and patch as a C# int: a larger one is no semantic version there. */
const INT_MAX = 2_147_483_647;
const fitsInt = (v: string) => (/^[vV]?(\d+)(?:\.(\d+))?(?:\.(\d+))?/.exec(v.trim())?.slice(1) ?? []).every((n) => n === undefined || Number(n) <= INT_MAX);

/** Whether `a` is an update for a copy at `b`, as the update check decides one: both semantic versions as
 *  kiln_manage::semver reads them, `a` after `b` by precedence (build metadata not compared). False when either is
 *  missing or not a semantic version there. */
export const isNewer = (a: string | null | undefined, b: string | null | undefined): boolean =>
  !!a && !!b && fitsInt(a) && fitsInt(b) && compareVersions(a, b) === 1;

/** `a` is `b`, or (both semantic versions) comes before it. */
const atOrBefore = (a: string, b: string) => a.trim() === b.trim() || (compareVersions(a, b) ?? 1) <= 0;
/** `a` is `b`, or (both semantic versions) comes after it. */
const atOrAfter = (a: string, b: string) => a.trim() === b.trim() || (compareVersions(a, b) ?? -1) >= 0;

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

/** The kinds whose server copy names itself by its manifest's own id. An engine mod's id is made from its folder or
 *  manifest name (engine_mods::identity), so it says no more than a name does. */
const OWN_ID_KINDS: readonly ModKind[] = ["kiln", "native"];

/** The fields a server copy is matched by. */
export type MatchMod = Pick<ServerMod, "id" | "kind" | "version" | "source">;

/** The Library entry a server copy is the same mod as, by id and source, never by name:
 *  - a copy the launcher put there: the entry its sync receipt names (kind and id);
 *  - a copy put there by hand: the entry of its kind and id when that id is the copy's own manifest id (a Kiln or native
 *    mod whose manifest reads). An engine mod's id is made from its folder or name, and a copy whose manifest can't be
 *    read is named by its folder: those match nothing, so a Library mod of the same name is never offered for them.
 *  `byHand`: no match although the Library has an entry of that kind and id (its facts say why it is not checked). */
export function libraryMatch(library: LibraryEntry[], m: MatchMod): { entry: LibraryEntry | null; byHand: boolean } {
  const kind = m.kind ?? "kiln";
  const find = (id: string) => library.find((e) => e.kind === kind && e.id === id) ?? null;
  if (m.source) return { entry: m.source.kind === kind ? find(m.source.id) : null, byHand: false };
  const entry = m.version && OWN_ID_KINDS.includes(kind) ? find(m.id) : null;
  return { entry, byHand: !entry && !!find(m.id) };
}

/** A server mod as the update check sees it: its Library entry, or none (not checked). */
export interface CheckTarget<M extends MatchMod = ServerMod> {
  mod: M;
  entry: LibraryEntry | null;
  byHand: boolean;
}

/** The server's mods mapped onto the check: each with the Library entry the shared result checks it through
 *  (`libraryMatch`; null: not checked), and the entries the check covers for this server, once each. */
export function checkTargets<M extends MatchMod>(mods: M[], library: LibraryEntry[]): { targets: CheckTarget<M>[]; entries: LibraryEntry[]; unchecked: M[] } {
  const targets = mods.map((mod) => ({ mod, ...libraryMatch(library, mod) }));
  const entries = [...new Set(targets.map((x) => x.entry).filter((e): e is LibraryEntry => !!e))];
  return { targets, entries, unchecked: targets.filter((x) => !x.entry).map((x) => x.mod) };
}

/** A Library entry's status in the shared result. */
export const statusFor = (report: CheckReport | undefined, entry: Pick<LibraryEntry, "kind" | "id"> | null): ModUpdateStatus | undefined =>
  (entry ? report?.mods.find((s) => s.libraryRef.kind === entry.kind && s.libraryRef.id === entry.id) : undefined);

/** What a server mod can be updated to. */
export interface ServerModUpdate {
  /** The server copy's version, as compared. */
  from: string;
  /** The Library's version for a server (its newest, the server's copy of it when there are two) when it is an update
   *  for the server's: Update puts it on. */
  library: LibraryVersion | null;
  /** The shared check's notice when a newer version than both is out and not in the Library yet. */
  online: ModUpdateStatus | null;
  /** The version the mark names: the newest of the two. */
  to: string;
}

/** Whether the server copy is the Library copy the check looked at. */
const isChecked = (s: ModUpdateStatus, m: Pick<ServerMod, "source">) => !!m.source?.hash && m.source.hash === s.libraryRef.hash;

/** Whether a status's newer version is something for the server's copy at `from`. Where the check's versions are the
 *  Library's (GitHub: release tags against manifests) and they can be ordered against the copy's, they say it. Otherwise
 *  (Nexus Mods numbers its uploads its own way, as the main list's row notice reads it; a version that is not a semantic
 *  version) the check's word holds for the copy it checked and a copy at or before that one, and for no other. */
function onlineFor(s: ModUpdateStatus, m: Pick<ServerMod, "source">, from: string): boolean {
  if (!hasUpdate(s)) return false;
  if (isChecked(s, m)) return true;
  if (s.installedVersion === s.libraryRef.version && s.candidateVersion && compareVersions(s.candidateVersion, from) !== null) return offeredFor(s, from);
  return atOrBefore(from, s.libraryRef.version);
}

/** What the row of server mod `m` says: a newer version in the Library, a newer one online, both, or nothing (null: up to
 *  date as far as is known, not checked, or versions that can't be ordered). `entry`: its Library entry (libraryMatch);
 *  `report`: the shared update result. */
export function serverModUpdate(m: Pick<ServerMod, "version" | "source">, entry: LibraryEntry | null, report: CheckReport | undefined): ServerModUpdate | null {
  if (!entry) return null;
  const from = serverVersion(m, entry);
  if (!from) return null;
  const best = defaultVersion(entry, "server") ?? null;
  // a version made for the game client only is no update for a server (the Library pane says "Not needed on a server")
  const library = best && best.side !== "client" && best.hash !== m.source?.hash && isNewer(best.version, from) ? best : null;
  const status = statusFor(report, entry);
  const cand = status?.candidateVersion ?? null;
  // a candidate the Library already has (or one at or below a version it has) is the Library's to offer; a new upload
  // keeps its version's number, so the Library having that number says nothing (its bytes are the new ones)
  const inLibrary = !!cand && entry.versions.some((v) => status?.state === "new-upload" ? !v.kept && compareVersions(v.version, cand) === 1
    : v.version === cand || (!v.kept && (compareVersions(v.version, cand) ?? -1) >= 0));
  const online = status && !inLibrary && onlineFor(status, m, from) ? status : null;
  if (!library && !online) return null;
  return { from, library, online, to: online ? (cand ?? online.installedVersion) : library!.version };
}

/** The selected server mod's Updates line when it has no mark: whether the check's answer covers its copy as up to date
 *  (it is the copy checked, or at or after the newest the check found, or at or after the Library copy the check found
 *  nothing newer than). False when the check could not tell, its answer is stale, or its versions can't be ordered
 *  against the copy's: never "up to date" then. */
export function upToDate(s: ModUpdateStatus, m: Pick<ServerMod, "source">, from: string, entry: LibraryEntry | null): boolean {
  if (s.stale) return false;
  if (s.state === "current") {
    const best = defaultVersion(entry, "server");
    return isChecked(s, m) || atOrAfter(from, s.libraryRef.version) || (!!best && (best.hash === m.source?.hash || atOrAfter(from, best.version)));
  }
  if (s.state === "available" || s.state === "new-upload") return !!s.candidateVersion && !onlineFor(s, m, from) && atOrAfter(from, s.candidateVersion);
  return false;
}

/** Why the launcher can't put a newer version on this server itself (null: it can, through the server's add flow or a
 *  rented server's plan). `remote`: its files are on another computer, reached over SSH (isRemote). A server folder on
 *  another PC through a shared path is a folder like any other here. */
export const updateBlock = (srv: Pick<ServerInstance, "kind" | "runner"> | undefined): "remote" | null => (isRemote(srv) ? "remote" : null);

/** How many of a server's mods have a mark: for the page's line. */
export const markCount = (marks: (ServerModUpdate | null)[]) => marks.filter(Boolean).length;
