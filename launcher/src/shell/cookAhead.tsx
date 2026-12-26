// The background cook as the window sees it (src-tauri/src/commands/cook_ahead.rs; docs/kiln/launcher/app.md "Cooking
// mods"): a mod is cooked when it is installed. Its task (kind "cook_ahead", stage "<game>/<mod1>,<mod2>,...") is what
// each running mod's row shows meanwhile; a mod that could not be cooked is said once, and its row says so until a cook
// goes through.
import { useEffect, useMemo } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { CookRun, GameId, Task, TaskId } from "../api/commands";
import { StepTrack, useTaskStep, useTasks } from "../ui";
import { shownTasks } from "../ui/TaskProgress";
import { notifyCook } from "./cook";

export const COOK_AHEAD = "cook_ahead";

/** The mods of this game the background cook works on now (in plan order); null while it waits for somebody else
 *  (stage "<game>/"). */
export function cookingMods(tasks: Record<TaskId, Task>, order: TaskId[], gameId: GameId): { ids: string[]; task: Task } | null {
  const task = order.map((id) => tasks[id]).find((x) => x?.kind === COOK_AHEAD && x.state === "running" && x.stage?.startsWith(`${gameId}/`));
  const raw = task?.stage?.slice(gameId.length + 1) ?? "";
  const ids = raw ? raw.split(",").filter(Boolean) : [];
  return task && ids.length ? { ids, task } : null;
}

/** The first mod of this game the background cook works on now; null while it waits for somebody else (stage "<game>/"). */
export function cookingMod(tasks: Record<TaskId, Task>, order: TaskId[], gameId: GameId): { id: string; task: Task } | null {
  const now = cookingMods(tasks, order, gameId);
  return now ? { id: now.ids[0], task: now.task } : null;
}

/** The mod ids of this game currently cooking in the background. Memoised on the stage string so tool lines do not
 *  redraw the list of mods. */
export function useCookingAhead(gameId: GameId): Set<string> {
  const key = useTasks((s) => cookingMods(s.tasks, s.order, gameId)?.ids.join(",") ?? "");
  return useMemo(() => new Set(key ? key.split(",") : []), [key]);
}

/** The row's small progress: the task list's own track. It follows the task by itself. */
export function CookingTrack({ gameId, label }: { gameId: GameId; label: string }) {
  const step = useTaskStep(useTasks((s) => cookingMods(s.tasks, s.order, gameId)?.task));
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
      const { tasks, order } = useTasks.getState();
      for (const task of Object.values(tasks)) {
        if (task.kind !== COOK_AHEAD) continue;
        const run = task.state === "done" ? (task.result as (CookRun & { joined?: boolean }) | undefined) : undefined;
        // Revisit the failure if the Play that was going to report it is canceled or fails.
        const report = run?.mods?.some((m) => !m.ok) && (!run.joined || shownTasks(tasks, order).includes(task.id));
        const now = `${task.state} ${task.stage ?? ""} ${report}`;
        if (seen.get(task.id) === now) continue;
        seen.set(task.id, now);
        // a mod's cook ended: the task went on to the next one, or ended
        void qc.invalidateQueries({ queryKey: ["cook_plan"] });
        if (run && report && sayOnce(task.id)) notifyCook(run, { quietOk: true });
      }
    };
    const off = useTasks.subscribe(look);
    look();
    return off;
  }, [qc]);
}
