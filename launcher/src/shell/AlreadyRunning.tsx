// (0.2.0-dev.32.7) "Kiln Launcher is already running": the start waits because another Kiln Launcher runs with the data
// folder (snapshot_status phase "elsewhere"; src-tauri/src/snapshot/startup.rs, src-tauri/src/peers.rs). A start of the
// version that runs, or one for a link or a file, brings the other launcher forward and ends without a window
// (src-tauri/src/instance.rs); it comes here only when that one did not answer (status.noAnswer). Up to
// 0.2.0-dev.32.6 this was the beta copy's dialog with Quit only (the owner, 12-01: an older launcher still ran, hidden).
// Three ways on: Show it (the other window comes forward and this launcher quits), Close it and continue (the other one
// is asked to close; one that does not answer may be ended after a confirmation, only where the system confirms it is a
// Kiln Launcher that holds the folder), Quit.
// - its own words, by step and by error code, never the backend's message (it may name a process or a file: that goes
//   to launcher.log, src-tauri/src/commands/snapshot.rs);
// - focus on each step's first focus, at every step change: a choice that changes nothing for the other launcher
//   (firstFocus), never Close it or End it;
// - a launcher that is closing is not "a program Kiln cannot tell" for a moment (steadyHolders);
// - the controller, as in the Deck UI (deck/gatePad.ts).
import { useEffect, useRef, useState } from "react";
import * as api from "../api/commands";
import { useGatePad } from "../deck/gatePad";
import { Button, Modal } from "../ui";
import { useT, type TFunction } from "../i18n";

/** How often the screen tries the start again by itself. */
export const AUTO_RETRY_MS = 3000;

/** Where the screen is: asking, waiting for the other launcher, or after its answer. */
export type PeerStep = "ask" | "closing" | "ending" | "confirmEnd" | "cannotEnd" | "stillRunning" | "notShown";

/** (0.2.0-dev.32.9) The other launcher runs in the tray with its window hidden ("Keep running in the tray when closed"):
 *  starting Kiln again is the player asking for that window, so Show it goes by itself, once, while nothing else is
 *  asked of it. If it does not come forward, the screen stays as it is.
 *  (review) Only the same version (`own`: this launcher's): a start of another version (a newer download, an update's
 *  restart) is the player wanting that one, so the screen asks as before (Show it focused, Close it and continue). */
export function showsByItself(holders: api.LauncherHolder[] | undefined, step: PeerStep, tried: boolean, own: string | null | undefined): boolean {
  const target = holders?.[0];
  return !tried && step === "ask" && !!target?.answers && !!target.tray && !!own && target.version === own;
}

/** The launcher the buttons act on (the first that holds the folder) and what may be offered for it. */
export function peerChoices(holders: api.LauncherHolder[] | undefined) {
  const target = holders?.[0];
  return { target, show: !!target?.answers, close: !!target, unknown: !target };
}

/** What the player asked for when a request failed. */
export type PeerAction = "show" | "close" | "end" | "retry";

/** The screen's words for a failed request, by its error code (the message itself goes to launcher.log only).
 *  "cannotEnd": not an error line but the step that says to close it by hand (the system refused to end it). */
export function peerErrorKey(action: PeerAction, e: unknown): string {
  const code = api.toKilnError(e).code;
  if (code === "not_found") return "shell.alreadyRunning.errGone";
  if (code === "conflict") return "shell.alreadyRunning.errNotWaiting";
  switch (action) {
    case "retry": return code === "busy" ? "shell.alreadyRunning.errStillHeld" : "shell.alreadyRunning.errFailed";
    case "end": return code === "refused" || code === "unsupported" ? "cannotEnd" : "shell.alreadyRunning.errEndFailed";
    default: return "shell.alreadyRunning.errUnreachable";
  }
}

/** How long a launcher that seems to have gone keeps its place on the screen: a little more than one retry. A launcher
 *  drops its presence at its exit, a moment before the system lets its lock go: Windows and macOS then name no holder
 *  ("Kiln cannot tell which program it is"), Linux an older launcher, for that moment. A holder still unnamed after the
 *  next retry is shown as it is. */
export const HOLD_GONE_MS = AUTO_RETRY_MS + 1500;

/** The holders the screen shows, and since when the backend names fewer of them than it shows. */
export interface SteadyHolders { shown: api.LauncherHolder[] | undefined; since: number | null }

/** The next holders to show for the backend's `next` at `now`: the same, unless they say less about a launcher the
 *  screen named (none any more, or the same one without its presence), for up to {@link HOLD_GONE_MS}. */
export function steadyHolders(prev: SteadyHolders, next: api.LauncherHolder[] | undefined, now: number): SteadyHolders {
  const [was, is] = [prev.shown?.[0], next?.[0]];
  const less = !!was && (!is || (is.pid === was.pid && was.answers && !is.answers));
  if (!less) return prev.shown === next && prev.since === null ? prev : { shown: next, since: null };
  const since = prev.since ?? now;
  return now - since >= HOLD_GONE_MS ? { shown: next, since: null } : { shown: prev.shown, since };
}

export function peerTitle(t: TFunction, holders: api.LauncherHolder[] | undefined): string {
  const version = holders?.length === 1 ? holders[0].version : null;
  return version ? t("shell.alreadyRunning.titleVersion", { version }) : t("shell.alreadyRunning.title");
}

export function AlreadyRunningBody({ holders, step, error }: { holders?: api.LauncherHolder[]; step: PeerStep; error?: string | null }) {
  const t = useT();
  const { target, unknown } = peerChoices(holders);
  const line = (() => {
    switch (step) {
      case "closing": return t("shell.alreadyRunning.closing");
      case "ending": return t("shell.alreadyRunning.ending");
      case "confirmEnd": return t("shell.alreadyRunning.endText");
      case "cannotEnd": return t("shell.alreadyRunning.cannotEnd");
      case "stillRunning": return t("shell.alreadyRunning.stillRunning");
      case "notShown": return t("shell.alreadyRunning.notShown");
      default: return unknown ? t("shell.alreadyRunning.unknown") : target && !target.answers ? t("shell.alreadyRunning.older") : null;
    }
  })();
  return <div data-testid="already-running">
    <p>{t("shell.alreadyRunning.text")}</p>
    {(step === "confirmEnd" || step === "cannotEnd") && <p>{t("shell.alreadyRunning.noAnswer")}</p>}
    {line && <p>{line}</p>}
    {error && <p role="alert">{error}</p>}
  </div>;
}

export interface AlreadyRunningActions {
  quit: () => void; show: () => void; close: () => void; end: () => void; back: () => void; retry: () => void;
}

/** Whether a step offers Try again: one that asks the player to close the other launcher by hand, and the first step
 *  after a failed request (`failed`: its error lines end in "then choose Try again"). */
export function offersRetry(holders: api.LauncherHolder[] | undefined, step: PeerStep, failed = false): boolean {
  return peerChoices(holders).unknown || step === "cannotEnd" || step === "stillRunning" || (step === "ask" && failed);
}

/** The button each step focuses first: one that changes nothing for the other launcher, so a stray Enter or A never asks
 *  it to close or ends it. Back on the confirmation to end it; Try again where the step offers it; else Show it; else
 *  Quit. None while a request runs (Quit is the only button then: focus stays where it is). */
export function firstFocus(holders: api.LauncherHolder[] | undefined, step: PeerStep, failed = false): "back" | "retry" | "show" | "quit" | null {
  if (step === "confirmEnd") return "back";
  if (step === "closing" || step === "ending") return null;
  if (offersRetry(holders, step, failed)) return "retry";
  return peerChoices(holders).show && step === "ask" ? "show" : "quit";
}

export function AlreadyRunningFooter({ holders, step, on, failed = false }: { holders?: api.LauncherHolder[]; step: PeerStep; on: AlreadyRunningActions; failed?: boolean }) {
  const t = useT();
  const { show, close, unknown } = peerChoices(holders);
  const busy = step === "closing" || step === "ending";
  // data-autofocus marks the step's first focus (firstFocus): there when the dialog opens and at every step change. The
  // primary look stays on the way on (Close it and continue, End it and continue), the focus does not.
  const first = firstFocus(holders, step, failed);
  const quit = <Button onClick={on.quit} data-autofocus={first === "quit" || undefined}>{t("shell.alreadyRunning.quit")}</Button>;
  if (step === "confirmEnd") return <>
    <Button onClick={on.back} data-autofocus={first === "back" || undefined}>{t("shell.alreadyRunning.back")}</Button>
    <Button variant="danger" onClick={on.end}>{t("shell.alreadyRunning.endIt")}</Button>
  </>;
  if (unknown || step === "cannotEnd") return <>
    {quit}
    <Button variant="primary" onClick={on.retry} data-autofocus={first === "retry" || undefined}>{t("shell.alreadyRunning.tryAgain")}</Button>
  </>;
  return <>
    {quit}
    {show && step !== "notShown" && <Button onClick={on.show} disabled={busy} data-autofocus={first === "show" || undefined}>{t("shell.alreadyRunning.show")}</Button>}
    {offersRetry(holders, step, failed) && <Button onClick={on.retry} data-autofocus={first === "retry" || undefined}>{t("shell.alreadyRunning.tryAgain")}</Button>}
    {close && <Button variant="primary" onClick={on.close} loading={busy}>{t("shell.alreadyRunning.close")}</Button>}
  </>;
}

/** Focus on the step's first focus (firstFocus; an open dialog focuses it only once, when it opens). A busy step has
 *  none: focus stays where it is until the answer. */
export function focusPrimary() {
  const dialogs = document.querySelectorAll<HTMLElement>('[role="dialog"]');
  dialogs[dialogs.length - 1]?.querySelector<HTMLElement>("[data-autofocus]:not([disabled])")?.focus();
}

/** The screen itself (SnapshotGate shows it for phase "elsewhere"). `refresh`: read the gate's status again. */
export function AlreadyRunning({ status, refresh }: { status: api.SnapshotStartup; refresh: () => void }) {
  const t = useT();
  const [step, setStep] = useState<PeerStep>(status.noAnswer ? "notShown" : "ask");
  // a key of the screen's own words (peerErrorKey), translated when shown
  const [error, setError] = useState<string | null>(null);
  const [steady, setSteady] = useState<SteadyHolders>({ shown: status.holders, since: null });
  useEffect(() => { setSteady((s) => steadyHolders(s, status.holders, Date.now())); }, [status]);
  const holders = steady.shown;
  const { target, show, close, unknown } = peerChoices(holders);
  // the other launcher may close by itself (its window's own close, the old one after an update's restart): the start
  // goes on without a click. Quietly, every few seconds, while nothing else is asked of it.
  const quiet = useRef(step);
  quiet.current = step;
  useEffect(() => {
    const timer = setInterval(() => {
      if (quiet.current === "ask" || quiet.current === "stillRunning" || quiet.current === "cannotEnd" || quiet.current === "notShown")
        api.launcherPeerRetry().then(refresh, () => {});
    }, AUTO_RETRY_MS);
    return () => clearInterval(timer);
  }, [refresh]);
  // focus follows the step (and the buttons a change of holder brings)
  const buttons = `${step}|${show}|${close}|${unknown}|${!!error}`;
  useEffect(() => { focusPrimary(); }, [buttons]);
  const fail = (action: PeerAction) => (e: unknown) => {
    const key = peerErrorKey(action, e);
    if (key === "cannotEnd") { setError(null); setStep("cannotEnd"); } else { setError(key); setStep("ask"); }
    refresh();
  };
  // `closed`: right after Close it or End it came to "closed". The step leaves "closing"/"ending" whatever the answer
  // (left there, the screen had only Quit and its quiet retries stopped), and "still in use" is no error then: a launcher
  // lets its lock go a moment after its presence (Windows, macOS), and the next quiet retry goes on.
  const goOn = async (closed = false) => {
    try { await api.launcherPeerRetry(); setError(null); setStep("ask"); }
    catch (e) {
      const key = peerErrorKey("retry", e);
      if (!closed) setError(key);
      else { setError(key === "shell.alreadyRunning.errStillHeld" ? null : key); setStep("ask"); }
    }
    refresh();
  };
  const after = async (r: api.LauncherPeerClosed) => {
    if (r === "closed") return goOn(true);
    if (r === "noAnswer") return setStep(target?.canEnd ? "confirmEnd" : "cannotEnd");
    setStep("stillRunning");
  };
  const on: AlreadyRunningActions = {
    quit: () => void api.deckQuit(),
    show: async () => {
      if (!target) return;
      setError(null);
      try { if (await api.launcherPeerShow(target.pid)) void api.deckQuit(); else setStep("notShown"); } catch (e) { fail("show")(e); }
    },
    close: async () => {
      if (!target) return;
      setError(null);
      setStep("closing");
      try { await after(await api.launcherPeerClose(target.pid, false)); } catch (e) { fail("close")(e); }
    },
    end: async () => {
      if (!target) return;
      setStep("ending");
      try { await after(await api.launcherPeerClose(target.pid, true)); } catch (e) { fail("end")(e); }
    },
    back: () => setStep("ask"),
    retry: () => void goOn(),
  };
  // a launcher of this version in the tray comes forward by itself (showsByItself), once
  const [own, setOwn] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    api.appInfo().then((i) => { if (live) setOwn(i.version); }, () => {});
    return () => { live = false; };
  }, []);
  const shown = useRef(false);
  const auto = showsByItself(holders, step, shown.current, own);
  useEffect(() => {
    if (!auto) return;
    shown.current = true;
    void on.show();
    // on.show is made anew at each render; `auto` turns true once
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [auto]);
  // the controller: B is Back on the confirmation, nothing elsewhere (the screen cannot be dismissed)
  useGatePad(step === "confirmEnd" ? on.back : undefined);
  return <Modal open locked onClose={() => {}} title={peerTitle(t, holders)}
    footer={<AlreadyRunningFooter holders={holders} step={step} on={on} failed={!!error} />}>
    <AlreadyRunningBody holders={holders} step={step} error={error ? t(error) : null} />
  </Modal>;
}
