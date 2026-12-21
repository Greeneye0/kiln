// (0.2.0-dev.32.8, idle-dataloss) A start without Kiln's mods deletes the blocks and items mods added to a modded world
// when the game saves: the launcher says so plainly where a player picks one (Vanilla, Without mods, the unverified-build
// question), backs the saves up before every such start (kiln_manage::launch::without_mods), and names those backups.
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { LaunchResult, SaveBackup } from "../src/api/commands";
import { backupReasonText } from "../src/components/SaveBackups";
import { BuildWarning, continueIsDefault, DeckWarningButtons, WarningButtons } from "../src/components/SfiWarningDialog";
import { WithoutModsNote, withoutModsLines } from "../src/components/WithoutModsNote";
import { t } from "../src/i18n";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";
import { readdirSync, readFileSync } from "node:fs";

const LOSS = "Starting without mods: blocks and items that mods added to a modded world are deleted when the game saves.";

test("the sentence is the plain one, with where the launcher's backup is", () => {
  expect(t("gameStart.withoutModsLoss")).toBe(LOSS);
  expect(withoutModsLines(t)).toEqual([LOSS, t("gameStart.withoutModsBackup")]);
  expect(t("gameStart.withoutModsBackup")).toContain(t("saveBackups.title"));
  const html = renderToStaticMarkup(<WithoutModsNote />);
  expect(html).toContain(LOSS);
  expect(html).toContain("data-testid=\"without-mods-note\"");
});

test("the unverified-build question says what a start without mods does", () => {
  const html = renderToStaticMarkup(<BuildWarning build="0123abcd" />);
  expect(html).toContain(t("gameStart.continueUnverified"));
  expect(html).toContain(LOSS);
});

test("the unverified-build question opens with Continue focused; every other start warning with Cancel", () => {
  // owner 2026-12-01 (0.2.0-dev.32.9): Enter continues with mods, as Yes does in the game's own question
  expect(continueIsDefault("unverified-build")).toBe(true);
  expect(continueIsDefault("sfi")).toBe(false);
  expect(continueIsDefault("no-profile")).toBe(false);
  const focused = (html: string) => {
    const buttons = [...html.matchAll(/<button[^>]*>/g)].map((m) => m[0]);
    expect(buttons).toHaveLength(2);
    return buttons.filter((b) => b.includes("data-autofocus")).map((b) => /data-testid="([^"]+)"/.exec(b)?.[1]);
  };
  expect(focused(renderToStaticMarkup(<WarningButtons kind="unverified-build" continueLabel="Continue" answer={() => {}} />)))
    .toEqual(["sfi-warning-continue"]);
  expect(focused(renderToStaticMarkup(<WarningButtons kind="sfi" continueLabel="Continue" answer={() => {}} />)))
    .toEqual(["sfi-warning-cancel"]);
  // the Deck: A presses the first focus (data-deck-autofocus), which is Continue, styled primary, only on that question
  const deck = (html: string) => [...html.matchAll(/<button([^>]*)>([^<]*)</g)].map((m) => ({
    label: m[2], focus: m[1].includes("data-deck-autofocus"), primary: /class="[^"]*\bprimary\b/.test(m[1]), danger: /class="[^"]*\bdanger\b/.test(m[1]),
  }));
  const cancel = t("common.cancel");
  expect(deck(renderToStaticMarkup(<DeckWarningButtons kind="unverified-build" continueLabel="Continue" answer={() => {}} />))).toEqual([
    { label: cancel, focus: false, primary: false, danger: false }, { label: "Continue", focus: true, primary: true, danger: false }]);
  expect(deck(renderToStaticMarkup(<DeckWarningButtons kind="sfi" continueLabel="Continue" answer={() => {}} />))).toEqual([
    { label: cancel, focus: true, primary: false, danger: false }, { label: "Continue", focus: false, primary: false, danger: true }]);
});

test("every locale has the new words, and none of them is English's", () => {
  const keys = ["gameStart.withoutModsLoss", "gameStart.withoutModsBackup", "saveBackups.reason.withoutMods", "saveBackups.reason.unverified",
    // (0.2.0-dev.32.9) the server Backups page's "before mods off" backups
    "servers.backups.modsOff", "servers.backups.modsOffHint", "servers.backups.stopToRestoreModsOff"];
  const english = flatten(en as never) as Record<string, string>;
  const dir = import.meta.dir + "/../src/i18n/";
  const files = readdirSync(dir).filter((f) => f.endsWith(".json") && f !== "en.json");
  expect(files.length).toBe(10);
  for (const f of files) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8"))) as Record<string, string>;
    for (const k of keys) {
      expect(typeof table[k], `${f} ${k}`).toBe("string");
      expect(table[k], `${f} ${k}`).not.toBe(english[k]);
    }
    expect(table["saveBackups.noneHint"], `${f} noneHint`).not.toBe(english["saveBackups.noneHint"]);
  }
});

const backup = (o: Partial<SaveBackup>): SaveBackup => ({ id: "x", created: "2026-12-01T12:00:00Z", reason: "launch", profileId: null, fingerprint: null, note: null, files: 1, bytes: 1, ...o });

test("a backup before a start without mods says so; one before an unverified start too", () => {
  expect(backupReasonText(backup({}))).toBe(t("saveBackups.reason.launch"));
  for (const w of ["vanilla", "no-mods", "unverified", "safe-idle"] as const) expect(backupReasonText(backup({ withoutMods: w }))).toBe(t("saveBackups.reason.withoutMods"));
  expect(backupReasonText(backup({ withoutMods: "ask" }))).toBe(t("saveBackups.reason.unverified"));
  expect(backupReasonText(backup({ reason: "manual" }))).toBe(t("saveBackups.reason.manual"));
  expect(backupReasonText(backup({ reason: "restore", withoutMods: null }))).toBe(t("saveBackups.reason.restore"));
});

test("the browser mock backs up before every start without mods, as the backend does", async () => {
  // the mock keeps its stopped starts in the browser's storage
  const store = new Map<string, string>();
  (globalThis as { localStorage?: unknown }).localStorage ??= {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => void store.set(k, v),
    removeItem: (k: string) => void store.delete(k),
  };
  const { mockInvoke, mockStopGame } = await import("../src/api/mock");
  const play = async (mode: "vanilla" | "no-mods") => {
    const r = await mockInvoke<LaunchResult>("launch_play", { gameId: "client-steam", request: { mode } });
    mockStopGame("client-steam");
    await mockInvoke("launch_end", { gameId: "client-steam" }).catch(() => null);
    return r;
  };
  for (const mode of ["vanilla", "vanilla", "no-mods", "no-mods"] as const) {
    const r = await play(mode);
    expect(r.backup?.withoutMods, mode).toBe(mode);
    expect(r.backup?.reason).toBe("launch");
  }
});
