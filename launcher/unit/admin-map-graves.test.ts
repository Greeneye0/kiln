// The admin map's Graves layer (0.2.0-dev.33.17, peter's request: on a 7-player server real deaths flood the map):
//   - "Show graves on the map": a layer of its own, on or off per server, remembered with that server's history
//     (localStorage kiln.admin.history.v1.<id>);
//   - "Clear graves": the graves so far leave the map and the lists for good. Kiln.Admin sends its last 50 deaths with
//     every state push, so the cleared ones stay in the history (hidden) and are never recorded again; a death after the
//     clear shows; waypoints, the death list and the rest stay.
// The map itself (the layer drawn or not, the confirm step, both hosts): tests/admin-map-graves.spec.ts.
//   bun test unit/admin-map-graves.test.ts
import { beforeEach, describe, expect, test } from "bun:test";
import type { AdminState } from "../src/api/admin";
import { clearGraves, gravesShown, historyOf, record, saveWaypoint, setGravesShown, shownGraves, useHistoryStore } from "../src/admin/history";

const data = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage = {
  getItem: (k: string) => data.get(k) ?? null,
  setItem: (k: string, v: string) => void data.set(k, v),
  removeItem: (k: string) => void data.delete(k),
};

const KEY = (id: string) => `kiln.admin.history.v1.${id}`;
/** The history is written 400 ms after its last change. */
const saved = () => Bun.sleep(450);
/** As after a restart of the launcher (or a reload of Kilnwarden's page): the history read again from localStorage. */
const reload = () => useHistoryStore.setState({ by: {} });

type Death = NonNullable<AdminState["deaths"]>[number];
const death = (entity: number, clock: number, x = 100): Death => ({ entity, clock, pos: { x, y: 40, z: -200 } });
/** A state push of Kiln.Admin: its players and its last 50 health-polling deaths (`deaths`), as every push sends them. */
const push = (deaths: Death[], combat: AdminState["combatDeaths"] = []): AdminState => ({
  clock: 1, kiln: "0.2.0-dev.33.17", ready: true,
  players: [{ entity: 7, name: "Brannoc", steamId: "76561198000000101" }, { entity: 8, name: "Ysolde", steamId: "76561198000000102" }] as AdminState["players"],
  deaths, combatDeaths: combat,
});
const keys = (id: string) => shownGraves(historyOf(id)).map((g) => g.key);

let n = 0;
let id = "";
beforeEach(() => {
  data.clear();
  reload();
  id = `lab-${++n}`;
});

describe("the Graves layer's switch", () => {
  test("is on until switched off, and the choice is kept per server across a restart", async () => {
    expect(gravesShown(historyOf(id))).toBe(true);
    setGravesShown(id, false);
    expect(gravesShown(historyOf(id))).toBe(false);
    // another server keeps its own (on)
    expect(gravesShown(historyOf(`${id}-other`))).toBe(true);
    await saved();
    expect(JSON.parse(data.get(KEY(id))!).gravesHidden).toBe(true);
    reload();
    expect(gravesShown(historyOf(id))).toBe(false);
    expect(gravesShown(historyOf(`${id}-other`))).toBe(true);

    setGravesShown(id, true);
    await saved();
    expect(JSON.parse(data.get(KEY(id))!).gravesHidden).toBeUndefined();
    reload();
    expect(gravesShown(historyOf(id))).toBe(true);
  });

  test("hides graves from the map only: they are still recorded, and still listed once it is on again", () => {
    setGravesShown(id, false);
    record(id, push([death(7, 100.5), death(8, 220)]));
    expect(historyOf(id).graves.length).toBe(2);
    expect(keys(id)).toEqual(["7|1005", "8|2200"]);
    setGravesShown(id, true);
    expect(keys(id)).toEqual(["7|1005", "8|2200"]);
  });

  test("switching to the same value changes nothing (no write)", async () => {
    const before = historyOf(id);
    setGravesShown(id, true);
    expect(historyOf(id)).toBe(before);
    await saved();
    expect(data.has(KEY(id))).toBe(false);
  });
});

describe("Clear graves", () => {
  test("old graves go, new deaths show, waypoints and the death list stay", () => {
    const combat = [{ entity: 7, killer: 0, origin: "Kiln", pos: { x: 1, y: 2, z: 3 }, time: 1765000000, victimName: "Brannoc" }];
    record(id, push([death(7, 100), death(8, 200)], combat));
    expect(saveWaypoint(id, "Home", { x: 10, y: 20, z: 30 })).toBeNull();
    expect(keys(id)).toEqual(["7|1000", "8|2000"]);

    clearGraves(id, true);
    expect(keys(id)).toEqual([]);
    const h = historyOf(id);
    expect(h.waypoints.map((w) => w.name)).toEqual(["Home"]);
    expect(h.deaths.map((d) => d.key)).toEqual(["7|1765000000"]);
    expect(Object.keys(h.players).length).toBe(2);
    // the cleared graves stay in the history, hidden: the server's list knows them, so they are not recorded again
    expect(h.graves.length).toBe(2);

    // the next push sends the same last 50: nothing comes back
    record(id, push([death(7, 100), death(8, 200)], combat));
    expect(keys(id)).toEqual([]);
    // a death after the clear shows, with the old ones still in the server's list
    record(id, push([death(7, 100), death(8, 200), death(7, 300.25, 555)], combat));
    expect(keys(id)).toEqual(["7|3003"]);
    expect(shownGraves(historyOf(id))[0].pos.x).toBe(555);
    expect(historyOf(id).waypoints.length).toBe(1);
  });

  test("cleared graves stay cleared after a restart, when the server's last 50 come in again", async () => {
    const last50 = Array.from({ length: 50 }, (_, i) => death(7 + (i % 2), 1000 + i * 10));
    record(id, push(last50));
    expect(keys(id).length).toBe(50);
    clearGraves(id, true);
    await saved();
    reload();
    expect(keys(id)).toEqual([]);
    record(id, push(last50));
    expect(keys(id)).toEqual([]);
    // one more death: the server's list drops its oldest and adds it; only that one shows
    record(id, push([...last50.slice(1), death(8, 5000)]));
    expect(keys(id)).toEqual(["8|50000"]);
    await saved();
    reload();
    expect(keys(id)).toEqual(["8|50000"]);
  });

  test("a clear before any push from the server: the deaths of the next push are as old as the clear", async () => {
    // graves recorded in an earlier session; meanwhile the server's list gained one this launcher never saw
    record(id, push([death(7, 100)]));
    await saved();
    reload(); // a new session: nothing pushed yet
    expect(historyOf(id).graves.length).toBe(1);
    clearGraves(id, false);
    expect(historyOf(id).gravesClearPending).toBe(true);
    expect(keys(id)).toEqual([]);
    // the first push lists the old death and the unseen one: both happened before the clear
    record(id, push([death(7, 100), death(8, 150)]));
    expect(keys(id)).toEqual([]);
    expect(historyOf(id).gravesClearPending).toBeUndefined();
    expect(historyOf(id).graves.length).toBe(2);
    // after that first push, a new death shows as usual
    record(id, push([death(7, 100), death(8, 150), death(8, 400)]));
    expect(keys(id)).toEqual(["8|4000"]);
  });

  test("the pending clear ends with the first push, even one without deaths (a server without health polling)", () => {
    clearGraves(id, false);
    record(id, { clock: 1, kiln: "0.2.0-dev.33.17", ready: true });
    expect(historyOf(id).gravesClearPending).toBeUndefined();
    record(id, push([death(7, 10)]));
    expect(keys(id)).toEqual(["7|100"]);
  });

  test("clearing again later hides the graves recorded since the first clear", () => {
    record(id, push([death(7, 100)]));
    clearGraves(id, true);
    record(id, push([death(7, 100), death(8, 200)]));
    expect(keys(id)).toEqual(["8|2000"]);
    clearGraves(id, true);
    expect(keys(id)).toEqual([]);
    record(id, push([death(7, 100), death(8, 200)]));
    expect(keys(id)).toEqual([]);
  });

  test("a clear covers every grave so far, even one stamped later than the clock now says (the clock was set back)", () => {
    const realNow = Date.now;
    try {
      record(id, push([death(7, 100)]));
      Date.now = () => realNow() - 3_600_000; // an hour back
      clearGraves(id, true);
      expect(keys(id)).toEqual([]);
      record(id, push([death(7, 100), death(8, 200)]));
      expect(keys(id)).toEqual(["8|2000"]);
    } finally {
      Date.now = realNow;
    }
  });

  test("a history without a clear, or with a clear time that is not a number, shows every grave", () => {
    record(id, push([death(7, 100), death(8, 200)]));
    expect(keys(id)).toEqual(["7|1000", "8|2000"]);
    const h = historyOf(id);
    expect(shownGraves({ ...h, gravesClearedAt: "soon" as unknown as number })).toEqual(h.graves);
    expect(shownGraves({ ...h, gravesClearedAt: Number.NaN })).toEqual(h.graves);
  });
});
