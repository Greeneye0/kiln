// Vanilla-safety save guard helpers: Kiln version comparison (< 0.2.0-dev.33.10),
// world summary formatting, and matching local saves to voxel-envelope scan results.
import type { LogicalSaveSlot, WorldVoxelEnvelope } from "../api/commands";
import type { TFunction } from "../i18n";

/** First Kiln version with dynamic Solid VoxelStore expansion. */
export const MIN_SAFE_KILN_VERSION = "0.2.0-dev.33.10";

type PreId = { kind: "num"; value: number } | { kind: "text"; value: string };

interface ParsedKilnVersion {
  major: number;
  minor: number;
  patch: number;
  pre: PreId[];
  subPre: PreId[];
}

function parsePreId(seg: string): PreId | null {
  if (!seg) return null;
  if (/^\d+$/.test(seg)) {
    const n = Number(seg);
    return Number.isSafeInteger(n) ? { kind: "num", value: n } : null;
  }
  return { kind: "text", value: seg.toLowerCase() };
}

function parseKilnVersion(raw: string): ParsedKilnVersion | null {
  const trimmed = raw.trim();
  const s = trimmed.startsWith("v") || trimmed.startsWith("V") ? trimmed.slice(1) : trimmed;
  if (!s || /\s/.test(s)) return null;

  const plus = s.indexOf("+");
  const withoutBuild = plus >= 0 ? s.slice(0, plus) : s;
  const build = plus >= 0 ? s.slice(plus + 1) : null;
  if (build !== null && !build) return null;

  const dash = withoutBuild.indexOf("-");
  const core = dash >= 0 ? withoutBuild.slice(0, dash) : withoutBuild;
  const preStr = dash >= 0 ? withoutBuild.slice(dash + 1) : null;

  const parts = core.split(".");
  if (parts.length !== 3 || parts.some((p) => !/^\d+$/.test(p))) return null;
  const major = Number(parts[0]);
  const minor = Number(parts[1]);
  const patch = Number(parts[2]);
  if (!Number.isSafeInteger(major) || !Number.isSafeInteger(minor) || !Number.isSafeInteger(patch)) return null;

  const pre: PreId[] = [];
  const subPre: PreId[] = [];

  if (preStr !== null) {
    if (!preStr) return null;
    let inSub = false;
    for (const seg of preStr.split(".")) {
      if (!seg) return null;
      if (!inSub) {
        const subDash = seg.indexOf("-");
        if (subDash >= 0) {
          const head = seg.slice(0, subDash);
          const tail = seg.slice(subDash + 1);
          if (!head) return null;
          const headId = parsePreId(head);
          if (!headId) return null;
          pre.push(headId);
          inSub = true;
          for (const subSeg of tail.split("-")) {
            const id = parsePreId(subSeg);
            if (!id) return null;
            subPre.push(id);
          }
        } else {
          const id = parsePreId(seg);
          if (!id) return null;
          pre.push(id);
        }
      } else {
        for (const subSeg of seg.split("-")) {
          const id = parsePreId(subSeg);
          if (!id) return null;
          subPre.push(id);
        }
      }
    }
  }

  // Launcher beta feeds use `+beta.<N>` metadata (matches Rust parse_kiln_version).
  if (build && subPre.length === 0) {
    const low = build.toLowerCase();
    if (low.startsWith("beta.") && low.length > 5) {
      subPre.push({ kind: "text", value: "beta" });
      for (const seg of low.slice(5).split(".")) {
        const id = parsePreId(seg);
        if (id) subPre.push(id);
      }
    }
  }

  return { major, minor, patch, pre, subPre };
}

function cmpPreId(a: PreId, b: PreId): number {
  if (a.kind === "num" && b.kind === "num") return a.value - b.value;
  if (a.kind === "num") return -1;
  if (b.kind === "num") return 1;
  return a.value < b.value ? -1 : a.value > b.value ? 1 : 0;
}

function cmpPreLists(a: PreId[], b: PreId[]): number {
  if (a.length === 0 && b.length === 0) return 0;
  if (a.length === 0) return 1; // release > prerelease
  if (b.length === 0) return -1; // prerelease < release
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) {
    const c = cmpPreId(a[i], b[i]);
    if (c !== 0) return c;
  }
  return a.length - b.length;
}

/** Compares two Kiln version strings (-1, 0, +1), or null if either is unrecognized.
 *  Matches `kiln_manage::saves::voxel_envelope::compare_kiln_versions`. */
export function compareKilnVersions(a: string, b: string): number | null {
  const pa = parseKilnVersion(a);
  const pb = parseKilnVersion(b);
  if (!pa || !pb) return null;
  if (pa.major !== pb.major) return pa.major < pb.major ? -1 : 1;
  if (pa.minor !== pb.minor) return pa.minor < pb.minor ? -1 : 1;
  if (pa.patch !== pb.patch) return pa.patch < pb.patch ? -1 : 1;
  const cPre = cmpPreLists(pa.pre, pb.pre);
  if (cPre !== 0) return cPre < 0 ? -1 : 1;
  const cSub = cmpPreLists(pa.subPre, pb.subPre);
  return cSub < 0 ? -1 : cSub > 0 ? 1 : 0;
}

/** True when `version` is a recognized Kiln version strictly older than 0.2.0-dev.33.10. */
export function isBelowDynamicVoxelStore(version: string): boolean {
  const cmp = compareKilnVersions(version, MIN_SAFE_KILN_VERSION);
  return cmp !== null && cmp < 0;
}

/** Formats an overgrown world entry for dialogs, e.g. "My World (35 altars, ~34,000 chunks)". */
export function formatOvergrownWorld(w: WorldVoxelEnvelope, t: TFunction): string {
  const name = w.displayName?.trim() || w.file;
  const chunks = Math.round(w.uniqueL6Chunks / 100) * 100 || w.uniqueL6Chunks;
  return t("voxelGuard.worldItem", { name, altars: w.baseCount, chunks });
}

function normPath(p: string): string {
  return p.replace(/\\/g, "/").replace(/\/+/g, "/").toLowerCase();
}

/** Finds a matching overgrown world entry for a logical world slot on the Saves page. */
export function matchWorldEnvelope(
  slot: LogicalSaveSlot,
  worlds: readonly WorldVoxelEnvelope[] | undefined,
): WorldVoxelEnvelope | undefined {
  if (slot.kind !== "world" || !worlds?.length) return undefined;
  const primary = normPath(slot.primaryPath);
  const exact = worlds.find((w) => normPath(w.path) === primary);
  if (exact) return exact;
  if (slot.steamId != null) {
    const fileLow = slot.primaryFile.toLowerCase();
    return worlds.find((w) => w.steamId === slot.steamId && w.file.toLowerCase() === fileLow);
  }
  return undefined;
}
