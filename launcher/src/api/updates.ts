// Update checks for installed mods: types and the wrapper of the one command, updates_check
// (launcher/src-tauri/src/commands/updates.rs, kiln_manage::updates; docs/kiln/launcher/catalog.md "Update notices").
// The result is a notice and a link per mod: nothing here downloads, installs or switches a mod. The browser mock
// answers from ./mockUpdates.ts. The same value arrives as the event `kiln://mod-updates` after every check.
import { invoke as tauriInvoke } from "@tauri-apps/api/core";
import { t } from "../i18n";
import { isTauri, loadMock, toKilnError, type KilnError, type LibraryRef, type ModKind, type TaskId } from "./commands";

export const MOD_UPDATES_EVENT = "kiln://mod-updates";

/** `crucible`: a newer version in a Crucible pack, for a mod with no source of its own (never the mod's own source). */
export type UpdateProviderName = "github" | "nexus" | "crucible";
export type UpdateState = "available" | "new-upload" | "current" | "unknown" | "unsupported" | "disabled";
export type UnknownReason = "incomplete_list" | "invalid_metadata" | "missing_asset" | "ambiguous_asset" | "ambiguous_release" | "non_semver"
  | "same_version_unbound" | "network" | "source_conflict" | "rate_limited" | "not_found" | "not_checked" | "release_removed";

export interface UpdateSourceInfo {
  provider: UpdateProviderName;
  /** `owner/repo`, or `enshrouded/<mod id>/<file id>` on Nexus Mods. */
  destination: string;
  origin: "manual" | "receipt" | "manifest" | "crucible";
  /** The check uses the player's account at the provider (Nexus Mods); false: an anonymous read. */
  authenticated: boolean;
  /** Complete settings for the source dialog; optional in older results. */
  spec?: UpdatesSpec;
  /** Crucible only: the pack the candidate comes from (kiln_manage::updates::CrucibleSource). */
  crucible?: CrucibleSource;
}

/** Where a Crucible candidate comes from. Text from the pack's creator: shown as text, never as markup. */
export interface CrucibleSource {
  packId: string;
  packName: string;
  /** The pack version whose signed index carries the candidate (pv_...). */
  versionId: string;
  packVersion: string;
  creator: string | null;
  /** The index's credit for this mod. */
  credit: { author: string; source: string; match?: string } | null;
  /** A pack this player installed; false: found by Crucible's public search. */
  installed: boolean;
  /** The archive's size in bytes (its sha256: `candidateIdentity.artifactSha256`). */
  size: number;
}

export interface CandidateIdentity {
  releaseId: string | null;
  tag: string | null;
  assetId: string | null;
  assetName: string | null;
  artifactSha256: string | null;
  fileVersionId: string | null;
}

/** kiln_manage::updates::ModUpdateStatus: every key is always there. */
export interface ModUpdateStatus {
  libraryRef: LibraryRef;
  name: string;
  /** null: no known source (state `unsupported`). */
  source: UpdateSourceInfo | null;
  installedVersion: string;
  candidateVersion: string | null;
  candidateIdentity: CandidateIdentity | null;
  state: UpdateState;
  compatibility: "compatible" | "incompatible" | "unknown";
  coverage: "complete" | "incomplete";
  /** When the provider last answered (RFC 3339 UTC). */
  checkedAt: string | null;
  /** Not confirmed by the provider within a day, or a later refresh failed. A stale status is never `current`. */
  stale: boolean;
  reason: UnknownReason | null;
  /** The page to open, built by Kiln (github.com or nexusmods.com). */
  pageUrl: string | null;
}

export interface CheckReport {
  format: number;
  checkedAt: string;
  /** The check made no request. */
  offline: boolean;
  mods: ModUpdateStatus[];
}

/** The manifest's `updates` shape (docs/kiln/modding/manifest.md). */
export type UpdatesSpec =
  | { provider: "github"; repository: string; tagPattern?: string; asset?: string; channel?: "stable" | "prerelease" }
  | { provider: "nexus"; gameId: 5811; modId: number; fileChainId: string };

/** One change of a mod's update source, applied before the check. `map` to another place than the mod is checked
 *  against is refused with `conflict` unless `confirm`. */
export type SourceChange =
  | { action: "map"; kind: ModKind; id: string; spec: UpdatesSpec; confirm?: boolean }
  | { action: "confirm"; kind: ModKind; id: string }
  | { action: "unmap"; kind: ModKind; id: string };

export interface UpdatesRequest {
  /** No request: what is remembered. */
  offline?: boolean;
  /** Ask again although a recent answer is remembered (a provider's request limit still holds). */
  refresh?: boolean;
  /** The daily background check. */
  automatic?: boolean;
  /** The providers asked; the others answer from what is remembered, with no request. Absent: all. The Catalog page
   *  asks Nexus Mods only, so opening it sends nothing to GitHub. */
  providers?: UpdateProviderName[];
  /** `<kind>/<id>` of the mods asked about; the others answer from what is remembered. Absent: all. */
  mods?: string[];
  source?: SourceChange;
}

export async function updatesCheck(request: UpdatesRequest = {}): Promise<CheckReport> {
  try {
    return isTauri() ? await tauriInvoke<CheckReport>("updates_check", { request }) : await (await loadMock()).mockInvoke<CheckReport>("updates_check", { request });
  } catch (e) {
    throw toKilnError(e);
  }
}

export const uk = { report: ["updates_check"] as const };

/** Why a status is unknown (or could not be refreshed), in plain words. */
export function reasonWords(r: UnknownReason | null): string {
  if (!r) return "";
  switch (r) {
    case "incomplete_list": return t("api.updates.reason.incompleteList");
    case "invalid_metadata": return t("api.updates.reason.invalidMetadata");
    case "missing_asset": return t("api.updates.reason.missingAsset");
    case "ambiguous_asset": return t("api.updates.reason.ambiguousAsset");
    case "ambiguous_release": return t("api.updates.reason.ambiguousRelease");
    case "non_semver": return t("api.updates.reason.nonSemver");
    case "same_version_unbound": return t("api.updates.reason.sameVersionUnbound");
    case "network": return t("api.updates.reason.network");
    case "source_conflict": return t("api.updates.reason.sourceConflict");
    case "rate_limited": return t("api.updates.reason.rateLimited");
    case "not_found": return t("api.updates.reason.notFound");
    case "not_checked": return t("api.updates.reason.notChecked");
    case "release_removed": return t("api.updates.reason.releaseRemoved");
    default: return t("api.updates.reason.unknown");
  }
}

export interface UpdateWords { word: string; tone: "warn" | "ok" | "idle" | "info"; detail: string }

/** What a status says, in a few words and one sentence. A stale or unknown status never reads as "up to date". */
export function updateWords(s: ModUpdateStatus): UpdateWords {
  // whole sentences, joined by a space as before
  const stale = s.stale ? (s.reason ? t("api.updates.staleReason", { reason: reasonWords(s.reason) }) : t("api.updates.stale")) : "";
  const join = (...parts: string[]) => parts.filter(Boolean).join(" ");
  switch (s.state) {
    case "available": {
      const v = s.candidateVersion ?? "";
      const word = v.trim() ? (s.stale ? t("api.updates.word.updateToStale", { version: v.trimEnd() }) : t("api.updates.word.updateTo", { version: v.trimEnd() }))
        : s.stale ? t("api.updates.word.updateStale") : t("api.updates.word.update");
      return { word, tone: "warn",
        detail: join(t("api.updates.detail.available", { candidate: s.candidateVersion ?? "?", installed: s.installedVersion }),
          s.compatibility === "incompatible" ? t("api.updates.detail.incompatible") : "", stale) };
    }
    case "new-upload": return { word: s.stale ? t("api.updates.word.newUploadStale") : t("api.updates.word.newUpload"), tone: "warn",
      detail: join(t("api.updates.detail.newUpload", { installed: s.installedVersion }), stale) };
    case "current": return { word: t("api.updates.word.current"), tone: "ok", detail: t("api.updates.detail.current", { installed: s.installedVersion }) };
    case "unsupported": return { word: t("api.updates.word.unsupported"), tone: "idle", detail: t("api.updates.detail.unsupported") };
    case "disabled": return { word: t("api.updates.word.disabled"), tone: "idle", detail: t("api.updates.detail.disabled") };
    default: return { word: s.stale ? t("api.updates.word.unknownStale") : t("api.updates.word.unknown"), tone: "idle",
      detail: t("api.updates.detail.unknown", { reason: reasonWords(s.reason) || t("api.updates.reason.unknown") }) };
  }
}

/** A page the launcher may open for a status: only one Kiln builds itself, on the provider sites (a Crucible pack's
 *  page on frostdev.io). */
export function pageOf(s: ModUpdateStatus): string | null {
  const u = s.pageUrl;
  return u && (u.startsWith("https://github.com/") || u.startsWith("https://www.nexusmods.com/") || u.startsWith("https://frostdev.io/kiln/crucible/")) && !/[\s<>"'\\]/.test(u) ? u : null;
}

// ---------------------------------------------------------------- updates from Crucible packs

/** The pack a Crucible candidate comes from, when the status is one (an update a pack offers for a mod with no source
 *  of its own). */
export function crucibleOf(s: ModUpdateStatus | undefined | null): CrucibleSource | null {
  return s?.source?.provider === "crucible" && s.source.crucible ? s.source.crucible : null;
}

/** The player's Install of a Crucible candidate (updates_crucible_install). */
export interface CrucibleInstallRequest {
  kind: ModKind;
  id: string;
  versionId: string;
  /** The archive the notice named: an index that names another one is refused. */
  sha256: string;
  /** The player's second yes (a `CrucibleTrustReason`): a pack they did not install, other or unknown authors. */
  acceptAuthors?: boolean;
}

/** kiln_manage::crucible::mod_updates::InstallResult. */
export interface CrucibleInstallResult {
  from: LibraryRef;
  libraryRef: LibraryRef;
  imported: boolean;
  downloaded: number;
  /** The new manifest names other authors than the installed one, or either names nobody. */
  authorsChanged: boolean;
}

/** (0.2.0-dev.32.37) Why an install needs the second yes (kiln_manage::crucible::mod_updates::TrustReason): `authors`,
 *  the two versions name other authors; `unknown`, either names nobody; `not-installed`, the pack was found by
 *  Crucible's public search (a stranger's pack: equal author names prove nothing, anyone can copy them). */
export type CrucibleTrustReason = "authors" | "unknown" | "not-installed";

/** A refused install's second-yes question: both author lists and why. */
export interface CrucibleAuthorsConflict {
  installed: string[];
  candidate: string[];
  reason: CrucibleTrustReason;
}

/** The request that installs what a status offers; null when the status is no installable Crucible candidate. */
export function crucibleInstallRequest(s: ModUpdateStatus, acceptAuthors = false): CrucibleInstallRequest | null {
  const c = crucibleOf(s);
  const sha = s.candidateIdentity?.artifactSha256;
  if (!c || !sha || !/^[0-9a-f]{64}$/.test(sha) || !/^pv_[A-Za-z0-9]{1,37}$/.test(c.versionId) || !hasUpdate(s)) return null;
  return { kind: s.libraryRef.kind, id: s.libraryRef.id, versionId: c.versionId, sha256: sha, ...(acceptAuthors ? { acceptAuthors: true } : {}) };
}

/** The second yes an install was refused for (`conflict`, detail `{installed, candidate, reason}`): what the dialog
 *  asks. null: another error. A detail with no known reason (an older Kiln) is read from the lists. */
export function authorsConflict(e: unknown): CrucibleAuthorsConflict | null {
  const k = e as KilnError | null;
  if (!k || k.code !== "conflict" || !k.detail || typeof k.detail !== "object") return null;
  const d = k.detail as { installed?: unknown; candidate?: unknown; reason?: unknown };
  if (!("installed" in d) && !("candidate" in d)) return null;
  const list = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : []);
  const installed = list(d.installed), candidate = list(d.candidate);
  const reason: CrucibleTrustReason = d.reason === "authors" || d.reason === "unknown" || d.reason === "not-installed" ? d.reason
    : installed.length && candidate.length ? "authors" : "unknown";
  return { installed, candidate, reason };
}

/** A pack credit's link, when it is a plain https address (the signed index requires https; nothing else is a link). */
export function creditLink(source: string | undefined | null): string | null {
  return source && /^https:\/\/[^\s<>"'\\]+$/.test(source) && source.length <= 300 ? source : null;
}

/** "Ember run by Emberfox" or just the pack's name: who a Crucible candidate comes from. */
export function crucibleFromWords(c: CrucibleSource): string {
  return c.creator ? t("updates.crucible.fromBy", { pack: c.packName, creator: c.creator }) : t("updates.crucible.from", { pack: c.packName });
}

export async function updatesCrucibleInstall(request: CrucibleInstallRequest): Promise<TaskId> {
  try {
    return isTauri() ? await tauriInvoke<TaskId>("updates_crucible_install", { request })
      : await (await loadMock()).mockInvoke<TaskId>("updates_crucible_install", { request });
  } catch (e) {
    throw toKilnError(e);
  }
}

const SEMVER = /^[vV]?(0|[1-9]\d*)(?:\.(0|[1-9]\d*))?(?:\.(0|[1-9]\d*))?(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/;
/** Two numbers written in digits, by value whatever their length. */
const byValue = (a: string, b: string) => (a.length !== b.length ? a.length - b.length : a < b ? -1 : a > b ? 1 : 0);
const sign = (n: number) => (n < 0 ? -1 : n > 0 ? 1 : 0);

/** A version text as kiln_manage::semver reads it: the pattern, and no numeric pre-release part with a leading zero
 *  (`1.0.0-beta.01` is not a semantic version there either). Numbers of any length still compare by value. */
const semver = (v: string) => {
  const m = SEMVER.exec(v.trim());
  return m && !m[4]?.split(".").some((p) => /^0\d+$/.test(p)) ? m : null;
};

/** Semantic version precedence of two version texts, as kiln_manage::semver reads them (`1`, `1.2`, `1.2.3-pre+build`,
 *  a leading "v"; build metadata does not order): -1, 0 or 1. null when either is not a semantic version (Nexus Mods'
 *  free text): then nothing is said from the text. */
export function compareVersions(a: string, b: string): -1 | 0 | 1 | null {
  const x = semver(a), y = semver(b);
  if (!x || !y) return null;
  for (const i of [1, 2, 3]) {
    const c = byValue(x[i] ?? "0", y[i] ?? "0");
    if (c) return sign(c) as -1 | 1;
  }
  const [p, q] = [x[4]?.split(".") ?? [], y[4]?.split(".") ?? []];
  // a release is above its pre-releases
  if (!p.length || !q.length) return sign(q.length - p.length) as -1 | 0 | 1;
  for (let i = 0; i < Math.min(p.length, q.length); i++) {
    const [m, n] = [/^\d+$/.test(p[i]), /^\d+$/.test(q[i])];
    const c = m && n ? byValue(p[i].replace(/^0+(?=\d)/, ""), q[i].replace(/^0+(?=\d)/, "")) : m ? -1 : n ? 1 : p[i] < q[i] ? -1 : p[i] > q[i] ? 1 : 0;
    if (c) return sign(c) as -1 | 1;
  }
  return sign(p.length - q.length) as -1 | 0 | 1;
}

/** Whether `offered` is still something for a copy at `installed`: an update needs a version above it, a new upload one
 *  that is not below it. True when the two cannot be compared (the backend's word stands). */
export function offeredFor(s: ModUpdateStatus, installed: string): boolean {
  const c = s.candidateVersion ? compareVersions(s.candidateVersion, installed) : null;
  if (c === null) return true;
  return s.state === "new-upload" ? c >= 0 : c > 0;
}

/** The statuses that are a notice: a newer version or a new upload, offering something to the copy it was checked
 *  for. "Update 0.2.10" beside 0.2.10 is never one (netjunk, 2026-11-26). */
export const hasUpdate = (s: ModUpdateStatus) => (s.state === "available" || s.state === "new-upload") && offeredFor(s, s.installedVersion);

const DAY = 24 * 60 * 60_000;
/** The daily check's timing: the first one 2 to 15 minutes after the start, then every 24 to 25 hours; while the
 *  launcher is busy it looks again in 5 minutes. `rand`: 0..1. */
export function dailyDelay(kind: "first" | "next" | "busy", rand: number): number {
  const r = Math.min(1, Math.max(0, rand));
  return kind === "first" ? 2 * 60_000 + r * 13 * 60_000 : kind === "next" ? DAY + r * 60 * 60_000 : 5 * 60_000;
}
