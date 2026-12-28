// (1.0.0) New building or terrain materials defined while a local server runs wait for the next start
// (ServerStatus.pendingMaterials, kiln_manage::server::pending_materials): singular/plural counts, display name
// fallback to id, multiple mods, and the page's own Restart button beside it.
//   bun test unit/server-pending-materials.test.tsx
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { PendingMaterials } from "../src/api/commands";
import { PendingMaterialsView, pendingModNames } from "../src/pages/servers/PendingMaterialsNotice";
import en from "../src/i18n/en.json";

const text = (html: string) => html.replace(/<[^>]+>/g, " ").replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/\s+/g, " ").trim();
const buttons = (html: string) =>
  [...html.matchAll(/<button([^>]*)>([\s\S]*?)<\/button>/g)].map((m) => ({
    label: text(m[2]),
    disabled: /disabled/.test(m[1]),
  }));
const view = (pending: PendingMaterials, busy = false, restarting = false) =>
  renderToStaticMarkup(<PendingMaterialsView pending={pending} busy={busy} restarting={restarting} onRestart={() => {}} />);

test("one material uses singular and shows Restart beside it", () => {
  const html = view({ count: 1, mods: [{ id: "brick-pack", name: "Brick Pack", count: 1 }] });
  expect(html).toContain('role="status"');
  expect(html).toContain('data-pending-materials="1"');
  const words = text(html);
  expect(words).toContain(en.servers.pendingMaterials.title);
  expect(words).toContain("1 new material (from Brick Pack) waits for the next start. Until then, players with these mods may not be able to join.");
  expect(buttons(html)).toEqual([{ label: "Restart", disabled: false }]);
});

test("several materials and several mods use plural and display name else id", () => {
  const html = view({
    count: 3,
    mods: [
      { id: "brick-pack", name: "Brick Pack", count: 2 },
      { id: "stone-craft", name: null, count: 1 },
    ],
  });
  expect(html).toContain('data-pending-materials="3"');
  const words = text(html);
  expect(words).toContain("3 new materials (from Brick Pack, stone-craft) wait for the next start. Until then, players with these mods may not be able to join.");
  expect(pendingModNames([{ id: "a", name: "  ", count: 1 }, { id: "b", count: 1 }])).toBe("a, b");
});

test("Restart waits while an action runs, and nothing renders when count is zero or mods is empty", () => {
  const busy = view({ count: 2, mods: [{ id: "brick-pack", name: "Brick Pack", count: 2 }] }, true, true);
  expect(buttons(busy)).toEqual([{ label: "Restart", disabled: true }]);
  expect(view({ count: 0, mods: [{ id: "brick-pack", name: "Brick Pack", count: 0 }] })).toBe("");
  expect(view({ count: 2, mods: [] })).toBe("");
});
