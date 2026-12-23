// The background cook as the window sees it (src-tauri/src/commands/cook_ahead.rs; docs/kiln/launcher/app.md "Cooking
// mods"): a mod is cooked when it is installed. Its task (kind "cook_ahead", stage "<game>/<mod>") is what the mod's row
// shows meanwhile; a mod that could not be cooked is said once, and its row says so until a cook goes through.
import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { CookRun, GameId, Task, TaskId } from "../api/commands";
import { StepTrack, useTaskStep, useTasks } from "../ui";
import { notifyCook } from "./cook";

export const COOK_AHEAD = "cook_ahead";

/** The mod of this game the background cook works on now; null while it waits for somebody else (stage "<game>/"). */
export function cookingMod(tasks: Record<TaskId, Task>, order: TaskId[], gameId: GameId): { id: string; task: Task } | null {
  const task = order.map((id) => tasks[id]).find((x) => x?.kind === COOK_AHEAD && x.state === "running" && x.stage?.startsWith(`${gameId}/`));
  const id = task?.stage?.slice(gameId.length + 1);
  return task && id ? { id, task } : null;
}

/** [`cookingMod`]'s id. Only the id: the tools print many lines a second, and a list of mods must not be drawn again for
 *  each of them. */
export const useCookingAhead = (gameId: GameId): string | null => useTasks((s) => cookingMod(s.tasks, s.order, gameId)?.id ?? null);

/** The row's small progress: the task list's own track. It follows the task by itself. */
export function CookingTrack({ gameId, label }: { gameId: GameId; label: string }) {
  const step = useTaskStep(useTasks((s) => cookingMod(s.tasks, s.order, gameId)?.task));
  return (
    <span className="k-mod-cooking" data-testid="mod-cooking">
      <StepTrack step={step} small />
      <span>{label}</span>
    </span>
  );
}

const SAID_KEY = "kiln.cookAhead.said";
const session = () => { try { return typeof sessionStorage === "undefined" ? null : sessionStorage; } catch { return null; } };

/** The tasks whose failed mods were said already. Kept for this run of the launcher (sessionStorage): the task list keeps
 *  ended tasks, and switching between the desktop and the Deck view, or a reload of the page, must not say them again. */
export function sayOnce(id: TaskId, store: Pick<Storage, "getItem" | "setItem"> | null = session()): boolean {
  let said: string[] = [];
  try {
    const was: unknown = JSON.parse(store?.getItem(SAID_KEY) ?? "[]");
    if (Array.isArray(was)) said = was.filter((x): x is string => typeof x === "string");
  } catch { /* not ours: written new */ }
  if (said.includes(id)) return false;
  try { store?.setItem(SAID_KEY, JSON.stringify([...said, id].slice(-100))); } catch { /* private mode, full */ }
  return true;
}

/** Mount once, beside useTaskFeed: the rows' cook records are read again as the background cook goes on, and what it
 *  could not cook is said as after Play, unless Play waited for it (Play says it then). */
export function useCookAheadFeed() {
  const qc = useQueryClient();
  useEffect(() => {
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
        if (run && !run.joined && run.mods?.some((m) => !m.ok) && sayOnce(task.id)) notifyCook(run, { quietOk: true });
      }
    };
    const off = useTasks.subscribe(look);
    look();
    return off;
  }, [qc]);
}
