// The web admin's Configs page draws a live server's settings with the launcher's form: what a setting needs ([ShowWhen]) and a
// section that starts closed ([Collapsed]) have to come across from Kiln's live schema.
import { expect, test } from "bun:test";
import { toSnapshot } from "../src/admin/pages/AdminConfigsPage";
import type { ConfigFile } from "../src/admin/types";

test("a live config keeps showWhen, collapsed and step for the form", () => {
  const needs = { path: "look.motion", values: ["Fountain"], greyed: true };
  const live = {
    id: "water", mod: "water", kind: "server", file: "water.json", loadedAt: null, error: null, warnings: [],
    sections: [{ path: "look", comment: null, synced: false, collapsed: true, showWhen: { path: "on", values: [true] } }, { path: "other" }],
    entries: [
      { path: "on", type: "bool", default: true, value: true },
      { path: "look.height", type: "float", default: 3, value: 3, min: 1, max: 9, step: 0.5, showWhen: needs },
    ],
  } as unknown as ConfigFile;
  const s = toSnapshot(live);
  expect(s.sections[0]).toMatchObject({ collapsed: true, showWhen: { path: "on", values: [true] } });
  expect(s.sections[1].collapsed).toBeUndefined();
  expect(s.entries[1]).toMatchObject({ step: 0.5, showWhen: needs });
  expect(s.entries[0].showWhen).toBeUndefined();
});
