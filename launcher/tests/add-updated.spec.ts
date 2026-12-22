// Inbox 90 (29.18): adding a newer file of a mod the profile already has said "Added {name}". It says "Updated {name}:
// {old} → {new}" now, on a drop (desktop) and on the Deck's Add mods; a new mod still says "Added", the same version
// again what it said before ("is on already", or "Added" for one that was off), and a drop of both kinds names both.
import { expect, test, type Page } from "@playwright/test";

async function desktop(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-door")).toHaveAccessibleName("Play Ember run", { timeout: 10_000 });
}

/** Drops files (by name: mock mode) on Play, as the browser does. */
async function drop(page: Page, ...files: string[]) {
  const dt = await page.evaluateHandle((names) => { const d = new DataTransfer(); for (const n of names) d.items.add(new File(["x"], n)); return d; }, files);
  await page.locator(".k-hero").dispatchEvent("dragover", { dataTransfer: dt });
  await page.locator(".k-hero").dispatchEvent("drop", { dataTransfer: dt });
}

const toastWith = (page: Page, text: string) => page.locator(".k-toast").filter({ has: page.locator(".k-toast-title", { hasText: text }) });

test("a newer file of a mod in the profile says Updated with both versions; Undo puts the old one back", async ({ page }) => {
  await desktop(page);
  // Ember run has More Hotbars 2.1.0
  await drop(page, "more-hotbars-2.2.0.zip");
  const t = toastWith(page, "Updated More Hotbars: 2.1.0 → 2.2.0");
  await expect(t).toBeVisible({ timeout: 8000 });
  await expect(page.locator(".k-toast").filter({ hasText: "Added More Hotbars" })).toHaveCount(0);
  // (33.25, HTR: Library → Add → a newer zip of Shaper) Undo is never the only button: a plain OK first, Undo quiet after
  const buttons = t.locator(".k-toast-actions button");
  await expect(buttons).toHaveText(["OK", "Undo"]);
  await expect(buttons.first()).toHaveClass(/\bk-btn-primary\b/);
  await expect(buttons.last()).toHaveClass(/\bk-btn-ghost\b/);
  await expect(buttons.last()).not.toHaveClass(/\bk-btn-primary\b/);
  await t.getByRole("button", { name: "Undo" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "Undone" })).toBeVisible({ timeout: 5000 });
});

test("OK closes the Updated notice and leaves the update in place", async ({ page }) => {
  await desktop(page);
  await drop(page, "more-hotbars-2.2.0.zip");
  const t = toastWith(page, "Updated More Hotbars: 2.1.0 → 2.2.0");
  await expect(t).toBeVisible({ timeout: 8000 });
  await t.getByRole("button", { name: "OK", exact: true }).click();
  await expect(t).toHaveCount(0);
  await expect(page.locator(".k-toast").filter({ hasText: "Undone" })).toHaveCount(0);
});

test("a new mod says Added; the same version again says what it said before", async ({ page }) => {
  await desktop(page);
  await drop(page, "night-owl-1.2.0.zip");
  await expect(toastWith(page, "Added Night Owl")).toBeVisible({ timeout: 8000 });
  // the version the profile has, on: already on, as before
  await drop(page, "more-hotbars-2.1.0.zip");
  await expect(page.locator(".k-toast").filter({ hasText: "More Hotbars is on already" })).toBeVisible({ timeout: 8000 });
  // the version the profile has, switched off there (Big Stacks 0.3.1): switched on, "Added" as before
  await drop(page, "big-stacks-0.3.1.zip");
  await expect(toastWith(page, "Added Big Stacks")).toBeVisible({ timeout: 8000 });
});

test("a drop with a new mod and a newer file names both", async ({ page }) => {
  await desktop(page);
  await drop(page, "night-owl-1.2.0.zip", "weather-plus-1.5.0.zip");
  await expect(toastWith(page, "Added Night Owl, updated Weather Plus")).toBeVisible({ timeout: 8000 });
});

test.describe("deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });

  const pad = async (page: Page, button: string) => {
    for (const pressed of [true, false]) await page.evaluate(([b, p]) => (window as unknown as { __kilnMock: { emit: (n: string, v: unknown) => void } }).__kilnMock
      .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
    await page.waitForTimeout(60);
  };
  const focused = (page: Page) => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.deckId ?? null);

  test("Add mods says Updated for a newer file of a mod in the profile", async ({ page }) => {
    await page.goto("/?deck=steamdeck#/");
    await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
    // Lantern Glow 1.1.0 is in the profile first (added on the desktop, say); Downloads has 1.2.0
    await page.evaluate(async () => {
      const api = await import("/src/api/commands.ts");
      const id = await api.libraryAdd("client-steam", ["lantern-glow-1.1.0.zip"]);
      for (let i = 0; i < 100; i++) { const task = await api.taskGet(id); if (task.state === "done") return; await new Promise((r) => setTimeout(r, 100)); }
      throw new Error("the add did not end");
    });
    await expect.poll(() => focused(page)).toBe("mouth");
    await pad(page, "rb");
    await pad(page, "rb");
    await expect(page.locator(".deck-title")).toHaveText("Downloads");
    await expect.poll(() => focused(page)).toBe("file-lantern-glow-1.2.0.zip");
    await pad(page, "a");
    await expect(page.locator(".deck-toast")).toContainText("Updated Lantern Glow: 1.1.0 → 1.2.0", { timeout: 8000 });
    await expect(page.locator(".deck-toast")).not.toContainText("Added Lantern Glow");
  });
});

/** Supply the real backend's irreversible-removal outcome; the browser mock does not delete Library versions. */
async function planRemovedUpdate(page: Page, command: string, expiredOnly = false) {
  await page.evaluate(async ({ command, expiredOnly }) => {
    const api = await import("/src/api/commands.ts");
    const { useTasks } = await import("/src/ui/TaskProgress.tsx");
    const profile = await api.profileGet("ember-run");
    const prior = structuredClone(profile);
    const before = profile.mods.kiln.find((m) => m.id === "more-hotbars")!;
    const after = { ...before, version: "2.2.0", hash: "new-build" };
    profile.mods.kiln = profile.mods.kiln.map((m) => m.id === after.id ? after : m);
    const result = {
      import: { imported: [], existing: [], skipped: [], notes: [], names: {} },
      profileId: profile.id, profileName: profile.name, created: false,
      added: [{ ...after, kind: "kiln", name: "More Hotbars" }], already: [],
      changes: [{ kind: "kiln", before, after }], applied: true, running: false,
      activation: null, missing: [], modpacks: [], resumed: false, libraryOnly: null, notices: [],
      removedFromLibrary: [{ ...before, ...(expiredOnly ? { version: "1.9.0", hash: "expired-build" } : {}), kind: "kiln", name: "More Hotbars" }], notRemoved: [],
    };
    const mock = (window as unknown as { __kilnMock: { planCommand: (name: string, plan: unknown) => void } }).__kilnMock;
    mock.planCommand(command, { result: "removed-update" });
    mock.planCommand("profile_revert", { result: expiredOnly ? prior : profile });
    useTasks.getState().upsert({ id: "removed-update", kind: command, title: "Update", state: "done", progress: 1,
      message: null, started: "2026-12-04T00:00:00Z", finished: "2026-12-04T00:00:01Z",
      result: command === "library_add" ? result : { modId: "310", name: "More Hotbars", add: result, requirements: [] } });
  }, { command, expiredOnly });
}

test("a removed version warns before Undo, and Undo plainly says the update stays", async ({ page }) => {
  await desktop(page);
  await planRemovedUpdate(page, "library_add");
  await drop(page, "more-hotbars-2.2.0.zip");
  const done = toastWith(page, "Updated More Hotbars: 2.1.0 → 2.2.0");
  await expect(done).toContainText("Undo cannot restore it.");
  await done.getByRole("button", { name: "Undo" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "1 mod stays updated: its old version is no longer in your Library." })).toBeVisible();
});

test("Deck Nexus update warns before offering Undo when its old version was removed", async ({ page }) => {
  await page.goto("/?deck=steamdeck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await planRemovedUpdate(page, "nexus_link_install");
  await page.evaluate(() => (window as unknown as { __kilnNexusMock: { nxm: (url: string) => void } }).__kilnNexusMock
    .nxm(`nxm://enshrouded/mods/310/files/1001?key=fixture&expires=${Math.floor(Date.now() / 1000) + 3600}`));
  const done = page.getByRole("dialog", { name: "Added More Hotbars" });
  await expect(done).toBeVisible();
  await expect(done).toContainText("Undo cannot restore it.");
  await expect(done.getByRole("button", { name: "Undo" })).toBeVisible();
});


test("sweeping an older rollback copy still lets Undo restore the kept version", async ({ page }) => {
  await desktop(page);
  await planRemovedUpdate(page, "library_add", true);
  await drop(page, "more-hotbars-2.2.0.zip");
  const done = toastWith(page, "Updated More Hotbars: 2.1.0 → 2.2.0");
  await expect(done).toContainText("Removed the old version from your Library. Undo cannot restore it.");
  await done.getByRole("button", { name: "Undo" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "Undone" })).toBeVisible();
  await expect(page.locator(".k-toast").filter({ hasText: "mod stays updated" })).toHaveCount(0);
});

// (0.2.0-dev.33.12, HTR O2) HTR's screenshot: "Updated The Worst Map Mod and The Worst Map Mod - Optional Kiln
// Settings", 4 lines. The list shows the pair as one entry since 33.9 (#317), so the toast names the mod once and says
// "And its Kiln settings."; Undo says the same. A loader note several adds share is said once, in the newest toast.
test("a mod added with its Kiln settings is named once, and so is its Undo", async ({ page }) => {
  await page.goto("/?look=classic&companions=1#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const NOTE = "Greeneye's own loader is in this package: not needed, Kiln runs Greeneye mods";
  /** The next drop adds `game` (a Greeneye mod) and its Kiln settings companion `ctl`, both new in the profile. */
  const plan = (id: string, game: [string, string], ctl: [string, string]) => page.evaluate(async ({ id, game, ctl, NOTE }) => {
    const api = await import("/src/api/commands.ts");
    const { useTasks } = await import("/src/ui/TaskProgress.tsx");
    const lib = await api.libraryList(null);
    const mod = (kind: string, [mid, name]: [string, string]) => {
      const v = lib.find((e) => e.kind === kind && e.id === mid)!.versions[0];
      return { kind, id: mid, version: v.version, hash: v.hash, name };
    };
    const added = [mod("greeneye", game), mod("kiln", ctl)];
    const profile = await api.profileGet("ember-run");
    // what Undo leaves: the profile without the two
    const prior = structuredClone(profile);
    for (const m of added) prior.mods[m.kind as "kiln"] = prior.mods[m.kind as "kiln"].filter((x) => x.id !== m.id);
    const result = {
      import: { imported: [], existing: [], skipped: [], notes: [{ path: `${game[0]}.zip`, text: NOTE }], names: {} },
      profileId: profile.id, profileName: profile.name, created: false, added, already: [],
      changes: added.map((m) => ({ kind: m.kind, before: null, after: { id: m.id, version: m.version, hash: m.hash, enabled: true } })),
      applied: true, running: false, activation: null, missing: [], modpacks: [], resumed: false, libraryOnly: null, notices: [],
    };
    const mock = (window as unknown as { __kilnMock: { planCommand: (name: string, plan: unknown) => void } }).__kilnMock;
    mock.planCommand("library_add", { result: id });
    mock.planCommand("profile_revert", { result: prior });
    useTasks.getState().upsert({ id, kind: "library_add", title: "Add", state: "done", progress: 1, message: null,
      started: "2026-12-17T00:00:00Z", finished: "2026-12-17T00:00:01Z", result });
  }, { id, game, ctl, NOTE });
  await plan("pair-add-1", ["unlock-map-markers", "The Worst Map Mod"], ["worst-map-controls", "The Worst Map Mod - Optional Kiln Settings"]);
  await drop(page, "the-worst-map-mod-2.0.0.zip");
  const map = toastWith(page, "Added The Worst Map Mod");
  await expect(map).toBeVisible({ timeout: 8000 });
  await expect(map.locator(".k-toast-title")).toHaveText("Added The Worst Map Mod");
  await expect(map.locator(".k-toast-detail")).toContainText("And its Kiln settings.");
  await expect(map.locator(".k-toast-detail")).toContainText(NOTE);
  await expect(page.locator(".k-toast-title", { hasText: "Optional Kiln Settings" })).toHaveCount(0);
  // a second add with the same loader note: said once, in the newest toast
  await plan("pair-add-2", ["radiance", "Radiance"], ["radiance-controls", "Radiance - Optional Kiln Settings"]);
  await drop(page, "radiance-1.0.0.zip");
  const rad = toastWith(page, "Added Radiance");
  await expect(rad).toBeVisible({ timeout: 8000 });
  await expect(rad.locator(".k-toast-detail")).toContainText(NOTE);
  await expect(map.locator(".k-toast-detail")).not.toContainText(NOTE);
  await expect(map.locator(".k-toast-detail")).toContainText("And its Kiln settings.");
  // Undo names the mod once too
  await rad.getByRole("button", { name: "Undo" }).click();
  const undone = toastWith(page, "Removed Radiance");
  await expect(undone).toBeVisible({ timeout: 5000 });
  await expect(undone.locator(".k-toast-title")).toHaveText("Removed Radiance");
  await expect(undone).toContainText("And its Kiln settings.");
});
