// Owner 2026-11-29 (spec section 7, answer 4): the admin deck-out is Kilnwarden only. The Kiln Launcher's host must not list
// or show any of it: not the pages, not the ops, not the topics, not the fields. catalog.ts is the gate; this test pins it
// and scans the sources so that a page cannot reach a Kilnwarden-only op past it.
import { afterEach, describe, expect, test } from "bun:test";
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join, relative, resolve, sep } from "node:path";
import { configureAdmin } from "../src/api/admin";
import {
  KILNWARDEN_ONLY_OPS, KILNWARDEN_ONLY_PAGES, KILNWARDEN_ONLY_TOPICS, hostAllowsOp, hostAllowsTopic, hostHasFeature, hostIsKilnwarden, pageListed,
} from "../src/admin/catalog";

const SRC = resolve(import.meta.dir, "..", "src");
afterEach(() => configureAdmin({ transport: null }));

describe("the host gate", () => {
  test("the Kiln Launcher (no host kind, or its own) has none of it", () => {
    for (const host of [undefined, {}, { kind: "launcher" as const }]) {
      configureAdmin({ transport: null, host });
      expect(hostIsKilnwarden()).toBe(false);
      for (const f of ["stats", "tally", "playerSessions"] as const) expect(hostHasFeature(f)).toBe(false);
      for (const op of Object.keys(KILNWARDEN_ONLY_OPS)) expect(hostAllowsOp(op)).toBe(false);
      for (const topic of Object.keys(KILNWARDEN_ONLY_TOPICS)) expect(hostAllowsTopic(topic)).toBe(false);
      for (const seg of KILNWARDEN_ONLY_PAGES) expect(pageListed(seg)).toBe(false);
    }
  });

  test("Kilnwarden has all of it", () => {
    configureAdmin({ transport: null, host: { kind: "kilnwarden" } });
    expect(hostIsKilnwarden()).toBe(true);
    for (const f of ["stats", "tally", "playerSessions"] as const) expect(hostHasFeature(f)).toBe(true);
    for (const op of Object.keys(KILNWARDEN_ONLY_OPS)) expect(hostAllowsOp(op)).toBe(true);
    for (const topic of Object.keys(KILNWARDEN_ONLY_TOPICS)) expect(hostAllowsTopic(topic)).toBe(true);
    for (const seg of KILNWARDEN_ONLY_PAGES) expect(pageListed(seg)).toBe(true);
  });

  test("the ops and pages that were always there stay in the launcher", () => {
    configureAdmin({ transport: null });
    for (const op of ["players", "teleport", "zones_add", "altars_list", "heal", "save_status"]) expect(hostAllowsOp(op)).toBe(true);
    for (const seg of ["players", "map", "zones", "combat", "items", "spawn", "world", "creatures", "gamedata", "permissions", "content", "saves", "crashes"]) expect(pageListed(seg)).toBe(true);
  });

});

/** Every .ts/.tsx under src/admin (the pages and what they use), as [path relative to src with /, text]. */
function sources(): [string, string][] {
  const out: [string, string][] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      const p = join(dir, name);
      if (statSync(p).isDirectory()) {
        if (name === "mock" || name === "harness") continue;  // the browser mock and the web harness are test stand-ins
        walk(p);
      } else if (/\.tsx?$/.test(name)) out.push([relative(SRC, p).replaceAll(sep, "/"), readFileSync(p, "utf8")]);
    }
  };
  walk(join(SRC, "admin"));
  return out;
}

/** The files that may name a Kilnwarden-only op (as a string), and why each is behind the gate. A new file that names one
 *  fails the test until it is listed here with its reason. (catalog.ts's table of the first lane's ops has them as keys.) */
const MAY_NAME: Record<string, string> = {
  "admin/catalog.ts": "the gate's own lists (lane B5's op names)",
  "admin/api/stats-admin.ts": "typed calls; pages ask useHostOp first",
  "admin/api/creatures-admin.ts": "typed calls and the lists the gate is built from (lane B3)",
  "admin/api/protect-admin.ts": "typed calls and the lists the gate is built from (lane B4)",
  "admin/pages/AdminCombatPage.tsx": "useHostOp(\"combat_tally\") decides whether the Tally tab and its component exist",
  "admin/pages/CombatTally.tsx": "rendered only by that tab",
  "admin/pages/AdminSpawnersPage.tsx": "a Kilnwarden-only page: routed only where pageListed(\"spawners\")",
  "admin/pages/AdminRaidsPage.tsx": "a Kilnwarden-only page: routed only where pageListed(\"raids\")",
  "admin/pages/AdminTeamsPage.tsx": "a Kilnwarden-only page: routed only where pageListed(\"teams\")",
  "admin/pages/AdminBasesPage.tsx": "a Kilnwarden-only page: routed only where pageListed(\"bases\")",
  "admin/map/MapView.tsx": "the map's places, base overlay and team dots: each asks useHostOp / hostHasFeature first",
  "admin/pages/AdminZonesPage.tsx": "its new fields come only from useProtectFeatures (the host's setProtectFeaturesShown)",
  "admin/pages/zones/ZoneKinds.tsx": "the zone presets' tiles: mounted by the Zones page and the map's zone form only where useProtectFeatures() says so; its PvP note asks useHostOp(\"pvp_get\") and (\"pvp_set\")",
  "admin/pages/AdminPlayersPage.tsx": "useHostOp(\"powers_get\") with hostHasFeature(\"powers\") mounts the Powers panel",
  "admin/pages/AdminItemsPage.tsx": "useHostOp(\"item_edits_list\") / (\"progression_rules_get\") with hostHasFeature decide the Edits and Progression tabs",
  "admin/pages/players/PowersPanel.tsx": "mounted by the Players page only for hostHasFeature(\"powers\")",
  "admin/pages/items/ItemEditsPanel.tsx": "mounted by the Items page only for hostHasFeature(\"itemEdits\")",
  "admin/pages/items/ProgressionRulesPanel.tsx": "mounted by the Items page only for hostHasFeature(\"progression\")",
};

describe("no page reaches a Kilnwarden-only op around the gate", () => {
  const files = sources();
  const OPS = Object.keys(KILNWARDEN_ONLY_OPS);
  const source = (path: string) => files.find(([p]) => p === path)![1];

  test("only the listed files name one", () => {
    const named = files.filter(([, text]) => OPS.some((op) => new RegExp(`["'\`]${op}["'\`]`).test(text))).map(([p]) => p).sort();
    expect(named).toEqual(Object.keys(MAY_NAME).sort());
  });

  test("the gate has every op of the lanes (the deck-out's whole op list)", () => {
    expect(OPS.length).toBe(2 + 15 + 12 + 2 + 4 + 2);
    for (const op of ["server_stats", "combat_tally", "places_set", "raid_launch", "teams_member", "pvp_set", "objects_remove", "chest_label", "powers_set", "item_edits_set", "progression_rules_set"])
      expect(KILNWARDEN_ONLY_OPS).toHaveProperty(op);
    // creature_spawn is an older op that gained fields: it stays for both hosts
    expect(KILNWARDEN_ONLY_OPS).not.toHaveProperty("creature_spawn");
    expect(Object.keys(KILNWARDEN_ONLY_TOPICS).sort()).toEqual(["raids", "spawners", "tally"]);
    expect([...KILNWARDEN_ONLY_PAGES].sort()).toEqual(["bases", "raids", "spawners", "teams"]);
  });

  test("a page that shows the Tally tab asks the host first", () => {
    expect(source("admin/pages/AdminCombatPage.tsx")).toContain('useHostOp("combat_tally")');
    expect(source("admin/pages/CombatTally.tsx")).not.toContain("useHasOp");
  });

  test("the player session view and its columns are behind hostHasFeature", () => {
    const page = source("admin/pages/AdminPlayersPage.tsx");
    expect(page).toContain('hostHasFeature("playerSessions")');
    expect(page).toMatch(/sessions && /);
    expect(page).toMatch(/session=\{sessions \?/);
  });

  test("lane B5's panels are mounted only for a host that has their feature", () => {
    expect(source("admin/pages/AdminPlayersPage.tsx")).toContain('hostHasFeature("powers")');
    const items = source("admin/pages/AdminItemsPage.tsx");
    expect(items).toContain('hostHasFeature("itemEdits")');
    expect(items).toContain('hostHasFeature("progression")');
    // and they call no panel of the lane without it (each tab also needs its view op in the session: useHostOp)
    expect(items).toMatch(/view === "edits" && edits/);
    expect(items).toMatch(/view === "progression" && progression/);
  });

  test("the Zones page's new fields wait for the host (setProtectFeaturesShown, off by default)", () => {
    expect(source("admin/pages/AdminZonesPage.tsx")).toContain("useProtectFeatures()");
    expect(source("admin/api/protect-admin.ts")).toContain("let featuresShown = false;");
    expect(source("admin/api/protect-admin.ts")).toMatch(/return featuresShown && has;/);
  });

  test("the zone presets, kinds and effects wait for the host too: the Kiln Launcher's zone forms are as they were", () => {
    // the Zones page: the tiles, the kinds' badges and the heal and calm fields only where `extended`
    const zones = source("admin/pages/AdminZonesPage.tsx");
    expect(zones).toContain("const extended = useProtectFeatures();");
    expect(zones).toContain('kind={extended ? kind : "custom"} tiles={extended && tiles}');
    expect(zones).toContain("zoneEffectsOf(extended ? g : null)");
    expect(zones).toContain("zoneArgs(form, extended, effects.list, shapes)");
    // the zone shapes (0.2.0-dev.32.3): the Sphere / Box tiles and the box editor only where `extended`
    expect(zones).toContain("const shapes = zoneShapesOf(extended ? g : null);");
    expect(zones).toContain("{extended ? (\n        <Field label={t(\"admin.zones.shape.label\")}>");
    // (the box editor only where the server takes boxes too: elsewhere a box says it keeps its size, nothing to change)
    expect(zones).toContain("{extended && boxes && f.shape === \"box\" && f.size ? (");
    // the map: the preset form, the kinds' colours and words, no radius to change on a base's zone
    const map = source("admin/map/MapView.tsx");
    expect(map).toContain("const zoneKinds = useProtectFeatures();");
    expect(map).toMatch(/form: zoneKinds\s*\? <ZonePresetForm /);
    expect(map).toContain(": <ZoneMapForm ");
    expect(map).toContain("sub: zoneKinds ? zoneSummary(z) : (isBox ? t(\"admin.map.zoneSubSize\"");
    // a box's size is changed only on Kilnwarden; no radius change on a box anywhere (Kiln.Admin refuses it)
    expect(map).toContain("...(isBox ? (zoneKinds && okSize(z.size) ? [{ t: t(\"admin.map.changeSize\"), keep: true, fn: () => sizeEdit(z, point) }] : []) : zoneKinds && z.base ? [] : [{ t: t(\"admin.map.changeRadius\")");
    expect(map).toContain("if (!z || !zoneKinds || z.shape !== \"box\" || z.base) return;");
    // only those two mount the tiles; the tiles' PvP note asks the session for both of its ops
    const users = files.filter(([, text]) => /<ZoneKindTiles\b/.test(text)).map(([p]) => p).sort();
    expect(users).toEqual(["admin/map/MapView.tsx", "admin/pages/AdminZonesPage.tsx"]);
    const shapeUsers = files.filter(([, text]) => /<(ZoneShapeTiles|BoxEditor)\b/.test(text)).map(([p]) => p).sort();
    expect(shapeUsers).toEqual(["admin/map/MapView.tsx", "admin/pages/AdminZonesPage.tsx"]);
    const kinds = source("admin/pages/zones/ZoneKinds.tsx");
    expect(kinds).toContain('useHostOp("pvp_get")');
    expect(kinds).toContain('useHostOp("pvp_set")');
    expect(kinds).toContain("enabled: has");
    // the altars by base on the map come from bases_list, which only Kilnwarden asks for
    expect(map).toContain("altarGroups(altars, hasBases ? basesQ.data : null)");
  });

  // A moderator's session lists the deck-out's lists and none of its changes (Kilnwarden's KapPolicy: views Moderator, writes
  // Admin; ready.ops is what the gate allows). The pages must then show what they list, read-only: a page that waits for a
  // write op tells a moderator "needs a newer Kiln.Admin" instead (lane B6's review).
  const VIEWS = new Set(["server_stats", "combat_tally", "places_list", "spawners_list", "groups_list", "raids_list", "teams_list", "pvp_get",
    "bases_list", "objects_list", "powers_get", "item_edit_fields", "item_edits_list", "progression_rules_get"]);
  const UI_FILES = Object.keys(MAY_NAME).filter((p) => p.endsWith(".tsx"));

  test("the views and the changes split the gate's whole op list", () => {
    for (const op of VIEWS) expect(KILNWARDEN_ONLY_OPS).toHaveProperty(op);
    expect(OPS.filter((op) => !VIEWS.has(op)).length).toBe(OPS.length - VIEWS.size);
  });

  test("a Kilnwarden-only page waits only for the ops it lists (NeedsOp never names a change)", () => {
    for (const path of UI_FILES) {
      for (const m of source(path).matchAll(/<NeedsOp\s+ops=\{?(\[[^\]]*\]|"[^"]*")/g)) {
        const named = [...m[1].matchAll(/"([a-z_]+)"/g)].map((x) => x[1]);
        for (const op of named.filter((o) => o in KILNWARDEN_ONLY_OPS)) expect(`${path}: ${op}`).toBe(`${path}: ${VIEWS.has(op) ? op : "a list op, not " + op}`);
      }
    }
  });

  test("every change a page or panel can send, it asks the session for first (useHostOp): without it the control is not there", () => {
    for (const path of UI_FILES) {
      const text = source(path);
      for (const m of text.matchAll(/useAdminCall(?:<[^"]*?>)?\(\s*"([a-z_]+)"/g)) {
        const op = m[1];
        if (!(op in KILNWARDEN_ONLY_OPS) || VIEWS.has(op)) continue;
        expect(`${path}: ${text.includes(`useHostOp("${op}")`) ? "asks" : "does not ask"} for ${op}`).toBe(`${path}: asks for ${op}`);
      }
    }
  });

  test("a Kilnwarden-only page is a page of the package, and the routes mount only the pages the host lists", () => {
    // (index.tsx pulls in the map's Leaflet, which needs a window: read its source)
    const index = source("admin/index.tsx");
    for (const seg of KILNWARDEN_ONLY_PAGES) expect(index).toContain(`["${seg}", `);
    expect(index).toContain("ADMIN_PAGES.filter(([seg]) => pageListed(seg))");
  });
});
