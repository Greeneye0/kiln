// Pre-Play memory notice logic, launch flow integration, and all-locale wording checks (Kiln 1.0).
// Verifies the three hard rules:
// 1. Nothing ever refuses a start (RAM/VRAM notes are passive; only Windows commit asks to confirm; errors/timeouts pass).
// 2. No player-facing string in any of the 11 languages suggests turning off, disabling, uninstalling, or removing a mod.
// 3. Unreadable or missing values say nothing instead of guessing.
import { beforeEach, describe, expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import type { LaunchRequest, LaunchResult, MemoryNotice, PoolCheck } from "../src/api/commands";
import { setLanguage, t } from "../src/i18n";
import { fmtMemory, memoryNoticeLines } from "../src/shell/memoryNotice";
import {
  askMemoryCommit,
  isCanceledStart,
  launchWithPreflight,
  mountStartWarningHost,
  useStartWarnings,
  type StartIo,
} from "../src/shell/sfiWarnings";

const MIB = 1024 * 1024;
const GIB = 1024 * 1024 * 1024;
const REQ: LaunchRequest = { mode: "profile", profileId: "ember-run" };
const okResult = (gameId: string): LaunchResult => ({
  gameId, mode: "profile", nonce: null, backup: null, uri: "", started: "",
});

function makePool(freeBytes: number, needBytes: number, heldByOthersBytes?: number): PoolCheck {
  const shortBytes = Math.max(0, needBytes - freeBytes);
  return {
    freeBytes,
    needBytes,
    shortBytes,
    isShort: shortBytes >= GIB,
    ...(heldByOthersBytes !== undefined ? { heldByOthersBytes } : {}),
  };
}

function baseNotice(overrides: Partial<MemoryNotice> = {}): MemoryNotice {
  return {
    profile: {
      profileId: "ember-run",
      profileName: "Ember run",
      totalRamBytes: 1850 * MIB,
      kilnBaseBytes: 450 * MIB,
      effectVideoAddedBytes: 120 * MIB,
      effectTextureBytes: 104 * MIB,
      effectTextureCount: 6,
      mods: [{ id: "mounts", name: "Highland Mounts", kind: "kiln", ramBytes: 1400 * MIB, videoBytes: 104 * MIB }],
      modSetHash: "h1",
      diskContainer: false,
    },
    hasRecord: true,
    ram: makePool(16 * GIB, 11 * GIB),
    ramIncludesSwap: false,
    unifiedPool: false,
    commit: makePool(24 * GIB, 12 * GIB),
    video: makePool(10 * GIB, 7 * GIB, 512 * MIB),
    maxShortBytes: 0,
    showNote: false,
    confirmCommit: false,
    quietReason: null,
    ...overrides,
  };
}

beforeEach(() => {
  setLanguage("en");
  useStartWarnings.setState({ asks: [], hosts: 0 });
});

describe("fmtMemory", () => {
  test("formats MB below 1 GiB and one-decimal GB at or above 1 GiB", () => {
    expect(fmtMemory(0)).toBe("0 MB");
    expect(fmtMemory(-100)).toBe("0 MB");
    expect(fmtMemory(Number.NaN)).toBe("0 MB");
    expect(fmtMemory(450 * MIB)).toBe("450 MB");
    expect(fmtMemory(GIB)).toBe("1.0 GB");
    expect(fmtMemory(Math.round(2.9 * GIB))).toBe("2.9 GB");
  });
});

describe("memoryNoticeLines", () => {
  test("returns no lines when nothing is >= 1 GB short", () => {
    const n = baseNotice({ ram: makePool(10.2 * GIB, 11.0 * GIB) }); // 0.8 GB short
    expect(memoryNoticeLines(n, t)).toEqual([]);
  });

  test("distinguishes Windows RAM, Proton RAM+swap, and Steam Deck unified pool", () => {
    const win = memoryNoticeLines(baseNotice({ ram: makePool(9.1 * GIB, 10.9 * GIB) }), t);
    expect(win).toHaveLength(1);
    expect(win[0].kind).toBe("ram");
    expect(win[0].severity).toBe("info");
    expect(win[0].text).toContain("9.1 GB");
    expect(win[0].text).toContain("10.9 GB");

    const proton = memoryNoticeLines(baseNotice({ ramIncludesSwap: true, ram: makePool(8.5 * GIB, 10.8 * GIB) }), t);
    expect(proton[0].text).toContain("memory and swap");

    const deck = memoryNoticeLines(baseNotice({ unifiedPool: true, ramIncludesSwap: true, ram: makePool(9.5 * GIB, 12.4 * GIB) }), t);
    expect(deck[0].text).toContain("Steam Deck");
    expect(deck[0].text).toContain("shared memory");
  });

  test("marks Windows commit shortage as warn and names page file management", () => {
    const lines = memoryNoticeLines(baseNotice({ commit: makePool(9.1 * GIB, 11.4 * GIB) }), t);
    expect(lines).toHaveLength(1);
    expect(lines[0].kind).toBe("commit");
    expect(lines[0].severity).toBe("warn");
    expect(lines[0].text).toContain("page file");
  });

  test("a graphics budget does not measure what other programs hold", () => {
    const lines = memoryNoticeLines(baseNotice({ video: makePool(5.2 * GIB, 7.8 * GIB, 3.2 * GIB) }), t);
    expect(lines[0].kind).toBe("video");
    expect(lines[0].text).toContain("5.2 GB");
    expect(lines[0].text).toContain("7.8 GB");
    expect(lines[0].text).not.toContain("3.2 GB");
  });
});

describe("launchWithPreflight memory check integration", () => {
  function makeIo(notice: () => Promise<MemoryNotice | null>) {
    const calls: string[] = [];
    const io: StartIo = {
      memoryNotice: notice,
      memoryNoticeAck: async (g, h, gap) => { calls.push(`ack ${g} ${h} ${gap}`); },
      play: async (g, r) => { calls.push(`play ${g} ${r.mode}`); return okResult(g); },
      confirm: async () => { throw new Error("unexpected confirm"); },
      cancel: async () => true,
    };
    return { io, calls };
  }

  test("RAM or graphics shortage never asks to confirm and starts immediately (acks passive note)", async () => {
    const n = baseNotice({
      ram: makePool(9 * GIB, 11 * GIB),
      maxShortBytes: 2 * GIB,
      showNote: true,
      confirmCommit: false,
    });
    const { io, calls } = makeIo(async () => n);
    let asked = false;
    await launchWithPreflight("a", REQ, async () => true, io, async () => true, async () => true, async () => true, async () => {
      asked = true;
      return false;
    });
    expect(asked).toBe(false);
    expect(calls).toEqual([`ack a h1 ${2 * GIB}`, "play a profile"]);
  });

  test("short Windows commit limit asks once: Cancel stops the start, Start anyway acks and launches", async () => {
    const n = baseNotice({
      commit: makePool(9 * GIB, 11.4 * GIB),
      maxShortBytes: Math.round(2.4 * GIB),
      showNote: true,
      confirmCommit: true,
    });
    const c1 = makeIo(async () => n);
    const err = await launchWithPreflight("a", REQ, async () => true, c1.io, async () => true, async () => true, async () => true, async () => false).catch((x) => x);
    expect(isCanceledStart(err)).toBe(true);
    expect(c1.calls).toEqual([]);

    const c2 = makeIo(async () => n);
    await launchWithPreflight("a", REQ, async () => true, c2.io, async () => true, async () => true, async () => true, async () => true);
    expect(c2.calls).toEqual([`ack a h1 ${Math.round(2.4 * GIB)}`, "play a profile"]);
  });

  test("errors or missing dialog host never refuse a start", async () => {
    const c1 = makeIo(async () => { throw new Error("probe failed"); });
    await launchWithPreflight("a", REQ, async () => true, c1.io);
    expect(c1.calls).toEqual(["play a profile"]);

    // With no dialog host mounted, askMemoryCommit returns true immediately.
    const n = baseNotice({ commit: makePool(8 * GIB, 11 * GIB), maxShortBytes: 3 * GIB, showNote: true, confirmCommit: true });
    expect(await askMemoryCommit("a", n)).toBe(true);

    // If a mounted host unmounts while waiting, the memory confirm resolves true (never blocks).
    const unmount = mountStartWarningHost();
    const pending = askMemoryCommit("a", n);
    expect(useStartWarnings.getState().asks.map((a) => a.kind)).toEqual(["memory-commit"]);
    unmount();
    expect(await pending).toBe(true);
  });

  test("a probe that never answers cannot keep Play waiting", async () => {
    const { io, calls } = makeIo(() => new Promise(() => {}));
    await launchWithPreflight("a", REQ, async () => true, io);
    expect(calls).toEqual(["play a profile"]);
  });

  test("vanilla and no-mods launches skip the mod memory check", async () => {
    let checked = false;
    const { io, calls } = makeIo(async () => { checked = true; return baseNotice({ confirmCommit: true }); });
    await launchWithPreflight("a", { mode: "vanilla" }, async () => true, io);
    await launchWithPreflight("a", { mode: "no-mods" }, async () => true, io);
    expect(checked).toBe(false);
    expect(calls).toEqual(["play a vanilla", "play a no-mods"]);
  });
});

describe("wording invariant across all 11 languages", () => {
  const LOCALES = ["en", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"] as const;
  const I18N_DIR = join(import.meta.dirname, "..", "src", "i18n");

  function collectStrings(value: unknown, prefix = ""): [string, string][] {
    if (typeof value === "string") return [[prefix, value]];
    if (value && typeof value === "object") {
      return Object.entries(value as Record<string, unknown>).flatMap(([k, v]) =>
        collectStrings(v, prefix ? `${prefix}.${k}` : k),
      );
    }
    return [];
  }

  // Words that would suggest turning off, disabling, uninstalling, or removing a mod — never allowed in memory notices.
  const FORBIDDEN: Record<(typeof LOCALES)[number], RegExp[]> = {
    en: [/\bremove\b/i, /\bturn off\b/i, /\bswitch off\b/i, /\buninstall\b/i, /\bdisable\b/i],
    de: [/deaktivier/i, /entfern/i, /deinstallier/i, /ausschalt/i, /abschalt/i],
    es: [/desactiv/i, /desinstal/i, /elimin/i, /quitar/i, /apagar/i],
    fr: [/désactiv/i, /désinstal/i, /supprim/i, /retirer/i, /enlever/i],
    it: [/disattiv/i, /disinstal/i, /rimuov/i, /elimin/i, /spegn/i],
    ja: [/無効/, /削除/, /アンインストール/, /オフに/],
    ko: [/비활성/, /제거/, /삭제/, /끄기/, /끄세요/],
    pl: [/wyłącz/i, /usuń/i, /usunąć/i, /odinstal/i],
    "pt-BR": [/desativ/i, /desinstal/i, /remov/i, /deslig/i],
    ru: [/выключ/i, /отключ/i, /удал/i, /деинстал/i],
    "zh-CN": [/禁用/, /移除/, /卸载/, /删除/, /关闭模组/],
  };

  test("every locale has all memoryNotice strings and never suggests disabling or removing a mod", () => {
    const enJson = JSON.parse(readFileSync(join(I18N_DIR, "en.json"), "utf8")) as Record<string, unknown>;
    const enKeys = collectStrings(enJson.memoryNotice, "memoryNotice").map(([k]) => k).sort();
    expect(enKeys.length).toBeGreaterThanOrEqual(25);

    for (const tag of LOCALES) {
      const json = JSON.parse(readFileSync(join(I18N_DIR, `${tag}.json`), "utf8")) as Record<string, unknown>;
      const memEntries = collectStrings(json.memoryNotice, "memoryNotice");
      const strings = Object.fromEntries(memEntries);
      for (const key of ["note.commit", "dialog.commitBody"]) {
        expect(strings["memoryNotice." + key].match(/\{pageFile\}/g)).toHaveLength(1);
      }
      expect(strings["memoryNotice.pageFile.link"].length).toBeGreaterThan(1);
      expect(memEntries.map(([k]) => k).sort()).toEqual(enKeys);

      const settings = json.settings as { launcher?: Record<string, string>; rows?: Record<string, string> };
      const allEntries: [string, string][] = [
        ...memEntries,
        ["settings.launcher.memoryNotice", settings.launcher?.memoryNotice ?? ""],
        ["settings.rows.memoryNotice", settings.rows?.memoryNotice ?? ""],
        ["settings.rows.memoryNoticeMore", settings.rows?.memoryNoticeMore ?? ""],
      ];

      for (const [key, text] of allEntries) {
        expect(text.trim().length, `${tag}:${key} must be non-empty`).toBeGreaterThan(0);
        for (const pat of FORBIDDEN[tag]) {
          expect(pat.test(text), `${tag}:${key} matched forbidden mod-removal wording ${pat}: ${text}`).toBe(false);
        }
      }
    }
  });
});
