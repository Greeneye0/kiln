// "Remove old runtimes" without its looks (src/shell/oldRuntimes.ts): the button's number is what the dialog removes as it
// opens, the player's ticks win over the backend's, and every reason and every file that stayed has its words.
import { expect, test } from "bun:test";
import type { OldRuntime, RuntimeKept } from "../src/api/commands";
import { t } from "../src/i18n";
import { isTicked, keptWords, oldRuntimesButton, oldRuntimesView, rowId, sizeOf, stayedWords, tickedRows } from "../src/shell/oldRuntimes";

const row = (n: number, o: Partial<OldRuntime> = {}): OldRuntime =>
  ({ file: `kiln-runtime-${n}.zip`, stamp: `${n}`, version: `${n}`, created: null, size: n * 100, setAside: false, ticked: true, kept: null, ...o });
const kept = (n: number, k: RuntimeKept) => row(n, { ticked: false, kept: k });
const user = (name: string, path = `/${name}`) => ({ name, path });

test("the button counts what the dialog removes as it opens, and is not there without anything to remove", () => {
  expect(oldRuntimesButton([])).toBeNull();
  expect(oldRuntimesButton([kept(5, { why: "launcher" }), kept(4, { why: "used", by: [user("Enshrouded")] }), kept(3, { why: "installing" })])).toBeNull();
  expect(oldRuntimesButton([kept(5, { why: "launcher" }), row(4, { ticked: false }), row(2), row(1)])).toEqual({ size: 300 });
  // only the newest two can go: they are left to the player, so there is no number to promise
  expect(oldRuntimesButton([row(4, { ticked: false })])).toEqual({ size: 0 });
  // all held back by a server that cannot be read: the dialog says which one
  expect(oldRuntimesButton([kept(5, { why: "unknown", by: [user("My server")] })])).toEqual({ size: 0 });
});

test("the ticks: the backend's until the player changes one, for that very file only", () => {
  const list = [row(4, { ticked: false }), row(2), row(1)];
  const v = oldRuntimesView(list);
  expect(tickedRows(v).map((r) => r.version)).toEqual(["2", "1"]);
  const ticks = { [rowId(list[0])]: true, [rowId(list[2])]: false };
  expect(tickedRows(v, ticks).map((r) => r.version)).toEqual(["4", "2"]);
  expect(sizeOf(tickedRows(v, ticks))).toBe(600);
  // another file under the name of one the player ticked
  expect(isTicked({ ...list[0], stamp: "new" }, ticks)).toBe(false);
});

test("whoever cannot be read is named once", () => {
  const by = [user("My server"), user("Old game")];
  expect(oldRuntimesView([kept(3, { why: "unknown", by }), kept(2, { why: "unknown", by: [by[0]] }), row(1)]).unread).toEqual(by);
});

test("why a runtime stays, and what a removal left", () => {
  expect([
    keptWords(t, { why: "launcher" }), keptWords(t, { why: "installing" }),
    keptWords(t, { why: "used", by: [user("Enshrouded"), user("My server")] }), keptWords(t, { why: "unknown", by: [user("My server")] }),
  ]).toEqual(["Belongs to this launcher", "Being installed now", "Used by Enshrouded, My server", "Could be used by My server"]);
  const file = "replaced/kiln-runtime-1.zip";
  expect([
    stayedWords(t, { file, stayed: "failed", message: "os error 32" }), stayedWords(t, { file, stayed: "gone" }), stayedWords(t, { file, stayed: "changed" }),
    stayedWords(t, { file, stayed: "kept", kept: { why: "used", by: [user("Enshrouded")] } }),
  ]).toEqual([
    "kiln-runtime-1.zip could not be removed. An antivirus or another program may have it open.", "kiln-runtime-1.zip was already gone.",
    "kiln-runtime-1.zip is no longer the file that was listed.", "kiln-runtime-1.zip stays. Used by Enshrouded.",
  ]);
});
