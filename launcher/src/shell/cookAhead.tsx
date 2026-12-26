// The background cook as the window sees it (src-tauri/src/commands/cook_ahead.rs; docs/kiln/launcher/app.md "Cooking
// mods"): a mod is cooked when it is installed. Its task (kind "cook_ahead", stage "<game>/<mod1>,<mod2>,...") is what
// each running mod's row shows meanwhile; a mod that could not be cooked is said once, and its row says so until a cook
// goes through.
import { useEffect, useMemo, useRef } from "react";
import { useQueryClient } from "@tanstack/react-query";
import type { CookRun, GameId, Task, TaskId } from "../api/commands";
import { t, useT } from "../i18n";
import { StepTrack, useTaskStep, useTasks } from "../ui";
import { displayTaskMessage } from "../ui/taskTitle";
import { shownTasks } from "../ui/TaskProgress";
import { notifyCook } from "./cook";

export const COOK_AHEAD = "cook_ahead";
const PREPASS_STAGE = "prepass";

/** The mods of this game the background cook works on now (in plan order); null while it waits for somebody else
 *  (stage "<game>/") or runs the ShroudForge pre-start pass (stage "<game>/prepass"). */
export function cookingMods(tasks: Record<TaskId, Task>, order: TaskId[], gameId: GameId): { ids: string[]; task: Task } | null {
  const task = order.map((id) => tasks[id]).find((x) => x?.kind === COOK_AHEAD && x.state === "running" && x.stage?.startsWith(`${gameId}/`));
  const raw = task?.stage?.slice(gameId.length + 1) ?? "";
  const ids = raw ? raw.split(",").filter((id) => Boolean(id) && id !== PREPASS_STAGE) : [];
  return task && ids.length ? { ids, task } : null;
}

export interface PrepCount {
  done: number;
  total: number;
}

const WAITING_OR_PAUSED = new Set([
  "Waiting for the launcher's other work",
  "Paused while the game runs",
  "Paused while the game starts",
  "Paused while Steam updates the game",
]);

/** Extracts `{ done, total }` from a background preparation task message (both Kiln cooks and ShroudForge prepass). */
export function parsePrepCount(message: string | null | undefined): PrepCount | null {
  if (!message) return null;
  let m = message.match(/^Preparing mods for the next start: (\d+) of (\d+)$/);
  if (m) return { done: Number(m[1]), total: Number(m[2]) };
  m = message.match(/^Cooking \d+ mods \((\d+) of (\d+) done(?:, \d+ failed)?\)$/);
  if (m) return { done: Number(m[1]), total: Number(m[2]) };
  m = message.match(/^Cooking .+ \((\d+) of (\d+)\)$/);
  if (m) return { done: Number(m[1]), total: Number(m[2]) };
  m = message.match(/^Preparing ShroudForge mods: .+ \((\d+) of (\d+)\)$/);
  if (m) return { done: Number(m[1]), total: Number(m[2]) };
  return null;
}

function monotonicPrepCount(parsed: PrepCount | null, remembered: PrepCount | null): PrepCount | null {
  if (!parsed) return remembered;
  if (!remembered) return parsed;
  const total = Math.max(parsed.total, remembered.total);
  const done = Math.min(Math.max(parsed.done, remembered.done), total);
  return { done, total };
}

function preparingTask(tasks: Record<TaskId, Task>, order: TaskId[], gameId: GameId) {
  return shownTasks(tasks, order).map((id) => tasks[id])
    .find((x) => x.kind === COOK_AHEAD && x.state === "running" && x.stage?.startsWith(`${gameId}/`));
}

/** Running background preparation for `gameId`, or null when idle or Play shows it. */
export function backgroundPrep(
  tasks: Record<TaskId, Task>,
  order: TaskId[],
  gameId: GameId,
  remembered: PrepCount | null = null,
  tr = t,
): { task: Task; text: string; count: PrepCount | null } | null {
  const task = preparingTask(tasks, order, gameId);
  if (!task) return null;
  if (task.message && WAITING_OR_PAUSED.has(task.message)) {
    return { task, text: displayTaskMessage(task.message, tr), count: remembered };
  }
  const count = monotonicPrepCount(parsePrepCount(task.message), remembered);
  const text = count
    ? tr("shell.cook.prepNextStartCount", { done: count.done, total: count.total })
    : tr("shell.cook.prepNextStart");
  return { task, text, count };
}

/** Slim status strip on the Mods page while background preparation runs; renders nothing when idle, never blocks Play. */
export function BackgroundPrepBanner({ gameId, deck = false }: { gameId: GameId; deck?: boolean }) {
  const tr = useT();
  const task = useTasks((s) => preparingTask(s.tasks, s.order, gameId));
  const last = useRef<{ id: TaskId; count: PrepCount | null }>({ id: "", count: null });
  if (!task) {
    last.current = { id: "", count: null };
  } else {
    const parsed = parsePrepCount(task.message);
    if (last.current.id !== task.id) last.current = { id: task.id, count: parsed };
    else last.current.count = monotonicPrepCount(parsed, last.current.count);
  }
  const step = useTaskStep(task);
  if (!task) return null;
  const prep = backgroundPrep({ [task.id]: task }, [task.id], gameId, last.current.count, tr);
  if (!prep) return null;
  return (
    <div className={deck ? "deck-mods-prep" : "k-mods-prep"} role="status" aria-live="polite" aria-atomic="true" data-testid="mods-background-prep">
      <StepTrack step={step} small />
      <span className={deck ? "deck-mods-prep-text" : "k-mods-prep-text"}>{prep.text}</span>
    </div>
  );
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
