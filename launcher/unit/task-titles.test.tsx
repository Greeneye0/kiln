// Active Tasks wording (audit round 2, point 7): tasks say what is happening ("Installing Kiln …", "Preparing game art",
// "Extracting map art") rather than imperative to-do items ("Install Kiln …"), and translate in every launcher language.
import { afterEach, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { renderToStaticMarkup } from "react-dom/server";
import type { Task } from "../src/api/commands";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import { TaskProgress } from "../src/ui/TaskProgress";

const I18N_DIR = join(import.meta.dirname, "..", "src", "i18n");

function task(title: string, kind = "runtime_install"): Task {
  return { id: "t1", kind, title, state: "running", progress: 0.4, message: null, started: "2026-12-23T00:00:00Z", finished: null };
}

afterEach(() => {
  resetLocalesForTests();
});

test("TaskProgress renders ongoing wording in English for active tasks", () => {
  const cases: [string, string][] = [
    ["Install Kiln 0.2.0-dev", "Installing Kiln 0.2.0-dev"],
    ["Installing Kiln 0.2.0-dev", "Installing Kiln 0.2.0-dev"],
    ["Uninstall Kiln", "Uninstalling Kiln"],
    ["Roll back to 0.1.9", "Rolling back to 0.1.9"],
    ["Prepare game art", "Preparing game art"],
    ["Prepare character art", "Preparing character art"],
    ["Extract map art", "Extracting map art"],
    ["Import editor art", "Importing editor art"],
    ["Import map assets", "Importing map assets"],
    ["Update Kiln 0.2.0 to 0.2.1", "Updating Kiln 0.2.0 to 0.2.1"],
    ["Repair Kiln 0.2.0", "Repairing Kiln 0.2.0"],
    ["Cook mods", "Cooking mods"],
    ["Cook mods in the background", "Cooking mods in the background"],
    ["Installing a pack", "Installing a pack"],
    ["Syncing mods to srv", "Syncing mods to srv"],
    ["Updating srv (SteamCMD)", "Updating srv (SteamCMD)"],
    ["Checking srv's files (SteamCMD)", "Checking srv's files (SteamCMD)"],
    ["Restoring b1 on srv", "Restoring b1 on srv"],
    ["Downloading world.bin from srv", "Downloading world.bin from srv"],
    ["Removing 3 mods from srv", "Removing 3 mods from srv"],
    ["Removing stacks from srv", "Removing stacks from srv"],
    ["Remove by-hand", "Removing by-hand"],
    ["Switch by-hand on", "Switching by-hand on"],
    ["Switch by-hand off", "Switching by-hand off"],
    ["Put back the backup b1", "Putting back the backup b1"],
    ["Change nothing", "No changes"],
  ];
  const esc = (s: string) => s.replaceAll("'", "&#x27;");
  for (const [raw, want] of cases) {
    const html = renderToStaticMarkup(<TaskProgress task={task(raw)} />);
    expect(html).toContain(`>${esc(want)}</span>`);
  }
});

test("TaskProgress translates active task titles in every built-in language", () => {
  const files = readdirSync(I18N_DIR).filter((f) => f.endsWith(".json")).sort();
  expect(files.length).toBe(11);
  const en = JSON.parse(readFileSync(join(I18N_DIR, "en.json"), "utf8")) as { ui?: { taskTitles?: Record<string, string> } };
  const enKeys = Object.keys(en.ui?.taskTitles ?? {}).sort();
  expect(enKeys.length).toBeGreaterThanOrEqual(20);

  for (const file of files) {
    const tag = file.replace(/\.json$/, "");
    const data = JSON.parse(readFileSync(join(I18N_DIR, file), "utf8")) as { ui?: { taskTitles?: Record<string, string> } };
    expect(Object.keys(data.ui?.taskTitles ?? {}).sort(), `${tag} taskTitles keys`).toEqual(enKeys);
    if (tag === "en") continue;
    resetLocalesForTests();
    registerLocale(tag, data);
    setLanguage(tag);
    const esc = (s: string) => s.replaceAll("'", "&#x27;");
    for (const raw of [
      "Installing Kiln 0.2.0-dev",
      "Cook mods in the background",
      "Preparing game art",
      "Extracting map art",
      "Preparing character art",
      "Updating Kiln 0.2.0 to 0.2.1",
      "Repairing Kiln 0.2.0",
      "Removing 3 mods from srv",
      "Removing stacks from srv",
      "Syncing mods to srv",
      "Updating srv (SteamCMD)",
      "Checking srv's files (SteamCMD)",
      "Restoring b1 on srv",
      "Downloading world.bin from srv",
      "Installing a pack",
      "Remove by-hand",
      "Switch by-hand off",
      "Put back the backup b1",
      "Change nothing",
    ]) {
      const html = renderToStaticMarkup(<TaskProgress task={task(raw)} />);
      expect(html, `${tag} must translate ${raw}`).not.toContain(`>${esc(raw)}</span>`);
    }
  }
});
