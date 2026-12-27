// Mock answers for memory_notice_get and memory_notice_ack (browser mock mode; src/api/mock.ts registers them).
// Default mode reports a realistic profile breakdown with plenty of free memory so existing smoke tests stay quiet.
// URL query `?memoryNotice=ram|commit|video|deck|proton|all|norecord` or `window.__kilnMemoryMock` drives shortage states
// for Playwright tests and visual inspection captures.
import type { LauncherSettings, MemoryNotice, ModMemoryEntry, PoolCheck, Profile } from "./commands";

type Handler = (args: Record<string, unknown>) => unknown;

const MIB = 1024 * 1024;
const GIB = 1024 * 1024 * 1024;
const GAP_GROWTH = GIB;

export interface MockMemoryScenario {
  mode: "ok" | "ram" | "commit" | "video" | "deck" | "proton" | "all" | "norecord";
  extraShortBytes?: number;
  mods?: ModMemoryEntry[];
  diskContainer?: boolean;
}

const DEFAULT_HEAVY_MODS: ModMemoryEntry[] = [
  { id: "highland-mounts", name: "Highland Mounts", kind: "kiln", ramBytes: 1180 * MIB, videoBytes: 96 * MIB },
  { id: "arcane-visuals", name: "Arcane Visuals", kind: "kiln", ramBytes: 340 * MIB, videoBytes: 142 * MIB },
  { id: "hearth-recipes", name: "Hearth Recipes", kind: "kiln", ramBytes: 86 * MIB, videoBytes: 0 },
  { id: "lantern-pack", name: "Lantern Pack", kind: "kiln", ramBytes: 42 * MIB, videoBytes: 18 * MIB },
  { id: "builder-tools", name: "Builder Tools", kind: "kiln", ramBytes: 18 * MIB, videoBytes: 0, uncookedEstimate: true },
];

function scenarioFromUrl(): MockMemoryScenario {
  if (typeof location === "undefined") return { mode: "ok" };
  const q = new URLSearchParams(location.search).get("memoryNotice");
  if (q === "ram" || q === "commit" || q === "video" || q === "deck" || q === "proton" || q === "all" || q === "norecord") {
    return { mode: q };
  }
  return { mode: "ok" };
}

function pool(freeBytes: number, needBytes: number, heldByOthersBytes?: number): PoolCheck {
  const shortBytes = Math.max(0, needBytes - freeBytes);
  return {
    freeBytes,
    needBytes,
    shortBytes,
    isShort: shortBytes >= GIB,
    ...(heldByOthersBytes !== undefined ? { heldByOthersBytes } : {}),
  };
}

export function memoryMockHandlers(
  settings: () => LauncherSettings,
  getProfile: (gameId: string | null, profileId: string | null) => Profile | null,
): Record<string, Handler> {
  let scenario: MockMemoryScenario = scenarioFromUrl();
  const acks = new Map<string, { modSetHash: string; shownGapBytes: number }>();

  if (typeof window !== "undefined") {
    (window as unknown as { __kilnMemoryMock?: unknown }).__kilnMemoryMock = {
      set: (next: MockMemoryScenario) => { scenario = { ...next }; },
      resetAcks: () => { acks.clear(); },
      acks: () => Object.fromEntries(acks.entries()),
    };
  }

  return {
    memory_notice_get: (args) => {
      const gameId = typeof args.gameId === "string" && args.gameId ? args.gameId : null;
      const profileId = typeof args.profileId === "string" && args.profileId ? args.profileId : null;
      const prof = getProfile(gameId, profileId);
      const kilnBaseBytes = 450 * MIB;

      const mods: ModMemoryEntry[] = scenario.mods
        ? scenario.mods.map((m) => ({ ...m }))
        : scenario.mode !== "ok"
          ? DEFAULT_HEAVY_MODS.map((m) => ({ ...m }))
          : prof
            ? Object.entries(prof.mods).flatMap(([kind, list]) =>
                (list ?? [])
                  .filter((m) => m.enabled)
                  .map((m, idx): ModMemoryEntry => ({
                    id: m.id,
                    name: m.id.replace(/(^|[-_])(\w)/g, (_, s, c) => `${s ? " " : ""}${String(c).toUpperCase()}`),
                    kind,
                    ramBytes: (kind === "kiln" ? 28 + ((idx * 17) % 64) : 3) * MIB,
                    videoBytes: kind === "kiln" && idx === 0 ? 16 * MIB : 0,
                  })),
              )
            : [];
      mods.sort((a, b) => b.ramBytes - a.ramBytes || a.name.localeCompare(b.name));

      const modsSum = mods.reduce((acc, m) => acc + m.ramBytes, 0);
      const totalRamBytes = kilnBaseBytes + modsSum;
      const effectTextureBytes = mods.reduce((acc, m) => acc + m.videoBytes, 0);
      const effectTextureCount = mods.filter((m) => m.videoBytes > 0).length * 4;
      const effectVideoAddedBytes = effectTextureBytes > 0 ? Math.max(48 * MIB, effectTextureBytes + 16 * MIB) : 0;
      const modSetHash = `${prof?.id ?? "none"}:${scenario.mode}:${mods.map((m) => `${m.kind}/${m.id}:${m.ramBytes}`).join(",")}`;
      const extra = scenario.extraShortBytes ?? 0;

      const hasRecord = !!gameId && scenario.mode !== "norecord";
      let ram: PoolCheck | null = null;
      let commit: PoolCheck | null = null;
      let video: PoolCheck | null = null;
      let ramIncludesSwap = false;
      let unifiedPool = false;

      if (hasRecord) {
        const needRam = Math.round(9.0 * GIB) + totalRamBytes;
        const needCommit = Math.round(9.8 * GIB) + totalRamBytes + 512 * MIB;
        const needVideo = Math.round(7.8 * GIB);

        if (scenario.mode === "ram") {
          ram = pool(Math.max(0, Math.round(9.1 * GIB) - extra), Math.round(10.9 * GIB));
          commit = pool(20 * GIB, needCommit);
          video = pool(10 * GIB, needVideo, 1.2 * GIB);
        } else if (scenario.mode === "commit") {
          ram = pool(14 * GIB, needRam);
          commit = pool(Math.max(0, Math.round(9.1 * GIB) - extra), Math.round(11.4 * GIB));
          video = pool(10 * GIB, needVideo, 1.2 * GIB);
        } else if (scenario.mode === "video") {
          ram = pool(16 * GIB, needRam);
          commit = pool(24 * GIB, needCommit);
          video = pool(Math.max(0, Math.round(5.2 * GIB) - extra), needVideo, Math.round(3.2 * GIB));
        } else if (scenario.mode === "deck") {
          ramIncludesSwap = true;
          unifiedPool = true;
          ram = pool(Math.max(0, Math.round(9.5 * GIB) - extra), Math.round(12.4 * GIB));
        } else if (scenario.mode === "proton") {
          ramIncludesSwap = true;
          ram = pool(Math.max(0, Math.round(8.5 * GIB) - extra), Math.round(10.8 * GIB));
          video = pool(10 * GIB, needVideo, 0.8 * GIB);
        } else if (scenario.mode === "all") {
          ram = pool(Math.max(0, Math.round(9.1 * GIB) - extra), Math.round(10.9 * GIB));
          commit = pool(Math.max(0, Math.round(9.1 * GIB) - extra), Math.round(11.4 * GIB));
          video = pool(Math.max(0, Math.round(5.2 * GIB) - extra), needVideo, Math.round(3.2 * GIB));
        } else {
          ram = pool(20 * GIB, needRam);
          commit = pool(28 * GIB, needCommit);
          video = pool(10 * GIB, needVideo, 0.8 * GIB);
        }
      }

      const maxShortBytes = Math.max(
        ram?.isShort ? ram.shortBytes : 0,
        commit?.isShort ? commit.shortBytes : 0,
        video?.isShort ? video.shortBytes : 0,
      );
      const anyShort = maxShortBytes >= GIB;
      const enabled = settings().memoryNotice !== false;
      const ack = gameId ? acks.get(gameId) : undefined;
      let showNote = anyShort;
      let confirmCommit = !!(commit?.isShort);
      let quietReason: string | null = null;

      if (anyShort) {
        if (!enabled) {
          showNote = false;
          confirmCommit = false;
          quietReason = "disabled";
        } else if (ack && ack.modSetHash === modSetHash && maxShortBytes < ack.shownGapBytes + GAP_GROWTH) {
          showNote = false;
          confirmCommit = false;
          quietReason = "shown";
        }
      }

      const notice: MemoryNotice = {
        profile: {
          profileId: prof?.id ?? null,
          profileName: prof?.name ?? null,
          totalRamBytes,
          kilnBaseBytes,
          effectVideoAddedBytes,
          effectTextureBytes,
          effectTextureCount,
          mods,
          modSetHash,
          diskContainer: scenario.diskContainer ?? false,
        },
        hasRecord,
        ram,
        ramIncludesSwap,
        unifiedPool,
        commit,
        video,
        maxShortBytes,
        showNote,
        confirmCommit,
        quietReason,
      };
      return notice;
    },
    memory_notice_ack: (args) => {
      const gameId = String(args.gameId ?? "");
      const modSetHash = String(args.modSetHash ?? "");
      const maxShortBytes = Number(args.maxShortBytes ?? 0);
      if (gameId) acks.set(gameId, { modSetHash, shownGapBytes: maxShortBytes });
      return null;
    },
  };
}
