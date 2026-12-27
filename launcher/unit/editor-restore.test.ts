// The editor's Restore (src/editor/kiln/session.js restoreBackup): refused with its reason while the game runs, where it
// answered false and both editors showed nothing; and a restore whose read-back fails still counts as restored (the file
// was replaced), with the page saying why the save could not be read.
import { afterEach, beforeEach, expect, test } from "bun:test";
// @ts-ignore: the editor is plain JavaScript
import * as session from "../src/editor/kiln/session.js";
// @ts-ignore
import api from "../src/editor/src/tauri-api.js";
import { setLanguage } from "../src/i18n";

const model = { path: "C:/saves/abc", name: "Hero", modified: 1 };
const backup = { path: "C:/saves/abc-1", modified: 0, kind: "game" };
const real = { restoreBackup: api.restoreBackup, openSave: api.openSave };

beforeEach(() => {
  setLanguage("en");
  session.useSession.setState({ model, orig: model, running: false, saving: false, restoring: false, opening: false, status: null });
});
afterEach(() => {
  api.restoreBackup = real.restoreBackup;
  api.openSave = real.openSave;
});

test("while the game runs a restore is refused with the reason, and nothing is written", async () => {
  let wrote = 0;
  api.restoreBackup = async () => { wrote++; return true; };
  session.useSession.setState({ running: true });
  await expect(session.restoreBackup(backup)).rejects.toThrow("Close the game first");
  expect(wrote).toBe(0);
  expect(session.useSession.getState().model).toBe(model);
});

test("a restore whose read-back fails is still restored, and the page says why the save could not be read", async () => {
  api.restoreBackup = async () => true;
  api.openSave = async () => { throw new Error("read failed"); };
  expect(await session.restoreBackup(backup)).toBe(true);
  const s = session.useSession.getState();
  expect(s.model).toBe(null);
  expect(s.status).toMatchObject({ tone: "err", text: "read failed" });
  expect(s.restoring).toBe(false);
});
