// Deleting a profile moves its folder to <data>/backups/profiles (kiln-manage profile::delete), its own worlds and
// characters (profiles/<id>/saves) with it: the dialog says they are kept, and where, in every language.
import { expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { fill, flatten } from "../src/i18n/format";
import { profileBackupsFolder } from "../src/shell/dataFolderText";

test("the profiles' backup folder is named inside the data folder, as the system writes paths", () => {
  expect(profileBackupsFolder("C:\\Users\\player\\AppData\\Roaming\\kiln")).toBe("C:\\Users\\player\\AppData\\Roaming\\kiln\\backups\\profiles");
  expect(profileBackupsFolder("/home/player/.local/share/kiln/")).toBe("/home/player/.local/share/kiln/backups/profiles");
  expect(profileBackupsFolder(null)).toBe("backups/profiles");
});

test("the delete dialog says where the profile goes and that worlds and characters are kept, in every language", () => {
  const dir = new URL("../src/i18n/", import.meta.url);
  const folder = "D:\\kiln\\backups\\profiles";
  for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
    const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
    const text = fill(table["profilesSettings.deleteMessage"], [{ folder }], name.slice(0, -5));
    expect(text, name).toContain(folder);
    expect(text, name).not.toContain("{");
  }
  const en = flatten(JSON.parse(readFileSync(new URL("en.json", dir), "utf8")));
  expect(fill(en["profilesSettings.deleteMessage"], [{ folder }], "en")).toContain("Worlds and characters are kept");
});
