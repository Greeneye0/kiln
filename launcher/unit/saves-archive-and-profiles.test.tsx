// Red-first unit tests for per-profile worlds & characters and archive-to-free-slots.
import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider, QueryObserver } from "@tanstack/react-query";
import { readdirSync, readFileSync } from "node:fs";
import * as dom from "react-dom";
import { renderToStaticMarkup } from "react-dom/server";
import * as api from "../src/api/commands";
import { invalidateGame, qk } from "../src/api/hooks";
import {
  ProfileSavesBanner,
  ProfileSavesCard,
  RestoreArchiveModal,
  RestoreArchiveModalView,
  SteamCloudFreeWarning,
  formatNamedSlot,
  formatSlotLabel,
  restoreArchiveSlotsOptions,
} from "../src/components/SaveArchives";
import type {
  ArchiveSlotResult,
  LogicalSaveSlot,
  ProfileSavesStatus,
  RestoreArchiveResult,
  SaveArchive,
  SaveBackup,
  SetIsolationResult,
  SlotOccupancy,
} from "../src/api/commands";
import { backupReasonText } from "../src/components/SaveBackups";
import { t } from "../src/i18n";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";

function ensureStorage() {
  const store = new Map<string, string>();
  (globalThis as { localStorage?: unknown }).localStorage ??= {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => void store.set(k, v),
    removeItem: (k: string) => void store.delete(k),
  };
}

const backup = (o: Partial<SaveBackup>): SaveBackup => ({
  id: "x",
  created: "2026-12-08T00:00:00Z",
  reason: "launch",
  profileId: null,
  fingerprint: null,
  note: null,
  files: 1,
  bytes: 1,
  ...o,
});

test("profile-swap backup reason has a translated label", () => {
  expect(backupReasonText(backup({ reason: "profile-swap" }))).toBe(t("saveBackups.reason.profileSwap"));
});

test("slot label helper formats ksd, legacy hex, and legacy characters clearly", () => {
  expect(formatSlotLabel("world", "ksd", "world0", 0)).toContain("1");
  expect(formatSlotLabel("character", "ksd", "character2", 2)).toContain("3");
  expect(formatSlotLabel("world", "legacy-hex", "3ad85aea", 0)).toContain("3ad85aea");
  expect(formatSlotLabel("character", "legacy-characters", "characters", null)).toBeTruthy();
});

test("Steam Cloud warning and profile save status banner render clear safety guidance", () => {
  const cloudHtml = renderToStaticMarkup(<SteamCloudFreeWarning />);
  expect(cloudHtml).toContain("Steam Cloud");
  expect(cloudHtml).toContain("data-testid=\"steam-cloud-free-warning\"");

  const isolatedStatus: ProfileSavesStatus = {
    gameId: "client-steam",
    activeProfileId: "creative",
    activeProfileName: "Creative",
    isolated: true,
    liveOwner: { kind: "profile", profileId: "creative" },
    steamCloud: true,
    recoveryNote: "Recovered an interrupted swap.",
    pendingRecovery: false,
    stashedProfiles: [],
  };
  const isoHtml = renderToStaticMarkup(<ProfileSavesBanner status={isolatedStatus} />);
  expect(isoHtml).toContain("Creative");
  expect(isoHtml).toContain("Recovered an interrupted swap.");
  expect(isoHtml).toContain("data-testid=\"profile-saves-status\"");

  const sharedStatus: ProfileSavesStatus = {
    ...isolatedStatus,
    isolated: false,
    liveOwner: { kind: "shared" },
    recoveryNote: null,
  };
  const sharedHtml = renderToStaticMarkup(<ProfileSavesBanner status={sharedStatus} />);
  expect(sharedHtml.replace(/&amp;/g, "&")).toContain(t("profileSaves.sharedTitle"));

  // ProfileSavesCard action button explicitly names the active profile in both shared and isolated states.
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity } } });
  qc.setQueryData(qk.profileSaves("client-steam"), sharedStatus);
  const sharedCardHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ProfileSavesCard gameId="client-steam" />
    </QueryClientProvider>,
  );
  expect(sharedCardHtml).toContain("Use own saves for Creative");

  qc.setQueryData(qk.profileSaves("client-steam"), isolatedStatus);
  const isolatedCardHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ProfileSavesCard gameId="client-steam" />
    </QueryClientProvider>,
  );
  expect(isolatedCardHtml).toContain("Manage own saves for Creative");

  // Unset active profile ("No profile"): omits the per-profile action button and shows shared-no-profile guidance.
  const noProfileStatus: ProfileSavesStatus = {
    ...sharedStatus,
    activeProfileId: null,
    activeProfileName: null,
  };
  qc.setQueryData(qk.profileSaves("client-steam"), noProfileStatus);
  const noProfileHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ProfileSavesCard gameId="client-steam" />
    </QueryClientProvider>,
  );
  expect(noProfileHtml).not.toContain('data-testid="profile-saves-action"');
  expect(noProfileHtml.replace(/&#x27;/g, "'")).toContain(t("profileSaves.sharedDescNoProfile"));

  // Whitespace-only activeProfileName falls back cleanly to activeProfileId in both banner and card button.
  const blankNameStatus: ProfileSavesStatus = {
    ...isolatedStatus,
    activeProfileName: "   ",
  };
  qc.setQueryData(qk.profileSaves("client-steam"), blankNameStatus);
  const blankNameHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ProfileSavesCard gameId="client-steam" />
    </QueryClientProvider>,
  );
  expect(blankNameHtml).toContain("Manage own saves for creative");
  expect(blankNameHtml.replace(/&amp;/g, "&")).toContain(t("profileSaves.isolatedTitle", { name: "creative" }));
  qc.clear();
});

test("mock archive, free-slot, game-running refusal, slot-remapping restore, and delete work end to end", async () => {
  ensureStorage();
  const { mockInvoke, mockStartOutside, mockStopGame } = await import("../src/api/mock");
  const gid = "client-steam";

  const beforeSlots = await mockInvoke<LogicalSaveSlot[]>("saves_slots", { gameId: gid });
  const world = beforeSlots.find((s) => s.kind === "world");
  expect(world).toBeDefined();

  // Game running must refuse archiving with freeSlot: true
  mockStartOutside(0, gid);
  await expect(
    mockInvoke("saves_archive", {
      gameId: gid,
      path: world!.primaryPath,
      name: "Blocked While Running",
      note: null,
      freeSlot: true,
    }),
  ).rejects.toThrow();
  mockStopGame(gid);

  // Archive & free slot while stopped
  const arch = await mockInvoke<ArchiveSlotResult>("saves_archive", {
    gameId: gid,
    path: world!.primaryPath,
    name: "Main Realm",
    note: "need slot",
    freeSlot: true,
  });
  expect(arch.archive.name).toBe("Main Realm");
  expect(arch.archive.freedSlot).toBe(true);
  expect(arch.steamCloudWarning).toBe(true);
  expect(arch.freedFiles.length).toBeGreaterThan(0);

  const afterFree = await mockInvoke<LogicalSaveSlot[]>("saves_slots", { gameId: gid });
  expect(afterFree.some((s) => s.slotKey === world!.slotKey)).toBe(false);

  const archives = await mockInvoke<SaveArchive[]>("saves_archives", { gameId: gid });
  expect(archives.some((a) => a.id === arch.archive.id)).toBe(true);

  const opts = await mockInvoke<SlotOccupancy[]>("saves_archive_slots", {
    gameId: gid,
    archiveId: arch.archive.id,
  });
  expect(opts.length).toBeGreaterThan(0);
  const altFree = opts.find((o) => !o.occupied && o.slotKey !== world!.slotKey);
  expect(altFree).toBeDefined();

  // Game running must refuse restore
  mockStartOutside(0, gid);
  await expect(
    mockInvoke("saves_archive_restore", {
      gameId: gid,
      archiveId: arch.archive.id,
      targetSlot: altFree!.slotKey,
      allowOverwrite: false,
    }),
  ).rejects.toThrow();
  mockStopGame(gid);

  // Restore into a DIFFERENT slot (slot remapping!)
  const restored = await mockInvoke<RestoreArchiveResult>("saves_archive_restore", {
    gameId: gid,
    archiveId: arch.archive.id,
    targetSlot: altFree!.slotKey,
    allowOverwrite: false,
  });
  expect(restored.restoredSlot).toBe(altFree!.slotKey);
  expect(restored.steamCloudWarning).toBe(true);

  // Occupied slot without allowOverwrite is refused
  await expect(
    mockInvoke("saves_archive_restore", {
      gameId: gid,
      archiveId: arch.archive.id,
      targetSlot: altFree!.slotKey,
      allowOverwrite: false,
    }),
  ).rejects.toThrow();

  // Occupied slot WITH allowOverwrite succeeds and makes a safety backup
  const overwritten = await mockInvoke<RestoreArchiveResult>("saves_archive_restore", {
    gameId: gid,
    archiveId: arch.archive.id,
    targetSlot: altFree!.slotKey,
    allowOverwrite: true,
  });
  expect(overwritten.backupId).toBeTruthy();

  // Delete archive
  await mockInvoke("saves_archive_delete", { gameId: gid, archiveId: arch.archive.id });
  const afterDel = await mockInvoke<SaveArchive[]>("saves_archives", { gameId: gid });
  expect(afterDel.some((a) => a.id === arch.archive.id)).toBe(false);
});

test("mock per-profile save isolation defaults OFF, seeds empty/copy, and swaps on profile activation", async () => {
  ensureStorage();
  const { mockInvoke, mockStartOutside, mockStopGame } = await import("../src/api/mock");
  const gid = "client-steam";

  const st0 = await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid });
  expect(st0.isolated).toBe(false);
  expect(st0.liveOwner.kind).toBe("shared");

  // Create a new profile "Creative Test" (defaults to isolatedSaves = false)
  const created = await mockInvoke<{ id: string; isolatedSaves?: boolean }>("profile_create", {
    name: "Creative Test",
    copyFrom: null,
  });
  expect(created.isolatedSaves ?? false).toBe(false);

  // Activate it, then enable isolated saves with seedMode = "empty"
  await mockInvoke("profile_activate", { profileId: created.id, gameId: gid });

  // Refused while game is running
  mockStartOutside(0, gid);
  await expect(
    mockInvoke("saves_profile_set_isolation", {
      profileId: created.id,
      gameId: gid,
      isolated: true,
      seedMode: "empty",
    }),
  ).rejects.toThrow();
  mockStopGame(gid);

  const iso = await mockInvoke<SetIsolationResult>("saves_profile_set_isolation", {
    profileId: created.id,
    gameId: gid,
    isolated: true,
    seedMode: "empty",
  });
  expect(iso.profile.isolatedSaves).toBe(true);
  expect(iso.status?.isolated).toBe(true);
  expect(iso.status?.liveOwner).toEqual({ kind: "profile", profileId: created.id });

  const creativeSlots = await mockInvoke<LogicalSaveSlot[]>("saves_slots", { gameId: gid });
  expect(creativeSlots.length).toBe(0);

  // Switch back to a shared profile -> shared worlds return!
  await mockInvoke("profile_activate", { profileId: "ember-run", gameId: gid });
  const backShared = await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid });
  expect(backShared.isolated).toBe(false);
  expect(backShared.liveOwner.kind).toBe("shared");
  const sharedSlots = await mockInvoke<LogicalSaveSlot[]>("saves_slots", { gameId: gid });
  expect(sharedSlots.length).toBeGreaterThan(0);

  // Clean up: disable isolation on Creative Test
  const off = await mockInvoke<SetIsolationResult>("saves_profile_set_isolation", {
    profileId: created.id,
    gameId: gid,
    isolated: false,
    seedMode: null,
  });
  expect(off.profile.isolatedSaves ?? false).toBe(false);

  // CopyCurrent on an INACTIVE profile while game is running must refuse!
  const inactive = await mockInvoke<{ id: string }>("profile_create", {
    name: "Inactive Copy Test",
    copyFrom: null,
  });
  mockStartOutside(0, gid);
  await expect(
    mockInvoke("saves_profile_set_isolation", {
      profileId: inactive.id,
      gameId: gid,
      isolated: true,
      seedMode: "copy-current",
    }),
  ).rejects.toThrow();
  mockStopGame(gid);
});

test("mock profile_save preserves isolatedSaves, gameId=null rules, and profile_delete clears stashes", async () => {
  ensureStorage();
  const { mockInvoke } = await import("../src/api/mock");
  const gid = "client-steam";
  const p2 = await mockInvoke<{ id: string }>("profile_create", {
    name: "Delete Guard Test",
    copyFrom: null,
  });

  // CopyCurrent without a gameId must refuse!
  await expect(
    mockInvoke("saves_profile_set_isolation", {
      profileId: p2.id,
      gameId: null,
      isolated: true,
      seedMode: "copy-current",
    }),
  ).rejects.toThrow();

  // Disable without gameId restores live saves owned by this profile back to shared
  await mockInvoke("saves_profile_set_isolation", {
    profileId: p2.id,
    gameId: gid,
    isolated: true,
    seedMode: "empty",
  });
  await mockInvoke("profile_activate", { profileId: p2.id, gameId: gid });
  await expect(mockInvoke("profile_delete", { profileId: p2.id })).rejects.toThrow();
  const offNoGame = await mockInvoke<SetIsolationResult>("saves_profile_set_isolation", {
    profileId: p2.id,
    gameId: null,
    isolated: false,
    seedMode: null,
  });
  expect(offNoGame.profile.isolatedSaves ?? false).toBe(false);
  expect((await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid })).liveOwner.kind).toBe("shared");
  await mockInvoke("profile_activate", { profileId: "ember-run", gameId: gid });

  // profile_save preserves isolatedSaves, and deleting an isolated profile clears stashedProfiles
  await mockInvoke("saves_profile_set_isolation", {
    profileId: p2.id,
    gameId: gid,
    isolated: true,
    seedMode: "empty",
  });
  const loadedProf = await mockInvoke<Record<string, unknown>>("profile_get", { profileId: p2.id });
  const savedProf = await mockInvoke<Record<string, unknown>>("profile_save", {
    profile: { ...loadedProf, isolatedSaves: false },
  });
  expect(savedProf.isolatedSaves).toBe(true);
  await mockInvoke("profile_delete", { profileId: p2.id });
  const stAfterDel = await mockInvoke<ProfileSavesStatus>("saves_profile_status", { gameId: gid });
  expect(stAfterDel.stashedProfiles.some((s) => s.profileId === p2.id)).toBe(false);
});

test("every locale translates all new save archive and per-profile save keys", () => {
  const keys = [
    "saveBackups.reason.profileSwap",
    "profilesSettings.ownSaves",
    "profilesSettings.savesIsolation",
    "saveArchives.title",
    "saveArchives.archiveSlot",
    "saveArchives.freeSlot",
    "saveArchives.steamCloudFreeWarning",
    "saveArchives.restoreTitle",
    "profileSaves.sharedTitle",
    "profileSaves.isolatedTitle",
    "profileSaves.enableAction",
    "profileSaves.disableAction",
    "profileSaves.seedCopy",
    "profileSaves.seedEmpty",
  ];
  const english = flatten(en as never) as Record<string, string>;
  const dir = import.meta.dir + "/../src/i18n/";
  const files = readdirSync(dir).filter((f) => f.endsWith(".json") && f !== "en.json");
  expect(files.length).toBe(10);
  for (const f of files) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8"))) as Record<string, string>;
    for (const k of keys) {
      expect(typeof english[k], `en.json missing ${k}`).toBe("string");
      expect(typeof table[k], `${f} missing ${k}`).toBe("string");
      expect(table[k], `${f} ${k} still English`).not.toBe(english[k]);
    }
    expect(table["profileSaves.enableAction"], `${f} missing {name}`).toContain("{name}");
    expect(table["profileSaves.disableAction"], `${f} missing {name}`).toContain("{name}");
    expect(table["saves.backupsCount"], `${f} missing {count}`).toContain("{count}");
  }
});

let portalSpy: ReturnType<typeof spyOn> | null = null;
let slotsSpy: ReturnType<typeof spyOn> | null = null;
let patchedDocument = false;
let hadDocument = false;
let prevDocumentDesc: PropertyDescriptor | undefined;
afterEach(() => {
  portalSpy?.mockRestore();
  portalSpy = null;
  slotsSpy?.mockRestore();
  slotsSpy = null;
  if (patchedDocument) {
    if (hadDocument) {
      if (prevDocumentDesc) Object.defineProperty(globalThis, "document", prevDocumentDesc);
    } else {
      Reflect.deleteProperty(globalThis, "document");
    }
    patchedDocument = false;
    hadDocument = false;
    prevDocumentDesc = undefined;
  }
});

test("invalidateGame resets saves_archive_slots cache for the switched game", () => {
  const qc = new QueryClient({ defaultOptions: { queries: { gcTime: Infinity } } });
  const key = qk.saveArchiveSlots("client-steam", "arch-1");
  const otherKey = qk.saveArchiveSlots("other-game", "arch-1");
  const slot: SlotOccupancy = {
    slotKey: "world0",
    slotIndex: 0,
    occupied: false,
    existingFile: null,
    isOriginal: true,
    recommended: true,
    steamCloud: true,
  };
  qc.setQueryData(key, [slot]);
  qc.setQueryData(otherKey, [slot]);

  invalidateGame(qc, "client-steam");

  expect(qc.getQueryData(key)).toBeUndefined();
  expect(qc.getQueryData(otherKey)).toEqual([slot]);
  qc.clear();
});

test("RestoreArchiveModal blocks stale occupancy options and overwrite confirmation while refetching, on error, or on placeholder data", async () => {
  prevDocumentDesc = Object.getOwnPropertyDescriptor(globalThis, "document");
  hadDocument = prevDocumentDesc !== undefined;
  patchedDocument = true;
  Object.defineProperty(globalThis, "document", {
    value: { querySelector: () => null, body: {}, documentElement: { lang: "en" } },
    configurable: true,
  });
  portalSpy = spyOn(dom, "createPortal").mockImplementation((node) => node as never);

  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity } } });
  let unsubscribe = () => {};
  try {
    const gameId = "client-steam";
    const archive: SaveArchive = {
      id: "arch-1",
      name: "Old Realm",
      kind: "world",
      slotFormat: "ksd",
      originalSlot: "world0",
      originalSlotIndex: 0,
      sourceDirLabel: "Local",
      sourceSubdir: null,
      steamId: null,
      entityGuid: null,
      created: "2026-12-08T00:00:00Z",
      note: null,
      freedSlot: true,
      hasKilnData: false,
      files: 1,
      bytes: 128,
      manifestSha256: "abc",
    };
    const key = qk.saveArchiveSlots(gameId, archive.id);
    const staleOccupied: SlotOccupancy[] = [
      {
        slotKey: "world0",
        slotIndex: 0,
        occupied: true,
        existingFile: "stale_profile_world0.ksd",
        isOriginal: true,
        recommended: false,
        steamCloud: false,
      },
    ];
    qc.setQueryData(key, staleOccupied);

    let resolveFetch!: (rows: SlotOccupancy[]) => void;
    const pending = qc.fetchQuery({
      queryKey: key,
      queryFn: () => new Promise<SlotOccupancy[]>((r) => { resolveFetch = r; }),
    });

    const selectTag = (html: string) => html.match(/<select\b[^>]*>/)?.[0] ?? "";
    const switchTag = (html: string) => html.match(/<input\b[^>]*role="switch"[^>]*>/)?.[0] ?? "";
    const restoreButtonTag = (html: string) => html.match(/<button\b[^>]*>Restore<\/button>/)?.[0] ?? "";

    // 1. Real RestoreArchiveModal with cached stale occupied data while refetching:
    //    stale options and overwrite toggle are suppressed, Select and Restore stay disabled.
    const modalHtml = renderToStaticMarkup(
      <QueryClientProvider client={qc}>
        <RestoreArchiveModal
          open
          onClose={() => {}}
          gameId={gameId}
          archive={archive}
          running={false}
          onDone={() => {}}
        />
      </QueryClientProvider>,
    );
    expect(modalHtml).not.toContain("stale_profile_world0.ksd");
    expect(modalHtml).not.toContain('role="switch"');
    expect(selectTag(modalHtml)).toContain('disabled=""');
    expect(restoreButtonTag(modalHtml)).toContain('disabled=""');
    resolveFetch(staleOccupied);
    await pending;

    // 2. Drive real QueryObserver lifecycle over restoreArchiveSlotsOptions:
    //    when stale cached data is present on mount, refetchOnMount:"always" immediately starts fetching
    //    and blocks confirmation until the fresh slot read settles.
    let resolveSecond!: (rows: SlotOccupancy[]) => void;
    let resolveThird!: (rows: SlotOccupancy[]) => void;
    let rejectFourth!: (err: Error) => void;
    let call = 0;
    slotsSpy = spyOn(api, "savesArchiveSlots").mockImplementation(() => {
      call++;
      if (call === 1) return new Promise<SlotOccupancy[]>((r) => { resolveSecond = r; });
      if (call === 2) return new Promise<SlotOccupancy[]>((r) => { resolveThird = r; });
      return new Promise<SlotOccupancy[]>((_, rej) => { rejectFourth = rej; });
    });

    qc.setQueryData(key, staleOccupied);
    const observer = new QueryObserver(qc, restoreArchiveSlotsOptions(gameId, archive.id, true));
    unsubscribe = observer.subscribe(() => {});

    const renderView = (confirmOverwrite = false, selected = "", override?: Partial<ReturnType<typeof observer.getCurrentResult>>) =>
      renderToStaticMarkup(
        <RestoreArchiveModalView
          open
          onClose={() => {}}
          archive={archive}
          running={false}
          slots={{ ...observer.getCurrentResult(), ...override }}
          selected={selected}
          onSelect={() => {}}
          confirmOverwrite={confirmOverwrite}
          onConfirmOverwrite={() => {}}
          pending={false}
          onRestore={() => {}}
        />,
      );

    // While refetching stale cached slots: isSuccess is true on cache, yet isFetching blocks confirmation!
    const staleFetching = observer.getCurrentResult();
    expect(staleFetching.isSuccess).toBe(true);
    expect(staleFetching.isFetching).toBe(true);
    const staleHtml = renderView(true, "world0");
    expect(staleHtml).not.toContain("stale_profile_world0.ksd");
    expect(staleHtml).not.toContain('role="switch"');
    expect(selectTag(staleHtml)).toContain('disabled=""');
    expect(restoreButtonTag(staleHtml)).toContain('disabled=""');

    // Fresh occupied slot arrives -> Select & overwrite Toggle enable; Restore requires confirmOverwrite=true.
    resolveSecond([
      {
        slotKey: "world0",
        slotIndex: 0,
        occupied: true,
        existingFile: "new_profile_world0.ksd",
        isOriginal: true,
        recommended: true,
        steamCloud: false,
      },
    ]);
    await Promise.resolve();
    await new Promise((r) => setTimeout(r, 0));

    const freshOccupied = observer.getCurrentResult();
    expect(freshOccupied.isSuccess).toBe(true);
    expect(freshOccupied.isFetching).toBe(false);
    const unconfirmedHtml = renderView(false, "world0");
    expect(unconfirmedHtml).toContain("new_profile_world0.ksd");
    expect(selectTag(unconfirmedHtml)).not.toContain('disabled=""');
    expect(switchTag(unconfirmedHtml)).toContain('role="switch"');
    expect(switchTag(unconfirmedHtml)).not.toContain('disabled=""');
    expect(restoreButtonTag(unconfirmedHtml)).toContain('disabled=""');

    const confirmedHtml = renderView(true, "world0");
    expect(restoreButtonTag(confirmedHtml)).not.toContain('disabled=""');

    // Placeholder data must never enable selection or restore even when isSuccess is true and isFetching is false.
    const placeholderHtml = renderView(true, "world0", { isPlaceholderData: true });
    expect(placeholderHtml).not.toContain("new_profile_world0.ksd");
    expect(placeholderHtml).not.toContain('role="switch"');
    expect(selectTag(placeholderHtml)).toContain('disabled=""');
    expect(restoreButtonTag(placeholderHtml)).toContain('disabled=""');

    // Profile switch / invalidateGame while modal open resets query -> immediately disables confirmation again!
    invalidateGame(qc, gameId);
    const resetHtml = renderView(true, "world2");
    expect(resetHtml).not.toContain("new_profile_world0.ksd");
    expect(resetHtml).not.toContain('role="switch"');
    expect(selectTag(resetHtml)).toContain('disabled=""');
    expect(restoreButtonTag(resetHtml)).toContain('disabled=""');

    // Fresh unoccupied slot arrives for the new profile (only world0 exists; stale selected="world2" falls back to world0).
    resolveThird([
      {
        slotKey: "world0",
        slotIndex: 0,
        occupied: false,
        existingFile: null,
        isOriginal: true,
        recommended: true,
        steamCloud: false,
      },
    ]);
    await Promise.resolve();
    await new Promise((r) => setTimeout(r, 0));

    const freshFreeHtml = renderView(false, "world2");
    expect(freshFreeHtml).toContain('value="world0" selected=""');
    expect(freshFreeHtml).not.toContain("world2");
    expect(freshFreeHtml).not.toContain('role="switch"');
    expect(selectTag(freshFreeHtml)).not.toContain('disabled=""');
    expect(restoreButtonTag(freshFreeHtml)).not.toContain('disabled=""');

    // Error during slot fetch shows error state and strictly blocks restore even with previous selection/confirmation.
    invalidateGame(qc, gameId);
    rejectFourth(new Error("slot read failed"));
    await Promise.resolve();
    await new Promise((r) => setTimeout(r, 0));

    const errorRes = observer.getCurrentResult();
    expect(errorRes.error).toBeTruthy();
    const errorHtml = renderView(true, "world0");
    expect(errorHtml).toContain("slot read failed");
    expect(errorHtml).not.toContain("<select");
    expect(errorHtml).not.toContain('role="switch"');
    expect(restoreButtonTag(errorHtml)).toContain('disabled=""');
  } finally {
    unsubscribe();
    qc.clear();
  }
});

test("a slot goes by its world's own name with the slot number beside it, or by the number alone", () => {
  const slot = { kind: "world", format: "ksd", slotKey: "world2", slotIndex: 2 } as const;
  expect(formatNamedSlot({ ...slot, displayName: "Mega Citadel" })).toBe("Mega Citadel (World slot 3)");
  expect(formatNamedSlot({ ...slot, displayName: null })).toBe("World slot 3");
  expect(formatNamedSlot({ ...slot, displayName: "  " })).toBe("World slot 3");
});
