// Unit tests for 0.2.0-dev.33.10 vanilla-safety save guard: version comparison, world matching,
// launchWithPreflight vanilla guard flow, and 11-locale translation coverage.
import { describe, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import type { LaunchResult, LogicalSaveSlot, VoxelEnvelopeReport, WorldVoxelEnvelope } from "../src/api/commands";
import en from "../src/i18n/en.json";
import { fill, flatten, placeholderTokens, pluralBase, pluralCount, rawIn } from "../src/i18n/format";
import { canFallBack } from "../src/api/fallback";
import { isOlder } from "../src/shell/runtimeChange";
import { isCanceledStart, launchWithPreflight, type StartIo } from "../src/shell/sfiWarnings";
import {
  compareKilnVersions,
  formatOvergrownWorld,
  isBelowDynamicVoxelStore,
  matchWorldEnvelope,
  MIN_SAFE_KILN_VERSION,
} from "../src/shell/voxelGuard";

const OVERGROWN_WORLD: WorldVoxelEnvelope = {
  displayName: "Mega Citadel",
  file: "world0.ksd",
  path: "/steam/userdata/12345/1203620/remote/world0.ksd",
  steamId: "12345",
  baseCount: 35,
  uniqueL6Chunks: 34_012,
  estimatedL6Mib: 31.8,
  exceedsVanilla: true,
};

const REPORT_OVERGROWN: VoxelEnvelopeReport = {
  worlds: [OVERGROWN_WORLD],
  chunkThreshold: 25_000,
  mibThreshold: 26.0,
  minSafeKilnVersion: MIN_SAFE_KILN_VERSION,
};

const REPORT_EMPTY: VoxelEnvelopeReport = {
  worlds: [],
  chunkThreshold: 25_000,
  mibThreshold: 26.0,
  minSafeKilnVersion: MIN_SAFE_KILN_VERSION,
};

const OK_LAUNCH: LaunchResult = {
  via: "steam",
  mode: "vanilla",
  pid: 4242,
  backup: null,
  activation: null,
};

describe("voxelGuard version comparison", () => {
  test("classifies Kiln versions around 0.2.0-dev.33.10 accurately", () => {
    expect(isBelowDynamicVoxelStore("0.2.0-dev.32.38")).toBe(true);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.9")).toBe(true);
    expect(isBelowDynamicVoxelStore("v0.2.0-dev.33.9")).toBe(true);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.10-beta.1")).toBe(true);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.10+beta.2")).toBe(true);
    expect(isBelowDynamicVoxelStore("0.1.9+20261101.a41c2d0")).toBe(true);

    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.10")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.10+20261216.abc1234")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.11")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.34")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.34.0")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.3.0-dev.1")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.3.0")).toBe(false);
    expect(isBelowDynamicVoxelStore("invalid-version")).toBe(false);
    expect(isBelowDynamicVoxelStore("")).toBe(false);
    expect(isBelowDynamicVoxelStore("   ")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0--dev")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.+2.0")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.9 extra")).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.33.10+")).toBe(false);
  });

  test("uses numeric dev precedence even when the installed bundle left the library", () => {
    expect(isOlder("0.2.0-dev.33.9+20261217.abc", "0.2.0-dev.33.10+20261216.def", [])).toBe(true);
    expect(isOlder("0.2.0-dev.33.11+20261215.abc", "0.2.0-dev.33.10+20261216.def", [])).toBe(false);
    expect(isBelowDynamicVoxelStore("0.2.0-dev.32.999999999999999999999")).toBe(true);
    for (const suffix of ["beta", "beta.x", "beta.0", "beta.03", "beta.1.2"]) {
      expect(compareKilnVersions(MIN_SAFE_KILN_VERSION + "+" + suffix, MIN_SAFE_KILN_VERSION)).toBe(0);
    }
    for (const bad of ["0.2.0-dev.33.09", "0.2.0-dev.33.9+", "0.2.0-dev.33.9+foo..bar", "0.2.0-dev.33.9!", "0.2.0-dev.33.9+a+b"]) {
      expect(compareKilnVersions(bad, MIN_SAFE_KILN_VERSION)).toBeNull();
    }
  });

  test("orders dev and beta versions consistently with Rust compare_kiln_versions", () => {
    expect(compareKilnVersions("0.2.0-dev.33.9", "0.2.0-dev.33.10-beta.1")).toBe(-1);
    expect(compareKilnVersions("0.2.0-dev.33.10-beta.1", "0.2.0-dev.33.10")).toBe(-1);
    expect(compareKilnVersions("0.2.0-dev.33.10-beta.2", "0.2.0-dev.33.10-beta.10")).toBe(-1);
    expect(compareKilnVersions("0.2.0-dev.33.10", "0.2.0-dev.33.10+20261216.abc")).toBe(0);
    expect(compareKilnVersions("0.2.0-dev.33.10", "0.2.0-dev.33.11")).toBe(-1);
    expect(compareKilnVersions("0.2.0-dev.33.11", "0.2.0-dev.34.0")).toBe(-1);
    expect(compareKilnVersions("0.2.0-dev.34.0", "0.2.0")).toBe(-1);
    expect(compareKilnVersions("bogus", "0.2.0-dev.33.10")).toBeNull();
    expect(compareKilnVersions("", "0.2.0-dev.33.10")).toBeNull();
    expect(compareKilnVersions("0.2.0--dev", "0.2.0-dev.33.10")).toBeNull();
    expect(compareKilnVersions("0.+2.0", "0.2.0-dev.33.10")).toBeNull();
    expect(compareKilnVersions("0.2.0-dev.33.9 extra", "0.2.0-dev.33.10")).toBeNull();
    expect(compareKilnVersions("0.2.0-dev.33.10+", "0.2.0-dev.33.10")).toBeNull();
  });
});

describe("voxelGuard world formatting and Saves slot matching", () => {
  test("formats world label cleanly in English", () => {
    const enTable = flatten(en);
    const tEn = (key: string, ...values: unknown[]) => fill(rawIn(enTable, key, pluralCount(values), "en")!, values, "en");
    const formatted = formatOvergrownWorld(OVERGROWN_WORLD, tEn as never);
    expect(formatted).toBe("Mega Citadel (35 altars, ~34,000 chunks)");

    expect(formatOvergrownWorld({ ...OVERGROWN_WORLD, baseCount: 1 }, tEn as never)).toBe("Mega Citadel (1 altar, ~34,000 chunks)");
    const unnamed = formatOvergrownWorld({ ...OVERGROWN_WORLD, displayName: null }, tEn as never);
    expect(unnamed).toBe("world0.ksd (35 altars, ~34,000 chunks)");
  });

  test("matches logical world slots by path or file + steamId and skips characters", () => {
    const slot: LogicalSaveSlot = {
      kind: "world",
      format: "ksd",
      slotKey: "world0",
      slotIndex: 0,
      primaryFile: "world0.ksd",
      primaryPath: "C:\\steam\\userdata\\12345\\1203620\\remote\\world0.ksd",
      files: ["world0.ksd"],
      fileCount: 1,
      modified: "2026-12-16T00:00:00Z",
      size: 1024,
      steamId: "12345",
      steamCloud: true,
      dirLabel: "steam-12345",
      subdir: "",
      hasKilnData: false,
      kilnDataFiles: 0,
    };
    expect(matchWorldEnvelope(slot, [OVERGROWN_WORLD])).toEqual(OVERGROWN_WORLD);
    expect(matchWorldEnvelope({ ...slot, kind: "character" }, [OVERGROWN_WORLD])).toBeUndefined();
    expect(matchWorldEnvelope({ ...slot, primaryFile: "world1.ksd", primaryPath: "/other/world1.ksd" }, [OVERGROWN_WORLD])).toBeUndefined();

    // Local saves (steamId === null) in separate folders with the same filename must only match by normalized path.
    const localOvergrown: WorldVoxelEnvelope = {
      ...OVERGROWN_WORLD,
      steamId: null,
      path: "C:\\Users\\Alice\\Saved Games\\keen games\\Enshrouded\\0\\world0.ksd",
    };
    const localSlotSame: LogicalSaveSlot = {
      ...slot,
      steamId: null,
      steamCloud: false,
      dirLabel: "local",
      subdir: "0",
      primaryPath: "C:/Users/Alice/Saved Games/keen games/Enshrouded/0/world0.ksd",
    };
    const localSlotOther: LogicalSaveSlot = {
      ...localSlotSame,
      subdir: "1",
      primaryPath: "C:/Users/Alice/Saved Games/keen games/Enshrouded/1/world0.ksd",
    };
    expect(matchWorldEnvelope(localSlotSame, [localOvergrown])).toEqual(localOvergrown);
    expect(matchWorldEnvelope(localSlotOther, [localOvergrown])).toBeUndefined();
  });
});

describe("launchWithPreflight vanilla voxel guard", () => {
  function makeIo(report: VoxelEnvelopeReport, played: string[]): StartIo {
    return {
      backUpSaves: async () => true,
      voxelEnvelope: async () => report,
      play: async (g, req) => {
        played.push(`${g}:${req.mode}`);
        return { ...OK_LAUNCH, mode: req.mode };
      },
      confirm: async () => OK_LAUNCH,
      cancel: async () => true,
    };
  }

  test("cancels vanilla launch cleanly when overgrown world exists and player cancels", async () => {
    const played: string[] = [];
    let askedWith: VoxelEnvelopeReport | null = null;
    try {
      await launchWithPreflight(
        "client-steam",
        { mode: "vanilla", profileId: null },
        async () => true,
        makeIo(REPORT_OVERGROWN, played),
        async () => true,
        async () => true,
        async (_gid, r) => {
          askedWith = r;
          return false;
        },
      );
      throw new Error("expected cancellation");
    } catch (e) {
      expect(isCanceledStart(e)).toBe(true);
    }
    expect(askedWith).toEqual(REPORT_OVERGROWN);
    expect(played).toEqual([]);
  });

  test("proceeds with vanilla launch when player explicitly confirms", async () => {
    const played: string[] = [];
    let asked = 0;
    const res = await launchWithPreflight(
      "client-steam",
      { mode: "vanilla", profileId: null },
      async () => true,
      makeIo(REPORT_OVERGROWN, played),
      async () => true,
      async () => true,
      async () => {
        asked++;
        return true;
      },
    );
    expect(asked).toBe(1);
    expect(res.mode).toBe("vanilla");
    expect(played).toEqual(["client-steam:vanilla"]);
  });

  test("stays completely silent when no local world exceeds vanilla", async () => {
    const played: string[] = [];
    let asked = 0;
    const res = await launchWithPreflight(
      "client-steam",
      { mode: "vanilla", profileId: null },
      async () => true,
      makeIo(REPORT_EMPTY, played),
      async () => true,
      async () => true,
      async () => {
        asked++;
        return false;
      },
    );
    expect(asked).toBe(0);
    expect(res.mode).toBe("vanilla");
    expect(played).toEqual(["client-steam:vanilla"]);
  });

  test("does not run vanilla voxel guard on normal Kiln profile launches", async () => {
    const played: string[] = [];
    let scanned = 0;
    const io: StartIo = {
      ...makeIo(REPORT_OVERGROWN, played),
      voxelEnvelope: async () => {
        scanned++;
        return REPORT_OVERGROWN;
      },
    };
    const res = await launchWithPreflight(
      "client-steam",
      { mode: "profile", profileId: "default" },
      async () => true,
      io,
      async () => true,
      async () => true,
      async () => false,
    );
    expect(scanned).toBe(0);
    expect(res.mode).toBe("profile");
  });

  test("a failed scan asks before launching and distinguishes uncertainty from affected worlds", async () => {
    const played: string[] = [];
    let asked = 0;
    expect(canFallBack("saves_voxel_envelope")).toBe(false);
    const io: StartIo = {
      ...makeIo(REPORT_OVERGROWN, played),
      voxelEnvelope: async () => {
        throw new Error("IPC unavailable");
      },
    };
    await expect(launchWithPreflight("client-steam", { mode: "vanilla" }, async () => true, io,
      async () => true, async () => true, async (_gameId, report) => {
        asked++;
        expect(report.incomplete).toBe(true);
        expect(report.worlds).toEqual([]);
        return false;
      })).rejects.toMatchObject({ code: "canceled" });
    expect(asked).toBe(1);
    expect(played).toEqual([]);

    const partial = { ...REPORT_EMPTY, incomplete: true };
    await launchWithPreflight("client-steam", { mode: "vanilla" }, async () => true, makeIo(partial, played),
      async () => true, async () => true, async (_gameId, report) => {
        asked++;
        expect(report).toEqual(partial);
        return true;
      });
    expect(asked).toBe(2);
    expect(played).toEqual(["client-steam:vanilla"]);
  });
});

describe("voxelGuard i18n parity across all 11 locales", () => {
  test("every locale defines and translates all voxelGuard and saves badge keys with exact placeholders", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    const english = flatten(en);
    const files = readdirSync(dir).filter((n) => n.endsWith(".json")).sort();
    expect(files.length).toBe(11);

    for (const name of files) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const rules = new Intl.PluralRules(tag);
      const forms = new Set(["other", ...[0, 1, 2, 5, 11, 21].map((n) => rules.select(n))]);

      const scoped = (k: string) => k.startsWith("voxelGuard.") || k.startsWith("saves.needsKiln") || k.includes("voxel-store");
      const required = Object.keys(english).filter(scoped).flatMap(k =>
        k.endsWith(".one") ? [] : k.endsWith(".other") ? [...forms].map(f => pluralBase(k) + "." + f) : [k]);
      expect(Object.keys(table).filter(scoped).sort(), name).toEqual(required.sort());
      for (const [key, text] of Object.entries(english)) {
        if (!scoped(key)) continue;
        if (key.endsWith(".one")) continue;
        const keys = key.endsWith(".other") ? [...forms].map((f) => key.slice(0, -5) + f) : [key];
        for (const k of keys) {
          expect(table[k]?.trim(), `${name} ${k}`).toBeTruthy();
          expect(placeholderTokens(table[k]).sort(), `${name} ${k}`).toEqual(placeholderTokens(english[k] ?? text).sort());
        }
      }
      if (tag !== "en") {
        expect(table["voxelGuard.vanilla.title"], `${name} translated`).not.toBe(english["voxelGuard.vanilla.title"]);
        expect(table["voxelGuard.rollback.title"], `${name} translated`).not.toBe(english["voxelGuard.rollback.title"]);
        expect(table["saves.needsKilnBadge"], `${name} translated`).not.toBe(english["saves.needsKilnBadge"]);
      }
    }
  });
});
