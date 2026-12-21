// (0.2.0-dev.32.14, pr-q4) Kiln's core backs the saves up at the first start of a game build it has no verified record of,
// whoever started the game (the launcher, Steam's Play button, a server's own start), in the game folder
// (kiln/backups/new-build). The launcher lists those backups with its own (kiln_manage::saves) and names them.
import { expect, test } from "bun:test";
import type { SaveBackup } from "../src/api/commands";
import { backupReasonText } from "../src/components/SaveBackups";
import { t } from "../src/i18n";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";
import { readdirSync, readFileSync } from "node:fs";

const backup = (o: Partial<SaveBackup>): SaveBackup => ({ id: "x", created: "2026-12-04T12:00:00Z", reason: "launch", profileId: null, fingerprint: null, note: null, files: 1, bytes: 1, ...o });

test("a backup the core made before a new game version's first start says so", () => {
  expect(t("saveBackups.reason.newBuild")).toBe("before a new game version");
  expect(backupReasonText(backup({ newBuild: "ab".repeat(32) }))).toBe(t("saveBackups.reason.newBuild"));
  expect(backupReasonText(backup({ newBuild: null }))).toBe(t("saveBackups.reason.launch"));
  // a restore of one is a restore, whatever it restored
  expect(backupReasonText(backup({ reason: "restore", newBuild: "ab".repeat(32) }))).toBe(t("saveBackups.reason.restore"));
});

test("every locale has the new words, and none of them is English's", () => {
  const keys = ["saveBackups.reason.newBuild", "servers.backups.newBuild", "servers.backups.newBuildHint"];
  const english = flatten(en as never) as Record<string, string>;
  for (const k of keys) expect(typeof english[k], k).toBe("string");
  const dir = import.meta.dir + "/../src/i18n/";
  const files = readdirSync(dir).filter((f) => f.endsWith(".json") && f !== "en.json");
  expect(files.length).toBe(10);
  for (const f of files) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8"))) as Record<string, string>;
    for (const k of keys) {
      expect(typeof table[k], `${f} ${k}`).toBe("string");
      expect(table[k], `${f} ${k}`).not.toBe(english[k]);
    }
  }
});
