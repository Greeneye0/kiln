// The header's tabs (src/shell/navTabs.ts; Settings > General > Tabs): the defaults (Profiles, Catalog, Runtime,
// Conflicts and Community hidden), the player's choices winning over them and over a later default, the open page's
// tab showing while it is open, Community's while Kiln support has a new reply, a tab this launcher does not have,
// Show all and Reset.
import { expect, test } from "bun:test";
import { NAV_MAIN, NAV_SIDE, navFor } from "../src/shell/nav";
import {
  NAV_DEFAULT_HIDDEN, NAV_FIXED, allTabsShown, anyTabChoice, chooseTab, headerTabs, isFixedTab, resetTabs, showAllTabs, tabInHeader, tabWanted,
  type TabState,
} from "../src/shell/navTabs";

const all = () => true;
const ids = (s: TabState) => headerTabs(NAV_MAIN, s).map((n) => n.id);

test("every header tab has an id, unique, and the fixed and default-hidden ones are real tabs", () => {
  const every = [...NAV_MAIN, ...NAV_SIDE].map((n) => n.id);
  expect(new Set(every).size).toBe(every.length);
  for (const id of [...NAV_FIXED, ...NAV_DEFAULT_HIDDEN]) expect(every).toContain(id);
  expect(NAV_DEFAULT_HIDDEN.some(isFixedTab)).toBe(false);
  // a page's tab is found from its path (the open page's own shows while it is open)
  expect(navFor("/profiles")?.id).toBe("profiles");
  expect(navFor("/runtime")?.id).toBe("runtime");
  expect(navFor("/catalog")?.id).toBe("catalog");
  expect(navFor("/studio/pack-1/mods")?.id).toBe("studio");
  expect(navFor("/")?.id).toBe("play");
});

test("never touched: Profiles, Catalog, Runtime, Conflicts and Community are hidden, the rest shown", () => {
  for (const choices of [undefined, null, {}]) {
    expect(ids({ choices, available: all })).toEqual(["play", "logs", "doctor", "saves", "editor", "studio", "servers"]);
  }
  for (const id of ["profiles", "catalog", "runtime", "conflicts", "community"]) expect(tabWanted(id, {})).toBe(false);
  for (const id of ["play", "logs", "doctor", "saves", "editor", "studio", "servers", "settings", "about"]) expect(tabWanted(id, undefined)).toBe(true);
});

test("the player's choice wins over the default, both ways", () => {
  expect(ids({ choices: { runtime: true, logs: false }, available: all })).toEqual(["play", "runtime", "doctor", "saves", "editor", "studio", "servers"]);
  expect(tabWanted("runtime", { runtime: true })).toBe(true);
  expect(tabWanted("logs", { logs: false })).toBe(false);
  // a value that is not true or false is no choice (the backend drops those too)
  expect(tabWanted("runtime", { runtime: "yes" } as unknown as Record<string, boolean>)).toBe(false);
  expect(tabWanted("logs", { logs: 0 } as unknown as Record<string, boolean>)).toBe(true);
});

test("a choice is kept even where it matches today's default, so a later default leaves it", () => {
  // the player showed Logs (already shown) and hid Runtime (already hidden): both are stored as choices
  let c = chooseTab(undefined, "logs", true);
  c = chooseTab(c, "runtime", false);
  expect(c).toEqual({ logs: true, runtime: false });
  expect(anyTabChoice(c)).toBe(true);
  // another default would not move them: the stored choice is read first
  expect(tabWanted("logs", c)).toBe(true);
  expect(tabWanted("runtime", c)).toBe(false);
  // the earlier choices object is not changed
  const before = { saves: false };
  chooseTab(before, "saves", true);
  expect(before).toEqual({ saves: false });
});

test("Play, Settings and About can't be hidden", () => {
  expect(chooseTab({}, "play", false)).toEqual({});
  expect(chooseTab({}, "settings", false)).toEqual({});
  expect(tabWanted("play", { play: false })).toBe(true);
  expect(tabWanted("about", { about: false })).toBe(true);
  expect(ids({ choices: { play: false }, available: all })[0]).toBe("play");
});

test("the open page's tab shows while it is open, and goes when the player leaves", () => {
  expect(ids({ choices: {}, available: all, active: "conflicts" })).toContain("conflicts");
  expect(ids({ choices: {}, available: all, active: "logs" })).not.toContain("conflicts");
  expect(ids({ choices: { saves: false }, available: all, active: "saves" })).toContain("saves");
  // in the header's order, not at the end
  const withRuntime = ids({ choices: {}, available: all, active: "runtime" });
  expect(withRuntime.indexOf("runtime")).toBe(1);
});

test("a new reply from Kiln support brings a hidden Community tab back while it is unread", () => {
  expect(ids({ choices: {}, available: all, calling: ["community"] })).toContain("community");
  expect(ids({ choices: {}, available: all, calling: [] })).not.toContain("community");
  // hidden by choice too: the reply still shows
  expect(tabInHeader("community", { choices: { community: false }, available: all, calling: ["community"] })).toBe(true);
});

test("a tab this launcher does not have never shows, open or chosen", () => {
  const noCatalog = (id: string) => id !== "catalog";
  expect(tabInHeader("catalog", { choices: { catalog: true }, available: noCatalog })).toBe(false);
  expect(tabInHeader("catalog", { choices: { catalog: true }, available: noCatalog, active: "catalog" })).toBe(false);
  const noCommunity = (id: string) => id !== "community";
  expect(tabInHeader("community", { choices: {}, available: noCommunity, calling: ["community"] })).toBe(false);
});

test("Show all shows every tab the player can hide, by choice; Reset leaves no choice", () => {
  const hideable = NAV_MAIN.map((n) => n.id).filter((id) => !isFixedTab(id));
  const shown = showAllTabs({ logs: false, someOld: false }, hideable);
  expect(allTabsShown(shown, hideable)).toBe(true);
  expect(ids({ choices: shown, available: all })).toEqual(NAV_MAIN.map((n) => n.id));
  // every hideable tab is a stored choice (a later default leaves them shown); a choice for a tab not listed stays
  for (const id of hideable) expect(shown[id]).toBe(true);
  expect(shown.someOld).toBe(false);
  expect(shown.play).toBeUndefined();
  expect(allTabsShown({}, hideable)).toBe(false);
  // Reset: no choice left, the defaults again
  const reset = resetTabs();
  expect(anyTabChoice(reset)).toBe(false);
  expect(anyTabChoice(undefined)).toBe(false);
  expect(ids({ choices: reset, available: all })).toEqual(ids({ choices: undefined, available: all }));
});

test("Settings finds the Tabs row by a page's name and opens it from /settings#tabs", async () => {
  const { buildIndex } = await import("../src/pages/settings/searchIndex");
  const { resolveAnchor, search } = await import("../src/pages/settings/model");
  const items = buildIndex({ dist: "direct", nexus: true, crucible: true, tauri: false, client: true });
  for (const q of ["Profiles", "Conflicts", "runtime", "hide tabs", "Community"]) expect(search(items, q).map((i) => i.id), q).toContain("navTabs");
  expect(resolveAnchor("tabs")).toEqual({ section: "general", group: "tabs" });
  expect(resolveAnchor("header")).toEqual({ section: "general", group: "tabs" });
});
