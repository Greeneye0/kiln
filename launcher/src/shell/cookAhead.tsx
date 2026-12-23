// The background cook as the window sees it (src-tauri/src/commands/cook_ahead.rs; docs/kiln/launcher/app.md "Cooking
// mods"): a mod is cooked when it is installed. Its task (kind "cook_ahead", stage "<game>/<mod>") is what the mod's row
// shows meanwhile; a mod that could not be cooked is said once, and its row says so until a cook goes through.
import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { CookRun, GameId, Task, TaskId } from "../api/commands";
import { StepTrack, useTaskStep, useTasks } from "../ui";
import { notifyCook } from "./cook";

export const COOK_AHEAD = "cook_ahead";

/** The background cook's task while it works on a mod of this game, and that mod's id. */
export function useCookingAhead(gameId: GameId): { id: string; task: Task } | null {
  const task = useTasks((s) => s.order.map((id) => s.tasks[id])
    .find((x) => x.kind === COOK_AHEAD && x.state === "running" && x.stage?.startsWith(`${gameId}/`)));
  return task ? { id: task.stage!.slice(gameId.length + 1), task } : null;
}

/** The row's small progress: the task list's own track. */
export function CookingTrack({ task, label }: { task: Task; label: string }) {
  const step = useTaskStep(task);
  return (
    <span className="k-mod-cooking" data-testid="mod-cooking">
      <StepTrack step={step} small />
      <span>{label}</span>
    </span>
  );
}

/** Mount once, beside useTaskFeed: the rows' cook records are read again as the background cook goes on, and what it
 *  could not cook is said as after Play, unless Play waited for it (Play says it then). */
export function useCookAheadFeed() {
  const qc = useQueryClient();
  useEffect(() => {
    const said = new Set<TaskId>();
    const seen = new Map<TaskId, string>();
    const look = () => {
      for (const task of Object.values(useTasks.getState().tasks)) {
        if (task.kind !== COOK_AHEAD) continue;
        const now = `${task.state} ${task.stage ?? ""}`;
        if (seen.get(task.id) === now) continue;
        seen.set(task.id, now);
        // a mod's cook ended: the task went on to the next one, or ended
        void qc.invalidateQueries({ queryKey: ["cook_plan"] });
        const run = task.state === "done" ? (task.result as (CookRun & { joined?: boolean }) | undefined) : undefined;
        if (run && !run.joined && !said.has(task.id)) {
          said.add(task.id);
          notifyCook(run, { quietOk: true });
        }
      }
    };
    const off = useTasks.subscribe(look);
    look();
    return off;
  }, [qc]);
}
