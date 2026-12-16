// Settings > Mods & profiles > Library > "Remove replaced versions" (0.2.0-dev.32.17, p0nx77 in #mod-dev): when an
// update or an import replaces a mod, the old version goes from the Library once no profile uses it
// (kiln_manage::replaced). The row is in the Library group's search, off by default, and a save keeps it.
import { expect, test } from "bun:test";
import type { AppInfo, LauncherSettings } from "../src/api/commands";
import { mockInvoke } from "../src/api/mock";
import { buildIndex } from "../src/pages/settings/searchIndex";
import type { SettingsCtx } from "../src/pages/settings/model";
import { readFileSync } from "node:fs";
import { join } from "node:path";

const ctx = { info: { version: "0.2.0-dev" } as AppInfo, schema: null, values: {}, client: true, nexus: false, crucible: false, dist: "direct", tauri: false, festive: false } as unknown as SettingsCtx;

test("the row is in Mods & profiles' Library group and found by its words", () => {
  const row = buildIndex(ctx).find((i) => i.id === "removeReplaced");
  expect(row).toMatchObject({ section: "mods", group: "library", label: "Remove replaced versions",
    hint: "After an update, remove unused versions from the Library except those kept for Roll back." });
  expect(row!.more).toContain("no profile uses");
  expect(row!.more).toContain("Clean up");
  expect(row!.words).toEqual(expect.arrayContaining(["update", "clean up"]));
});

test("Mods & profiles draws it as a toggle in the Library card, after Earlier versions to keep", () => {
  const src = readFileSync(join(import.meta.dirname, "..", "src", "pages", "settings", "sections", "Mods.tsx"), "utf8");
  expect(src).toContain(`items={["library", "keepVersions", "removeReplaced"]}`);
  expect(src).toContain("<KeepVersionsRow /><RemoveReplacedRow />");
  expect(src).toMatch(/<SettingRow id="removeReplaced"[\s\S]*?<Toggle id="st-remove-replaced" checked=\{v\?\.removeReplacedVersions === true\}/);
});

test("off by default; a save keeps it on, and off again", async () => {
  const cur = await mockInvoke<LauncherSettings>("app_settings_get", {});
  expect(cur.removeReplacedVersions).toBe(false);
  const set = (removeReplacedVersions: boolean) => mockInvoke<LauncherSettings>("app_settings_set", { settings: { ...cur, removeReplacedVersions } });
  expect((await set(true)).removeReplacedVersions).toBe(true);
  expect((await mockInvoke<LauncherSettings>("app_settings_get", {})).removeReplacedVersions).toBe(true);
  expect((await set(false)).removeReplacedVersions).toBe(false);
  // the earlier versions kept for a roll back keep their own count
  expect((await mockInvoke<LauncherSettings>("app_settings_get", {})).keepVersions).toBe(1);
});
