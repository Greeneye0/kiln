// Pre-Play memory notice and per-mod memory breakdown helpers (Kiln 1.0).
// Every sentence follows Kiln's rule: never suggest turning off, disabling, or removing a mod (items in the world
// could be lost), never guess unreadable values, and never block a start.
import { useQuery } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { GameId, MemoryNotice, ProfileId } from "../api/commands";
import { qk, usePoll } from "../api/hooks";
import { rich, type TFunction } from "../i18n";
import type { ReactElement, ReactNode } from "react";

const GIB = 1024 * 1024 * 1024;
const MIB = 1024 * 1024;

/** Maximum time Play waits for the advisory memory check before starting anyway. */
export const MEMORY_NOTICE_WAIT_MS = 1000;

/** Formats bytes as "2.9 GB" (>= 1 GiB) or "450 MB" (< 1 GiB), matching Kiln's own memory line. */
export function fmtMemory(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 MB";
  if (bytes >= GIB) return `${(bytes / GIB).toFixed(1)} GB`;
  return `${Math.round(bytes / MIB)} MB`;
}

export interface MemoryWarningLine {
  kind: "commit" | "ram" | "video";
  severity: "warn" | "info";
  text: ReactNode;
}

/** Builds the player-facing short-memory lines for a notice. Returns an empty array when nothing is >= 1 GB short. */
export function memoryNoticeLines(n: MemoryNotice, t: TFunction, pageFile?: ReactElement): MemoryWarningLine[] {
  const out: MemoryWarningLine[] = [];
  if (n.commit?.isShort) {
    out.push({
      kind: "commit",
      severity: "warn",
      text: rich("memoryNotice.note.commit", {
        pageFile: pageFile ?? t("memoryNotice.pageFile.link"),
        free: fmtMemory(n.commit.freeBytes),
      }),
    });
  }
  if (n.ram?.isShort) {
    const key = n.unifiedPool
      ? "memoryNotice.note.deck"
      : n.ramIncludesSwap
        ? "memoryNotice.note.proton"
        : "memoryNotice.note.ram";
    out.push({
      kind: "ram",
      severity: "info",
      text: t(key, {
        free: fmtMemory(n.ram.freeBytes),
        need: fmtMemory(n.ram.needBytes),
      }),
    });
  }
  if (n.video?.isShort) {
    out.push({
      kind: "video",
      severity: "info",
      text: t("memoryNotice.note.videoFree", {
        free: fmtMemory(n.video.freeBytes),
        need: fmtMemory(n.video.needBytes),
      }),
    });
  }
  return out;
}

/** Reads the profile memory estimate and pre-Play comparison for `gameId` / `profileId`. */
export function useMemoryNotice(gameId: GameId | null | undefined, profileId: ProfileId | null | undefined = null, enabled = true) {
  return useQuery({
    queryKey: qk.memoryNotice(gameId ?? null, profileId ?? null),
    queryFn: () => api.memoryNoticeGet(gameId ?? null, profileId ?? null),
    enabled: enabled && (!!gameId || !!profileId),
    staleTime: 15_000,
    refetchInterval: usePoll(60_000),
    retry: false,
  });
}
