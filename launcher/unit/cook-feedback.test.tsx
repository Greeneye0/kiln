// The OnBoot snapshot is a separate step. It can be current even when a mod just failed to cook.
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { CookRun, Task } from "../src/api/commands";
import { TaskProgress } from "../src/ui/TaskProgress";

function render(failures: string[], kind = "cook_run", state: Task["state"] = "done") {
  const task: Task<CookRun> = {
    id: "cook", kind, state, title: "Cook mods", progress: 1,
    started: "now", finished: "now", message: "The game data for OnBoot mods is current.",
    result: {
      mods: ["Healthy", ...failures].map((name) => ({
        id: name.toLowerCase(), name, reason: "lastFailed", ok: name === "Healthy", error: "private traceback",
      })),
      bootSnapshot: { status: "reused", emptyKinds: [] },
    },
  };
  return renderToStaticMarkup(<TaskProgress task={task} />);
}

test("a failed cook stays visible even if the OnBoot snapshot is current", () => {
  for (const failed of [["Flamebound Ledger"], ["Flamebound Ledger", "Second Mod"]]) {
    const html = render(failed);
    expect(html).toContain("k-tone-warn");
    for (const name of failed) expect(html).toContain(name);
    expect(html).not.toContain("Healthy");
    expect(html).not.toContain("private traceback");
    expect(html).not.toContain("is current");
  }
});

test("other tasks and successful cooks keep their status", () => {
  for (const html of [render([]), render(["Ledger"], "other"), render(["Ledger"], "cook_run", "running")]) {
    expect(html).toContain("is current");
    expect(html).not.toContain("k-tone-warn");
  }
});
