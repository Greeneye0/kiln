// The task store (src/ui/TaskProgress.tsx useTasks): the tray shows the newest 30, and the map behind it no longer keeps
// every task of the launcher's life. Pages that watch a task they started read it by id, so the newest finished ones stay
// (up to 200 in all), and a running task or one the tray shows is never dropped.
import { beforeEach, expect, test } from "bun:test";
import type { Task } from "../src/api/commands";
import { useTasks } from "../src/ui/TaskProgress";

const task = (id: string, state: Task["state"]): Task =>
  ({ id, kind: "library_import", title: `import ${id}`, state, progress: null, message: null, started: "2026-12-27T05:00:00Z", finished: null });

beforeEach(() => useTasks.setState({ tasks: {}, order: [] }));

test("finished tasks past the newest 200 are dropped, the oldest first", () => {
  const { upsert } = useTasks.getState();
  upsert(task("held", "running"));
  for (let i = 0; i < 500; i++) upsert(task(`t${i}`, "done"));
  const s = useTasks.getState();
  expect(Object.keys(s.tasks).length).toBeLessThanOrEqual(200);
  expect(s.tasks.t499?.state).toBe("done");    // the newest stays
  expect(s.tasks.t0).toBeUndefined();          // the oldest went
  expect(s.tasks.held?.state).toBe("running"); // running: never dropped, however old
  expect(s.order.length).toBe(30);
  for (const id of s.order) expect(s.tasks[id]).toBeDefined();
});

test("a store under the limit keeps everything", () => {
  const { upsert } = useTasks.getState();
  for (let i = 0; i < 150; i++) upsert(task(`t${i}`, i % 2 ? "done" : "failed"));
  expect(Object.keys(useTasks.getState().tasks).length).toBe(150);
});
