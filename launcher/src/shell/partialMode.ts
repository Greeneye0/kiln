// Read-only view of a current boot and its capabilities (since 0.2.0-dev.32.15).
import type { BootJson, BuildCheck, CapabilitiesJson, CapabilityRow, ServerStatus } from "../api/commands";
import { toKilnError } from "../api/shared";

export interface PartialMode {
  state: "verified" | "unverified" | "holds" | "unknown";
  /** null means unknown, not zero. Pending/session rows are counted separately. */
  off: CapabilityRow[] | null;
  pending: number;
  /** Expected on the opposite executable side, not gaps on this side. */
  otherSide: CapabilityRow[];
  /** (0.2.0-dev.33.22) Rows this version of Kiln does not build at all (`unavailable` + `reserved`): listed apart, never counted
   *  as off or as a hold. Empty whenever `off` is null: an unpaired report certifies nothing. */
  notInVersion: CapabilityRow[];
  side?: "client" | "server";
  safeIdle: string | null;
  readError?: string;
  /** A current Kiln boot was given: a missing count means this run did not report, not "start with Kiln". */
  live: boolean;
}

/** The core currently writes IDs, not display names. Human-readable segments keep the exact ID alongside them. */
export function featureDisplayName(name: string): string {
  return name.split(/[./]/).map((s) => {
    const words = s.replace(/[_-]/g, " ");
    return words.charAt(0).toUpperCase() + words.slice(1);
  }).join(" / ");
}

// Kiln 0.2.0-dev.32.17 and later report a client-only service, and every row composed from one, as wrong-side on a
// dedicated server: the core reads each service's sides from Kiln's own service data (the in-core declarations and the
// service DLLs' manifests). Their reports carry a bootId, and only the reason counts for them.
// Older Kiln (a report without bootId) reported those services as service-missing. For its reports only, these exact
// IDs count as the other side: the client-only services older Kiln reports service-missing on a dedicated server
// (seen in every server report of 0.2.0-dev.31.15 to 32.13; 32.14 to 32.16 look them up the same way, and add
// kiln.ui.screenrows in 32.15), and rows whose text is "needs <one of them>". kiln-ui.dll's other tables (kiln.ui.tick,
// .input, .widgets, .chrome, .blocks) were never reported there; the service-older texts of the managed wrappers never
// reach a server report (they only lower a sigdb row a server does not have). Deliberately NOT a kiln.ui.* prefix:
// kiln.ui.entitycheck serves the server's permission checks. Rows older Kiln composed in other words (camera.local,
// ui.text_styles, ...) stay off there: no text guessing.
const legacyClientServices = new Set([
  "kiln.ui", "kiln.ui.theme", "kiln.ui.values", "kiln.ui.inventory", "kiln.ui.item_detail", "kiln.ui.slots", "kiln.ui.tints",
  "kiln.ui.chest", "kiln.ui.confirm", "kiln.ui.entityscreens", "kiln.ui.hudline", "kiln.ui.gamehud", "kiln.ui.screenrows",
  "kiln.ui.snapshot", "kiln.map", "kiln.render", "kiln.preview", "kiln.vfx", "kiln.audio", "kiln.screen", "kiln.npcspeech",
  "kiln.steamguard",
]);

/** Kiln 0.2.0-dev.33.22 and later report a feature this version does not build as `unavailable` with reason `reserved` (code 13):
 * not a failure or a hold. Pending stays pending. Another spelling, an older core's `other-13` or an unknown reason
 * on an unavailable row stays off, and a gate hold of the same name reports policy. */
function notInThisVersion(row: CapabilityRow): boolean {
  return row.state === "unavailable" && row.reason === "reserved";
}

function expectedOnOtherSide(row: CapabilityRow, caps: CapabilitiesJson): boolean {
  // Unknown states/reasons fail closed, even when the name looks like a client feature.
  if (row.state !== "unavailable") return false;
  if (row.reason === "wrong-side") return true;
  if (caps.side !== "server" || caps.bootId || row.reason !== "service-missing") return false;
  if (legacyClientServices.has(row.name)) return true;
  // ServiceCaps.NeedsText: "needs <ID>" or "needs <ID>: <reasonText>". No prefix/name guesses.
  const needs = /^needs ([A-Za-z0-9._/-]+)(?:: .*|)$/.exec(row.reasonText);
  return !!needs && legacyClientServices.has(needs[1]);
}

/** The report belongs to the boot record's run. Since 0.2.0-dev.32.17 both files carry the boot's random id, which
 * proves it (a report from the same second of another run has another id). Older Kiln: the report must not be older
 * than the boot record, at the second resolution both files have. */
function samePair(boot: BootJson, caps: CapabilitiesJson): boolean {
  if (boot.bootId != null || caps.bootId != null)
    return /^[0-9a-f]{32}$/.test(boot.bootId ?? "") && boot.bootId === caps.bootId;
  // A modern boot whose entropy sources failed still writes bootStarted. It cannot prove a pair by seconds:
  // only genuinely old reports (neither identity field) may use the legacy rule.
  if (boot.bootStarted != null || caps.bootStarted != null) return false;
  const bootTime = Date.parse(boot.written ?? ""), capsTime = Date.parse(caps.written ?? "");
  return Number.isFinite(bootTime) && Number.isFinite(capsTime) && capsTime >= bootTime;
}

/** Callers discard stale boots. Play also supplies its current exe check: an update must not inherit the last
 * build's status. Never infer zero holds from a missing, unpaired or future-format capability report. */
export function partialMode(boot: BootJson | null | undefined, caps: CapabilitiesJson | null | undefined,
  current?: Pick<BuildCheck, "sha256" | "known"> | null): PartialMode {
  const sameBuild = !current || (!!boot?.exe?.sha256 && boot.exe.sha256.toLowerCase() === current.sha256.toLowerCase());
  const identified = boot?.format === 1 && /^[a-f0-9]{64}$/i.test(boot.exe?.sha256 ?? "");
  // A current check can identify a different install. It cannot upgrade this run's explicit unverified result.
  const bootVerified = sameBuild && identified ? boot?.exe?.verified : undefined;
  const verified = bootVerified === false ? false : current?.known ?? bootVerified;
  const state = verified === true ? "verified" : verified === false ? "unverified" : "unknown";
  // A live boot can enter safe idle before it can hash the image. Its warning needs no capability pair.
  const bootIdle = sameBuild || (boot?.format === 1 && !boot.exe?.sha256) ? boot?.safeIdle ?? null : null;
  const empty: PartialMode = { state, off: null, pending: 0, otherSide: [], notInVersion: [], side: boot?.side,
    safeIdle: bootIdle, live: !!boot };
  if (!sameBuild || !identified || !boot || !caps || caps.format !== 1 || caps.generation < 1 || caps.pid < 1
    || caps.pid !== boot.pid || caps.side !== boot.side || caps.kiln !== boot.kiln
    || typeof caps.exe?.verified !== "boolean" || caps.exe.verified !== bootVerified
    || caps.exe.sha256?.toLowerCase() !== boot.exe?.sha256?.toLowerCase()
    || !samePair(boot, caps)) return empty;
  const otherSide = caps.capabilities.filter((r) => expectedOnOtherSide(r, caps));
  const notInVersion = caps.capabilities.filter(notInThisVersion);
  const off = caps.capabilities.filter((r) => {
    // kiln.caps has always required NONE for success. Keep contradictory reasons visible.
    if (r.state === "available") return r.reason !== "none";
    return r.state !== "pending" && !expectedOnOtherSide(r, caps) && !notInThisVersion(r);
  });
  return { state: state === "verified" && off.length ? "holds" : state,
    off, otherSide, notInVersion, side: caps.side, pending: caps.capabilities.filter((r) => r.state === "pending").length,
    safeIdle: caps.safeIdle?.trim() ? caps.safeIdle : bootIdle, live: true };
}

/** Like Conflicts, ignore cached data when a read fails, including during retries. Play reads
 * the running game and the installed executable independently. Either one can still succeed. */
export function featureRead<T>(query: { data: T; failureReason: unknown; error: unknown }) {
  const error = query.failureReason ?? query.error;
  return error == null ? { data: query.data } : { error: toKilnError(error).message };
}

/** One selection for both starting and steady Overview. The backend rejects stale disk files using the
 * process start/mtime (including Wine PIDs); a new launcher flow also invalidates its cached old status.
 * Keep that flow's boundary after it completes, until the status query has caught up. */
export function serverPartialMode(status: Pick<ServerStatus, "state" | "pid" | "boot" | "capabilities"> &
  { build?: Pick<BuildCheck, "sha256" | "known"> | null },
  run: { startedAfter?: number; onWindows?: boolean; awaitingRun?: boolean } = {}): PartialMode {
  const live = status.state === "starting" || status.state === "running" || status.state === "stopping";
  let boot = live && status.boot?.side === "server" ? status.boot : null;
  if (boot && run.onWindows && boot.pid !== status.pid) boot = null;
  if (boot && run.startedAfter !== undefined) {
    // Since 0.2.0-dev.32.17 bootStarted is when Kiln's boot began, to the millisecond: inside the new process, so after
    // the flow's start, and a start in the same second as the click resolves.
    const bootStarted = Date.parse(boot.bootStarted ?? "");
    if (Number.isFinite(bootStarted)) {
      if (bootStarted < run.startedAfter) boot = null;
    } else {
      // Older Kiln: boot.started is second-resolution. If that second overlaps the boundary, bootMs + written can
      // prove a later start. Ambiguous legacy reports stay unknown, never reuse the previous run.
      const started = Date.parse(boot.started ?? "");
      const written = Date.parse(boot.written);
      const measuredStart = boot.bootMs != null ? written - boot.bootMs : NaN;
      if (!(started >= run.startedAfter || (started + 1000 > run.startedAfter && measuredStart >= run.startedAfter))) boot = null;
    }
  }
  return { ...partialMode(boot, boot ? status.capabilities : null, status.build), live: live || !!run.awaitingRun };
}
