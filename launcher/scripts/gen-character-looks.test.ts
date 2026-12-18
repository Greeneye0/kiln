// The appearance pickers' lists (src/editor/data/character-looks.json) are what Kiln.Visuals' table makes.
import { expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { build, looksName, OUT, render, TSV } from "./gen-character-looks";

test("the committed look lists are what the TSV makes (run bun scripts/gen-character-looks.ts)", () => {
  expect(readFileSync(OUT, "utf8")).toBe(render(build(readFileSync(TSV, "utf8"))));
});

test("the lists hold the creator's presets, colours, voices and styles with Kiln's style names", () => {
  const [table] = build(readFileSync(TSV, "utf8")).tables;
  expect(table.build).toBe(27410447);
  expect(table.presets).toHaveLength(54);
  expect(table.presets.filter((p) => p.n > 0)).toHaveLength(25);
  expect(table.presets[0]).toMatchObject({ n: 1, id: "8dda1c5c", body: 1, skin: "2df51029" });
  expect([table.colors.skin, table.colors.hair, table.colors.eyes, table.colors.eyebrows].map((l) => l.length)).toEqual([15, 23, 15, 8]);
  expect(table.colors.skin.every((c) => /^[0-9a-f]{6}$/.test(c.swatch))).toBe(true);
  expect(table.voices).toHaveLength(10);
  expect(table.hairstyles).toHaveLength(40);
  expect(table.beards).toHaveLength(14);
  expect(table.beards.find((b) => b.id === "00000000")).toMatchObject({ n: 1, name: "" });
  expect(table.colors.hair.filter((c) => c.knowledge).length).toBeGreaterThan(0);
});

test("style names follow DisplayNames.Looks", () => {
  expect(looksName("VC_Hair_01_02_pony_bun")).toBe("Hair: Pony Bun");
  expect(looksName("VC_Hair01_longtied")).toBe("Hair: Long Tied");
  expect(looksName("VC_Beard02_chincurtain")).toBe("Beard: Chin Curtain");
  expect(looksName("VC_Haircap_01_buzz")).toBe("Hair Cap: Buzz");
});
