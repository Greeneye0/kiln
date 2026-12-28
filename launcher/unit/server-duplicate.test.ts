// Duplicate a server (1.0.0): which servers offer it, and the name of the copy.
import { expect, test } from "bun:test";
import { canDuplicate, copyName } from "../src/pages/servers/DuplicateServer";
import { utf8Bytes } from "../src/pages/servers/NewServerWizard";
import type { ServerInstanceX } from "../src/pages/servers/serverApi";

const srv = (p: Partial<ServerInstanceX>) => ({ id: "lab", name: "Lab", kind: "local", dir: "/srv/lab", ...p }) as ServerInstanceX;

test("servers whose files are on this PC can be duplicated, linked and rented ones not", () => {
  for (const runner of ["kilnctl", "steam", "windows"] as const) expect(canDuplicate(srv({ runner }))).toBe(true);
  expect(canDuplicate(srv({ kind: "remote", runner: "remote", dir: null }))).toBe(false);
  expect(canDuplicate(srv({ kind: "remote", runner: "rented", dir: null }))).toBe(false);
  expect(canDuplicate(srv({ runner: "control" }))).toBe(false);
  expect(canDuplicate(undefined)).toBe(false);
});

test("the copy's name fits the 64 bytes a name may have, without cutting a letter in half", () => {
  const t = (_: string, v: { name: string }) => `${v.name} (copy)`;
  expect(copyName("Lab", t)).toBe("Lab (copy)");
  const long = copyName("冰霜岛".repeat(9), t);
  expect(utf8Bytes(long)).toBeLessThanOrEqual(64);
  expect(long).toMatch(/^[冰霜岛]+ \(copy\)$/);
});
