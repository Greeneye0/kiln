import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { CapabilitiesJson, CapabilityRow } from "../src/api/commands";
import { capabilityConflicts } from "../src/registry/capabilityConflicts";
import { CapabilityConflictsCard } from "../src/registry/CapabilityConflictsCard";
import en from "../src/i18n/en.json";
import { readdirSync, readFileSync } from "node:fs";

const row = (name: string, reason: string, reasonText: string, state = "unavailable"): CapabilityRow =>
  ({ name, state, reason, reasonText, source: "service:kiln-tools.dll" });
const caps = (...capabilities: CapabilityRow[]): CapabilitiesJson => ({ format: 1, kiln: "0.2.0-dev.32.38", pid: 7, written: "2026-12-12T17:00:00Z",
  side: "client", exe: { sha256: "a".repeat(64), verified: true }, hooks: true, generation: 3, capabilities });

// What native presentation.cpp writes (qualify_hook): the symbol, the module with its path, the reason in words.
const FIND = "symbol tools/TerrainConfigLookup: changed by find.dll [greeneye/find/find.dll] (hooked or patched by someone else); Kiln does not put its own hook over it";

test("a conflict row names the ability, the game function and the module that changed it", () => {
  const rows = capabilityConflicts(caps(row("tools.material_lookup", "conflict", FIND)));
  expect(rows).toEqual([{ name: "tools.material_lookup", symbol: "tools/TerrainConfigLookup", module: "find.dll", path: "greeneye/find/find.dll", text: FIND }]);
});

test("a module without a path, one outside every module, and a module name with spaces", () => {
  const plain = "symbol tools/RootIdentity: changed by another module (hooked or patched by someone else); Kiln does not put its own hook over it";
  const outside = "symbol tools/MaterialPreview: changed by code outside any module (hooked or patched by someone else); Kiln does not put its own hook over it";
  const spaced = "symbol items/Find: changed by Find (Items).dll [mods/[test]/Find (Items).dll] (hooked or patched by someone else); Kiln does not put its own hook over it";
  const [a, b, c] = capabilityConflicts(caps(row("tools.identity", "conflict", plain), row("tools.preview", "conflict", outside), row("z.spaced", "conflict", spaced)));
  expect(a).toMatchObject({ symbol: "tools/RootIdentity", module: "another module", path: "" });
  expect(b).toMatchObject({ symbol: "tools/MaterialPreview", module: "code outside any module", path: "" });
  expect(c).toMatchObject({ symbol: "items/Find", module: "Find (Items).dll", path: "mods/[test]/Find (Items).dll" });
});

test("brackets in a DLL name are part of the name even when its directory has brackets too", () => {
  const text = "symbol tools/RootIdentity: changed by Find [beta].dll [mods/Tools [beta]/Find [beta].dll] (hooked or patched by someone else); skipped";
  expect(capabilityConflicts(caps(row("tools.identity", "conflict", text)))[0]).toMatchObject({
    module: "Find [beta].dll", path: "mods/Tools [beta]/Find [beta].dll",
  });
});

test("only unavailable rows with the conflict reason count, sorted by name", () => {
  const rows = capabilityConflicts(caps(
    row("b.late", "conflict", FIND), row("a.early", "conflict", FIND),
    row("tools.preview", "symbol-missing", "no such symbol"), row("tools.identity", "none", "", "available"),
    row("tools.brush_families", "conflict", FIND, "available"), row("ui.ammo", "other-12", "later Kiln code")));
  expect(rows.map((r) => r.name)).toEqual(["a.early", "b.late"]);
});

test("a text in another shape still lists the row, with its own words, never a guess", () => {
  const [r] = capabilityConflicts(caps(row("x.y", "conflict", "something a later Kiln wrote")));
  expect(r).toEqual({ name: "x.y", symbol: "", module: "", path: "", text: "something a later Kiln wrote" });
  const html = renderToStaticMarkup(<CapabilityConflictsCard rows={[r]} />);
  expect(html).toContain("something a later Kiln wrote");
  expect(html).not.toContain("Changed by");
  expect(html).not.toContain("Game function:");
});

test("no report, a newer report format or no rows lists nothing", () => {
  expect(capabilityConflicts(null)).toEqual([]);
  expect(capabilityConflicts(undefined)).toEqual([]);
  expect(capabilityConflicts({ ...caps(row("a", "conflict", FIND)), format: 2 })).toEqual([]);
  expect(capabilityConflicts(caps())).toEqual([]);
  expect(renderToStaticMarkup(<CapabilityConflictsCard rows={[]} written="2026-12-12T17:00:00Z" />)).toBe("");
});

test("the card shows the module name, the game function and the file, once per ability", () => {
  const rows = capabilityConflicts(caps(row("tools.material_lookup", "conflict", FIND)));
  const html = renderToStaticMarkup(<CapabilityConflictsCard rows={rows} written="2026-12-12T17:00:00Z" />);
  expect(html).toContain(en.capabilityConflicts.title);
  expect(html).toContain("Changed by find.dll");
  expect(html).toContain("Game function: tools/TerrainConfigLookup");
  expect(html).toContain("File: greeneye/find/find.dll");
  expect(html).toContain("tools.material_lookup");
  expect(html.match(/data-testid="capability-conflict"/g)?.length).toBe(1);
  // the file's own time, not now: a player sees which start this is from
  expect(html).toContain("Reported ");
});

test("the strings are in en.json, outside registry.* (that namespace is mirrored by every language), and every key used exists", () => {
  expect(Object.keys(en.capabilityConflicts).sort()).toEqual(["asOf", "changedBy", "path", "sub", "symbol", "title"]);
  const dir = new URL("../src/registry/", import.meta.url);
  const used = new Set<string>();
  for (const file of readdirSync(dir).filter((f) => /CapabilityConflictsCard\.tsx$/.test(f)))
    for (const m of readFileSync(new URL(file, dir), "utf8").matchAll(/t\("capabilityConflicts\.(\w+)"/g)) used.add(m[1]);
  expect([...used].sort()).toEqual(Object.keys(en.capabilityConflicts).sort());
  expect(Object.keys((en as Record<string, unknown>).registry as object).some((k) => k === "capabilityConflicts")).toBe(false);
});
