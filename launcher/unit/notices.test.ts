import { beforeEach, expect, test } from "bun:test";
import type { InstallResult, UninstallResult } from "../src/api/commands";
import { noteText, notifyInstall, notifyOnceWarnings, useFolderNotes } from "../src/shell/notices";
import { languagePref, registerLocale, setLanguage } from "../src/i18n";
import de from "../src/i18n/de.json";
import { notifyPlacementCleanup, useToasts } from "../src/ui/Toast";

beforeEach(() => useToasts.setState({ items: [] }));

const installed: InstallResult = {
  format: 1, installId: "g", installed: "2026-11-11T00:00:00Z", side: "client",
  runtime: { version: "0.2.0-dev", components: ["core"] }, files: [], replaced: [],
};
const uninstalled: UninstallResult = {
  removed: 1, restored: [], adopted: [], kept: [], placements: { removed: [], retained: [] }, warnings: [],
};

test("install recovery paths and changed file names stay until dismissed", () => {
  notifyInstall({ ...installed, changedBackedUp: ["kiln/kiln-core.dll", "kiln/plugins/edited.dll"], backup: "/fixtures/data/backups/install/g/install-1" });
  const notices = useToasts.getState().items;
  expect(notices).toHaveLength(1);
  expect(notices[0].persistent).toBe(true);
  expect(notices[0].detail).toContain("kiln/kiln-core.dll");
  expect(notices[0].detail).toContain("kiln/plugins/edited.dll");
  expect(notices[0].detail).toContain("/fixtures/data/backups/install/g/install-1");
});

test("uninstall lists changed runtime files even without restoration warnings", () => {
  notifyInstall({ ...uninstalled, kept: ["dinput8.dll", "kiln/plugins/edited.dll"] });
  const notices = useToasts.getState().items;
  expect(notices).toHaveLength(1);
  expect(notices[0].persistent).toBe(true);
  expect(notices[0].detail).toContain("dinput8.dll");
  expect(notices[0].detail).toContain("kiln/plugins/edited.dll");
});

test("cleanup warns that a retained SET copy can still run through Kiln itself", () => {
  notifyPlacementCleanup({ removed: [], retained: [{ path: "shrouded_engine_tweaks/mods/edited", reason: "init.lua was changed", mayRun: true }] });
  const notice = useToasts.getState().items[0];
  expect(notice.persistent).toBe(true);
  expect(notice.detail).toContain("may still run through Kiln or another loader");
});

test("an uneventful runtime change has no recovery notice", () => {
  notifyInstall(installed);
  notifyInstall(uninstalled);
  expect(useToasts.getState().items).toHaveLength(0);
});

test("repair identifies each edited EMF list once", () => {
  const files = ["kiln/chain.ini", "dinput8-chain.ini"];
  const warning = (file: string) => `${file}: EMF's own loader is not needed: Kiln runs EMF mods itself. Its entries are commented out; its files are kept.`;
  notifyInstall({ ...installed, warnings: files.map(warning) });
  const detail = useToasts.getState().items[0].detail;
  for (const file of files) expect(detail).toContain(file);
});

test("the note of a Kiln mod beside the ShroudForge mod of its id is said in the launcher's words, others stay", () => {
  // kiln-manage's sentence (profile.rs shroudforge_twins; its own test holds it to this text)
  const note = "kiln:flameborn-stats and shroudforge:flameborn-stats are both on in this profile: Kiln runs the Kiln mod and ShroudForge runs the ShroudForge mod, so the mod runs twice. Switch the ShroudForge one off in the profile.";
  expect(noteText(note)).toBe("flameborn-stats is switched on twice in this profile, as a Kiln mod and as a ShroudForge mod, so it works twice. Switch its ShroudForge entry off.");
  const other = "kiln:xhl-auto-loot and eml:xhl-auto-loot are both on in this profile: Kiln runs the Kiln mod, and XHL-Core runs it too.";
  expect(noteText(other)).toBe(other);
});

test("a Play Once warning leaves the active profile's folder notes alone", async () => {
  const before = useFolderNotes.getState().byGame;
  await notifyOnceWarnings("game", ["deep shader path"]);
  expect(useToasts.getState().items[0].detail).toBe("deep shader path");
  expect(useFolderNotes.getState().byGame).toBe(before);
});

test("the long path note translates the advice and leaves the exact file name intact", () => {
  const path = "Z:\\folder with spaces\\{id}\\🔥.spv";
  const note = "deep may have trouble opening this long path (260 characters). If the game crashes, try a shorter path for the Kiln data folder. " + path;
  const before = languagePref();
  try {
    setLanguage("en");
    expect(noteText(note)).toBe(note);
    registerLocale("de", de);
    setLanguage("de");
    const translated = noteText(note);
    expect(translated).toContain("Datenordner");
    for (const part of ["deep", "260", path]) expect(translated).toContain(part);
  } finally {
    setLanguage(before);
  }
});
