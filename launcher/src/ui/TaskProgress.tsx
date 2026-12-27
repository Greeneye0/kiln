// Long tasks: a store fed by `kiln://task`, <TaskProgress/> (the step track: one slim channel per step, in place of a
// progress bar), the header's <TaskTray/> (a label and a small track), and `runTask(start)` which awaits a TaskId
// command's result:
//   const receipt = await runTask(() => runtimeInstall(gameId, version), { done: "Installed" });
import { X } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { create } from "zustand";
import { onKilnEvent, taskCancel, taskList, type CookRun, type KilnError, type Task, type TaskId } from "../api/commands";
import { t, useT } from "../i18n";
import { IconButton } from "./Button";
import { inWords } from "./format";
import { useExitGhost } from "./motion";
import { displayTaskMessage, displayTaskTitle } from "./taskTitle";
import { toast } from "./Toast";

export { displayTaskMessage, displayTaskTitle };

interface Waiter { resolve: (r: unknown) => void; reject: (e: KilnError) => void }

interface TaskStore {
  tasks: Record<TaskId, Task>;
  order: TaskId[];
  upsert: (t: Task) => void;
  clearFinished: () => void;
}

const waiters = new Map<TaskId, Waiter[]>();
const finished = (task: Task) => task.state === "done" || task.state === "failed" || task.state === "canceled";

// Pages that watch a task they started read it by id after it ended, so finished tasks stay well past the tray's 30. Past
// this many in all, the oldest finished ones the tray doesn't show go; a running or queued task never does.
const KEEP_TASKS = 200;
function pruned(tasks: Record<TaskId, Task>, order: TaskId[]): Record<TaskId, Task> {
  const ids = Object.keys(tasks) as TaskId[];
  let over = ids.length - KEEP_TASKS;
  if (over <= 0) return tasks;
  const shown = new Set(order);
  const kept = {} as Record<TaskId, Task>;
  for (const id of ids) {  // first added first
    if (over > 0 && finished(tasks[id]) && !shown.has(id)) { over--; continue; }
    kept[id] = tasks[id];
  }
  return kept;
}

function settle(task: Task) {
  const ws = waiters.get(task.id);
  if (!ws || !finished(task)) return;
  waiters.delete(task.id);
  for (const w of ws) {
    if (task.state === "done") w.resolve(task.result ?? null);
    else w.reject(task.error ?? { code: task.state === "canceled" ? "canceled" : "internal", message: task.message ?? endedText(task) });
  }
}

/** "Installing Kiln failed", "Installing Kiln canceled": a finished task's sentence when it left no message. */
function endedText(task: Task): string {
  const title = displayTaskTitle(task.title);
  return task.state === "canceled" ? t("ui.taskProgress.titleCanceled", { title }) : t("ui.taskProgress.titleFailed", { title });
}

export const useTasks = create<TaskStore>((set, get) => ({
  tasks: {},
  order: [],
  upsert: (news) => {
    const s = get();
    // every page shows a task's error from here, so it is put into the player's language once
    const error = news.error && inWords(news.error);
    const task = error ? { ...news, error, message: news.message === news.error?.message ? error.message : news.message } : news;
    // a task never runs again once it ended: task_list's answer at start can arrive after the event of its end, and
    // must not bring it back to running (Play waits for running activations, shell/applying.ts)
    const was = s.tasks[task.id];
    if (was && finished(was) && !finished(task)) return;
    const order = s.order.includes(task.id) ? s.order : [task.id, ...s.order].slice(0, 30);
    set({ tasks: pruned({ ...s.tasks, [task.id]: task }, order), order });
    settle(task);
  },
  clearFinished: () => {
    const s = get();
    const keep = s.order.filter((id) => !finished(s.tasks[id]));
    set({ order: keep, tasks: Object.fromEntries(keep.map((id) => [id, s.tasks[id]])) });
  },
}));

/** Mount once (the shell does): subscribes to kiln://task and loads running tasks. */
export function useTaskFeed() {
  useEffect(() => {
    let off: (() => void) | undefined;
    let live = true;
    // the list is read once the listener is in: a task that ends between the list's answer and the listener would
    // otherwise stay running here for good, and Play waits for running activations (shell/applying.ts)
    onKilnEvent("kiln://task", (task) => useTasks.getState().upsert(task)).then((f) => (live ? (off = f) : f()), () => {})
      .then(() => (live ? taskList() : []))
      .then((ts) => ts.forEach((task) => useTasks.getState().upsert(task))).catch(() => {});
    return () => { live = false; off?.(); };
  }, []);
}

/** Resolves with the task's result, rejects with its KilnError. */
export function waitTask<R = unknown>(id: TaskId): Promise<R> {
  const task = useTasks.getState().tasks[id];
  if (task && finished(task)) return task.state === "done" ? Promise.resolve(task.result as R) : Promise.reject(task.error ?? { code: "internal", message: task.message ?? t("ui.taskProgress.taskFailed") });
  return new Promise<R>((resolve, reject) => {
    waiters.set(id, [...(waiters.get(id) ?? []), { resolve: resolve as (r: unknown) => void, reject }]);
  });
}

export interface RunTaskOptions<R = unknown> {
  /** Success toast. */
  done?: string;
  /** The success toast's second line, from the result (none when it returns nothing). */
  detail?: (result: R) => string | undefined;
  /** Error toast title (the error message is the detail). */
  failed?: string;
  /** No error toast (the caller shows the error). */
  quiet?: boolean;
}

/** Starts a TaskId command and awaits its result; toasts on success/failure. */
export async function runTask<R = unknown>(start: () => Promise<TaskId>, opts: RunTaskOptions<R> = {}): Promise<R> {
  try {
    const id = await start();
    const r = await waitTask<R>(id);
    if (opts.done) toast.ok(opts.done, opts.detail?.(r));
    return r;
  } catch (e) {
    const k = e as KilnError;
    if (!opts.quiet && k?.code !== "canceled") toast.error(e, opts.failed);
    throw e;
  }
}

/** How one step stands: waiting, running (this one), done, failed or canceled. */
export type PipState = "pending" | "active" | "done" | "failed" | "canceled";

/** One step of a track: a slim channel. Each state differs by shape as well as colour (ui.css, "steps"): empty while it
 *  waits, part-filled molten ember while it runs, filled gold when done, a red fill with a white cross when it failed, an
 *  empty grey channel struck through when it was canceled. Decoration: the text beside it says the same. */
export function StepPip({ state = "pending" }: { state?: PipState }) {
  return <span className={"k-step" + (state === "pending" ? "" : ` ${state}`)} aria-hidden><i /></span>;
}

export interface StepTrackProps {
  /** The running step (0-based): the steps before it are done; -1 = none has started; `count` or more = all done. */
  step: number;
  count?: number;
  small?: boolean;
  /** It ended badly: the step at `step` shows it (a red cross, or a struck-through grey step) instead of running. */
  end?: "failed" | "canceled";
  /** What the steps are for (the task's or the step's name). Given, the track is a progress bar for assistive technology
   *  named by it, and (unless `indeterminate`) it says "Step 2 of 3" as its value and as its tooltip; without one it is
   *  decoration (the text beside it says it). */
  label?: string;
  /** The steps only show that work goes on (they step along on a timer): no "Step n of m" claimed and no tooltip. The
   *  progress bar has no value (an indeterminate one) unless `percent` gives it. */
  indeterminate?: boolean;
  /** With `indeterminate`: how far the work is (0 to 100), when it reports that, as the progress bar's value. */
  percent?: number;
}

/** The step track: `count` steps, those before `step` done, the one at `step` running (or `end`). */
export function StepTrack({ step, count = 3, small, end, label, indeterminate, percent }: StepTrackProps) {
  const t = useT();
  const pips = Array.from({ length: count }, (_, i) => <StepPip key={i} state={i < step ? "done" : i === step ? (end ?? "active") : "pending"} />);
  const cls = small ? "k-steps k-steps-s" : "k-steps";
  if (label === undefined) return <span className={cls} aria-hidden>{pips}</span>;
  if (indeterminate) {
    const value = percent === undefined ? {} : { "aria-valuemin": 0, "aria-valuemax": 100, "aria-valuenow": Math.min(100, Math.max(0, percent)) };
    return <span className={cls} role="progressbar" aria-label={label} {...value}>{pips}</span>;
  }
  const done = Math.min(Math.max(step, 0), count);
  const n = Math.min(done + 1, count);
  const text = step >= count ? t("ui.taskProgress.stepsDone")
    : step < 0 ? t("ui.taskProgress.stepWaiting")
    : end === "failed" ? t("ui.taskProgress.stepFailed", { n, count })
    : end === "canceled" ? t("ui.taskProgress.stepCanceled", { n, count })
    : t("ui.taskProgress.stepOf", { n, count });
  // The tooltip sits on a presentational wrapper, not on the progress bar: a `title` on the bar would become its
  // description and be read after the value, which says the same.
  return (
    <span className="k-steps-tip" role="presentation" title={text}>
      <span className={cls} role="progressbar" aria-label={label} aria-valuemin={0} aria-valuemax={count} aria-valuenow={done} aria-valuetext={text}>{pips}</span>
    </span>
  );
}

/** Which step runs for a task: by its progress, or stepping along while it has none. */
export function useTaskStep(task: Task | undefined): number {
  const [tick, setTick] = useState(0);
  const indet = !!task && !finished(task) && (task.progress === null || task.progress === undefined);
  useEffect(() => {
    if (!indet) return;
    const id = setInterval(() => setTick((n) => n + 1), 900);
    return () => clearInterval(id);
  }, [indet]);
  if (!task) return -1;
  if (task.state === "done") return 3;
  if (finished(task)) return -1;
  if (indet) return tick % 3;
  return Math.min(2, Math.floor((task.progress ?? 0) * 3));
}

/** A determinate bar, kept for callers outside the step track. */
export function ProgressBar({ value }: { value: number | null | undefined }) {
  const v = value ?? 0;
  return (
    <div className="k-progress" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(v * 100)}>
      <div className="k-progress-bar" style={{ width: `${Math.max(2, v * 100)}%` }} />
    </div>
  );
}

/** One task: title, step track, message, cancel. Pass a task or its id. While an install downloads the Kiln runtime
 *  (its stage, shell/runtimeDownload.tsx) it can always be canceled: nothing is in the game yet. */
export function TaskProgress({ task, taskId, cancel = true }: { task?: Task; taskId?: TaskId; cancel?: boolean }) {
  const t = useT();
  const fromStore = useTasks((s) => (taskId ? s.tasks[taskId] : undefined));
  const tk = task ?? fromStore;
  const step = useTaskStep(tk);
  if (!tk) return null;
  const running = !finished(tk);
  // a task that ended badly shows the step it stopped at: by its progress, else the first
  const ended = tk.state === "failed" || tk.state === "canceled" ? tk.state : undefined;
  const at = ended ? Math.min(2, Math.floor((tk.progress ?? 0) * 3)) : step;
  // A cook completes even on partial failure so Play can continue. Its last progress line may be from OnBoot.
  const mods = (tk.kind === "cook_run" || tk.kind === "cook_ahead") && tk.state === "done" ? (tk.result as CookRun | undefined)?.mods : undefined;
  const failed = Array.isArray(mods) ? mods.filter((m) => !m.ok) : [];
  const failure = failed.length === 1 ? t("shell.cook.oneNotCooked", { name: failed[0].name })
    : failed.length ? [t("shell.cook.manyNotCooked", { count: failed.length }), failed.map((m) => m.name).join(", ")].join(" · ") : null;
  const message = tk.error?.message ?? failure ?? (tk.message ? displayTaskMessage(tk.message, t) : null);
  const word = failure ? t("doctor.level.warning") : tk.state === "done" ? t("ui.taskProgress.done") : tk.state === "failed" ? t("ui.taskProgress.failed") : tk.state === "canceled" ? t("ui.taskProgress.canceled") : null;
  const title = displayTaskTitle(tk.title, t);
  return (
    <div className="k-task" role="status" aria-label={word ? t("ui.taskProgress.titleState", { title, state: word }) : title}>
      <div className="k-task-head">
        <StepTrack step={at} end={ended} small label={title} indeterminate percent={tk.progress === null || tk.progress === undefined ? undefined : Math.round(tk.progress * 100)} />
        <span className="k-ellipsis" style={{ flex: 1 }}>{title}</span>
        {word && <span className={`k-word-sm k-tone-${failure ? "warn" : tk.state === "done" ? "ok" : tk.state === "failed" ? "err" : "idle"}`}>{word}</span>}
        {running && tk.progress !== null && tk.progress !== undefined && <span className="k-task-pct">{Math.round(tk.progress * 100)}%</span>}
        {running && (cancel || tk.stage === "runtime_download") && <IconButton label={t("ui.taskProgress.cancelTask", { title })} size="s" icon={<X />} onClick={() => taskCancel(tk.id).catch((e) => toast.error(e))} />}
      </div>
      {message && <div className="k-task-msg" data-menu-copy={message} title={message}>{message}</div>}
    </div>
  );
}

/** The tasks the list shows, in its order. Play waits for the background cook that runs and tells its progress as its own
 *  (src-tauri/src/commands/cook.rs), so the two are one cook and Play's entry stands for both: while Play waits (its
 *  task's stage is "<game>/", the background cook's "<game>/<mods>"), and while Play still shows the result. */
export function shownTasks(tasks: Record<TaskId, Task>, order: TaskId[]): TaskId[] {
  const plays = order.map((id) => tasks[id]).filter((x) => x.kind === "cook_run" && x.stage && (x.state === "running" || x.state === "done"));
  return order.filter((id) => {
    const x = tasks[id];
    if (x.kind !== "cook_ahead") return true;
    if (!finished(x)) return !plays.some((p) => p.state === "running" && x.stage?.startsWith(p.stage!));
    const run = x.result as (CookRun & { gameId?: string; joined?: boolean }) | undefined;
    if (x.state !== "done" || !run?.joined || !Array.isArray(run.mods)) return true;
    return !plays.some((p) => {
      if (run.gameId ? p.stage !== `${run.gameId}/` : !x.stage?.startsWith(p.stage!)) return false;
      if ((p.finished && p.finished < x.started) || (x.finished && x.finished < p.started)) return false;
      return p.state === "running" || run.mods.every((m) => (p.result as CookRun | undefined)?.mods?.some((other) => other.id === m.id));
    });
  });
}

/** The header's tasks: the running task's name and a small step track; opens the list. Nothing shows while idle. */
export function TaskTray() {
  const t = useT();
  const { tasks, order: all, clearFinished } = useTasks();
  const order = shownTasks(tasks, all);
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);
  const runningIds = order.filter((id) => !finished(tasks[id]));
  const lead = runningIds.length ? tasks[runningIds[0]] : undefined;
  const step = useTaskStep(lead);
  const pop = useRef<HTMLDivElement>(null);
  useExitGhost(pop, open);
  useEffect(() => {
    if (!open) return;
    const close = (e: MouseEvent) => { if (!ref.current?.contains(e.target as Node)) setOpen(false); };
    const esc = (e: KeyboardEvent) => { if (e.key === "Escape") setOpen(false); };
    document.addEventListener("mousedown", close);
    document.addEventListener("keydown", esc);
    return () => { document.removeEventListener("mousedown", close); document.removeEventListener("keydown", esc); };
  }, [open]);
  if (!order.length) return null;
  const leadTitle = lead ? displayTaskTitle(lead.title, t) : "";
  const label = lead ? (runningIds.length > 1 ? t("ui.taskProgress.andMore", { title: leadTitle, count: runningIds.length - 1 }) : leadTitle) : t("ui.taskProgress.tasks");
  return (
    <div className="k-tray" ref={ref}>
      <button type="button" className={"k-tray-btn" + (lead ? "" : " idle")} onClick={() => setOpen((o) => !o)} aria-expanded={open} aria-haspopup="dialog"
        aria-label={lead ? t("ui.taskProgress.tasksLabel", { label }) : t("ui.taskProgress.tasks")} title={label}>
        <span className="k-sc">{label}</span>
        {/* (33.12 R3 §3.3) Hearth Dusk's count of running tasks: keyed by the count, so it pops (160 ms) when it changes */}
        {lead && <span className="k-tray-count" key={runningIds.length} aria-hidden>{runningIds.length}</span>}
        {lead && <StepTrack step={step} small />}
      </button>
      {open && (
        <div ref={pop} className="k-tray-pop" role="dialog" aria-label={t("ui.taskProgress.tasks")}>
          <div className="k-tray-head">
            <span className="k-panel-title">{t("ui.taskProgress.tasks")}</span>
            {order.length > runningIds.length && <button type="button" className="k-link" style={{ fontSize: 15 }} onClick={clearFinished}>{t("ui.taskProgress.clearFinished")}</button>}
          </div>
          {order.map((id) => <TaskProgress key={id} task={tasks[id]} />)}
        </div>
      )}
    </div>
  );
}
