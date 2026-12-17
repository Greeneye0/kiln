// Unit tests for HTR's Profiles UI improvements:
// - all 11 locale files carry every new/updated guided dialog, summary banner & nav.profiles key with exact placeholders
// - mock mode profile_create + saves_profile_set_isolation takes an automatic ProfileSwap backup for both copy-current
//   and empty Own saves on inactive profiles and refuses while the game is running
import { expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import type { Profile, ProfileSavesStatus, ProfileSummary, SaveBackup, SetIsolationResult } from "../src/api/commands";
import { flatten, placeholders } from "../src/i18n/format";

function ensureStorage() {
  const store = new Map<string, string>();
  (globalThis as { localStorage?: unknown }).localStorage ??= {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => void store.set(k, v),
    removeItem: (k: string) => void store.delete(k),
  };
}

const REQUIRED_KEYS = [
  "nav.profiles",
  "settings.rows.tabsMore",
  "profilesSettings.saveAs",
  "profilesSettings.saveAsTitle",
  "profilesSettings.createEmpty",
  "profilesSettings.createEmptyTitle",
  "profilesSettings.createEmptyHint",
  "profilesSettings.createEmptyLoadHint",
  "profilesSettings.createdLocal",
  "profilesSettings.createdLocalDetail",
  "profilesSettings.savesChoiceHint",
  "profilesSettings.savesChoiceShared",
  "profilesSettings.savesChoiceSharedHint",
  "profilesSettings.savesChoiceCopy",
  "profilesSettings.savesChoiceCopyHint",
  "profilesSettings.savesChoiceEmpty",
  "profilesSettings.savesChoiceEmptyHint",
  "profilesSettings.autoBackupNote",
  "profilesSettings.loadNow",
  "profilesSettings.loadNowHintCopy",
  "profilesSettings.loadNowHint",
  "profilesSettings.ownSavesFailed",
  "profilesSettings.loadNowFailed",
  "profilesSettings.summaryTitleCopyLoaded",
  "profilesSettings.summaryTitleCopy",
  "profilesSettings.summaryTitleEmptyLoaded",
  "profilesSettings.summaryTitleEmpty",
  "profilesSettings.summaryWhatCopy",
  "profilesSettings.summaryWhatEmpty",
  "profilesSettings.summarySavesShared",
  "profilesSettings.summarySavesCopy",
  "profilesSettings.summarySavesEmpty",
  "profilesSettings.summaryBackupMade",
  "profilesSettings.summaryBackupUntouched",
  "profilesSettings.summaryReturnLoaded",
  "profilesSettings.summaryReturnLoadedNone",
  "profilesSettings.summaryReturnStayed",
  "profilesSettings.summaryReturnStayedNone",
  "profilesSettings.openSaves",
] as const;

test("all 11 locale files translate every guided Profiles UI and optional tab key with matching placeholders", () => {
  const dir = join(import.meta.dirname, "..", "src", "i18n");
  const files = readdirSync(dir).filter((f) => f.endsWith(".json")).sort();
  expect(files).toHaveLength(11);
  const en = flatten(JSON.parse(readFileSync(join(dir, "en.json"), "utf8")));
  for (const file of files) {
    const table = flatten(JSON.parse(readFileSync(join(dir, file), "utf8")));
    for (const key of REQUIRED_KEYS) {
      expect(typeof table[key], `${file}: ${key}`).toBe("string");
      expect(table[key].trim().length, `${file}: ${key} non-empty`).toBeGreaterThan(0);
      expect(placeholders(table[key]).sort(), `${file}: ${key} placeholders`).toEqual(placeholders(en[key]).sort());
    }
  }
});

test("mock inactive Own saves setup takes an automatic backup for both copy-current and empty and refuses while running", async () => {
  ensureStorage();
  const { mockInvoke, mockStartOutside, mockStopGame } = await import("../src/api/mock");
  const gid = "client-steam";

  // 1. Copy with Own saves (copy-current): takes automatic backup + populates stash
  const copied = await mockInvoke<Profile>("profile_create", { name: "Own Copy Unit", copyFrom: "ember-run" });
  expect(copied.isolatedSaves).toBeFalsy();
  const isoCopy = await mockInvoke<SetIsolationResult>("saves_profile_set_isolation", {
    profileId: copied.id,
    gameId: gid,
    isolated: true,
    seedMode: "copy-current",
  });
  expect(isoCopy.profile.isolatedSaves).toBe(true);
  expect(isoCopy.backupId).toBeTruthy();
  const stCopy = isoCopy.status ?? (await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid }));
  const copiedStash = stCopy.stashedProfiles.find((s) => s.profileId === copied.id);
  expect(copiedStash).toBeDefined();
  expect(copiedStash!.files).toBeGreaterThan(0);

  // 2. Empty profile with Own saves (empty): refuses while running, takes automatic backup when stopped
  const fresh = await mockInvoke<Profile>("profile_create", { name: "Own Empty Unit", copyFrom: null });
  expect(Object.values(fresh.mods).flat()).toEqual([]);
  mockStartOutside(0, gid);
  try {
    for (const seedMode of ["copy-current", "empty"] as const) {
      await expect(
        mockInvoke("saves_profile_set_isolation", {
          profileId: fresh.id,
          gameId: gid,
          isolated: true,
          seedMode,
        }),
      ).rejects.toThrow();
    }
  } finally {
    mockStopGame(gid);
  }

  const isoEmpty = await mockInvoke<SetIsolationResult>("saves_profile_set_isolation", {
    profileId: fresh.id,
    gameId: gid,
    isolated: true,
    seedMode: "empty",
  });
  expect(isoEmpty.profile.isolatedSaves).toBe(true);
  expect(isoEmpty.backupId).toBeTruthy();
  const stEmpty = isoEmpty.status ?? (await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid }));
  const emptyStash = stEmpty.stashedProfiles.find((s) => s.profileId === fresh.id);
  expect(emptyStash).toBeDefined();
  expect(emptyStash!.files).toBe(0);

  // 3. Both automatic backups are recorded with distinct IDs in saves_backups and profile_list exposes isolatedSaves
  expect(isoCopy.backupId).not.toBe(isoEmpty.backupId);
  const backups = await mockInvoke<SaveBackup[]>("saves_backups", { gameId: gid });
  expect(backups.some((b) => b.id === isoCopy.backupId && b.reason === "profile-swap")).toBe(true);
  expect(backups.some((b) => b.id === isoEmpty.backupId && b.reason === "profile-swap")).toBe(true);

  const list = await mockInvoke<ProfileSummary[]>("profile_list", {});
  expect(list.find((p) => p.id === copied.id)?.isolatedSaves).toBe(true);
  expect(list.find((p) => p.id === fresh.id)?.isolatedSaves).toBe(true);
});

test("existing user navTabs upgrade cleanly without unexpectedly showing Profiles", async () => {
  const { NAV_MAIN } = await import("../src/shell/nav");
  const { allTabsShown, headerTabs, tabWanted } = await import("../src/shell/navTabs");
  // Pre-33.10 user who customized other tabs or even clicked "Show all" before `profiles` existed:
  const preUpgradeShowAll: Record<string, boolean> = {
    catalog: true, runtime: true, logs: true, doctor: true, conflicts: true,
    saves: true, editor: true, studio: true, servers: true, community: true,
  };
  expect(tabWanted("profiles", preUpgradeShowAll)).toBe(false);
  expect(tabWanted("profiles", { runtime: true, logs: false })).toBe(false);
  const visible = headerTabs(NAV_MAIN, { choices: preUpgradeShowAll, available: () => true }).map((n) => n.id);
  expect(visible).not.toContain("profiles");
  expect(allTabsShown(preUpgradeShowAll, NAV_MAIN.map((n) => n.id))).toBe(false);
});
