import { expect, test } from "bun:test";
import { stopCauseLine, stopForProcess, stopFilter, stopIds, stopKey, stopSentence } from "../src/shell/stoppedStart";
import { filterRows, type ModRow } from "../src/shell/mods";
import type { StoppedStart } from "../src/api/commands";
const stop: StoppedStart = { kind: "roster", reason: "128 entries", mods: ["a"], names: ["A"], advice: "Switch one off", utc: "2026-11-15T12:00:00Z", pid: 42, exitCode: 19202 };
test("stop identity includes time to distinguish a reused pid", () => {
  expect(stopKey(stop)).not.toBe(stopKey({ ...stop, utc: "2026-11-16T12:00:00Z" }));
  expect(stopSentence(stop)).toContain("Survivors roster than the game can hold: A");
  expect(stopSentence({ ...stop, kind: "boot-mod" })).toBe("128 entries (A)");
});
test("a boot-mod stop with causes shows a plain lead and each mod's own message", () => {
  const boot: StoppedStart = {
    ...stop, kind: "boot-mod", exitCode: 19201, reason: "boot mod(s) backpack-upgrade-sizes (required)",
    mods: ["backpack-upgrade-sizes"], names: ["Backpack Upgrade Sizes"],
    causes: [{ modId: "backpack-upgrade-sizes", name: "Backpack Upgrade Sizes", message: "tiny must be a multiple of 8 between 8 and 128. Got 10." }],
  };
  expect(stopSentence(boot)).toBe("A mod could not finish preparing the game, so no world was loaded: Backpack Upgrade Sizes");
  expect(stopSentence({ ...boot, names: [] })).toBe("A mod could not finish preparing the game, so no world was loaded.");
  expect(stopCauseLine(boot.causes![0])).toBe("Backpack Upgrade Sizes: tiny must be a multiple of 8 between 8 and 128. Got 10.");
  expect(stopCauseLine({ message: "A and B conflict." })).toBe("A and B conflict.");
});
test("the content stop names the mods; its reason and advice are shown beside it", () => {
  const content: StoppedStart = { ...stop, kind: "content", reason: "kiln.assets refused the built GameKnowledgeResource", exitCode: 19203 };
  expect(stopSentence(content)).toBe("Kiln could not build the NPCs and quests of these mods, so no world was loaded: A");
  expect(stopSentence({ ...content, names: [] })).toBe("Kiln could not build the NPCs and quests of the mods, so no world was loaded.");
  expect(stopSentence(content)).not.toContain(content.reason);  // the notice shows the reason in its own line
});
test("the existing mods filter selects all named ids exactly, including punctuation", () => {
  const ids = ["a", "b,c", "c:d"];
  expect(stopIds(stopFilter(ids))).toEqual(ids);
  const rows = [...ids, "aa", "other"].map((id) => ({ id, name: id, kind: "kiln" })) as ModRow[];
  expect(filterRows(rows, stopFilter(ids), "").map((r) => r.id)).toEqual(ids);
  expect(filterRows(rows, "other", "").map((r) => r.id)).toEqual(["other"]);
  expect(stopIds("ids:%oops")).toEqual([]);
});

import { mockStoppedFile, readMockStop } from "../src/api/mockStoppedStart";
test("reading rules: current roster and required mod, unknown, malformed, stale, quit, and bounded input", () => {
  for (const kind of ["roster", "boot-mod", "content"] as const)
    expect(readMockStop(mockStoppedFile(kind, 42, 1000), 42, 900, 1100)?.kind).toBe(kind);
  expect(readMockStop(mockStoppedFile("content", 42, 1000), 42, 900, 1100)?.exitCode).toBe(19203);
  for (const kind of ["unknown", "garbled", "stale", "quit"] as const)
    expect(readMockStop(mockStoppedFile(kind, 42, 1000), 42, 900, 1100)).toBeNull();
  const file = mockStoppedFile("roster", 42, 1000);
  expect(readMockStop(file, 43, 900, 1100)).toBeNull();
  expect(readMockStop(file, 42, 1001, 1100)).toBeNull();
  expect(readMockStop(file, 42, 900, 999)).toBeNull();
  expect(readMockStop(" ".repeat(256 * 1024) + file, 42, 900, 1100)).toBeNull();
});

test("a proven later Steam process retires the saved refusal without comparing Proton pids", () => {
  const status = { running: true, started: "2026-11-15T12:01:00Z" };
  expect(stopForProcess(stop, status)).toBeNull();
  for (const started of [stop.utc, "2026-11-15T11:59:00Z", null, "invalid"])
    expect(stopForProcess(stop, { running: true, started })).toBe(stop);
  expect(stopForProcess(stop, { ...status, running: false })).toBe(stop);
  expect(stopForProcess({ ...stop, utc: "invalid" }, status)?.utc).toBe("invalid");
  expect(stopForProcess(stop, undefined)).toBe(stop);
  expect(stopForProcess(null, status)).toBeNull();
});
