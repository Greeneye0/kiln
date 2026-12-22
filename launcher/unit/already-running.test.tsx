// (0.2.0-dev.32.7) "Kiln Launcher is already running" (src/shell/AlreadyRunning.tsx): the start's screen while another
// Kiln Launcher holds the data folder, never the beta copy's dialog (the owner, 12-01: an older launcher ran hidden and the
// new one showed "The copy from before the beta could not be completed" with Quit only).
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { LauncherHolder } from "../src/api/commands";
import { t } from "../src/i18n";
import { AlreadyRunningBody, AlreadyRunningFooter, HOLD_GONE_MS, peerChoices, peerErrorKey, peerTitle, steadyHolders, type AlreadyRunningActions, type PeerStep } from "../src/shell/AlreadyRunning";
import { deckStart } from "../src/deck/gatePad";
import { readerSwitch } from "../src/deck/input";
import type { GamepadStatus } from "../src/api/commands";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";
import { readdirSync, readFileSync } from "node:fs";

const noop = () => {};
const on: AlreadyRunningActions = { quit: noop, show: noop, close: noop, end: noop, back: noop, retry: noop };
const newer: LauncherHolder = { pid: 4242, version: "0.2.0-dev.32.7", answers: true, canEnd: true };
const older: LauncherHolder = { pid: 4242, version: null, answers: false, canEnd: true };
const olderWindows: LauncherHolder = { pid: 4242, version: null, answers: false, canEnd: false };

const screen = (holders: LauncherHolder[] | undefined, step: PeerStep = "ask", error: string | null = null) =>
  renderToStaticMarkup(<><AlreadyRunningBody holders={holders} step={step} error={error} /><AlreadyRunningFooter holders={holders} step={step} on={on} failed={!!error} /></>);
const buttons = (html: string) => [...html.matchAll(/<button[^>]*>(?:<[^>]+>)*([^<]+)</g)].map((m) => m[1]);

test("the title names the other launcher's version when it says it", () => {
  expect(peerTitle(t, [newer])).toBe("Kiln Launcher 0.2.0-dev.32.7 is already running");
  expect(peerTitle(t, [older])).toBe("Kiln Launcher is already running");
  expect(peerTitle(t, [])).toBe("Kiln Launcher is already running");
  expect(peerTitle(t, [newer, { ...newer, pid: 5 }])).toBe("Kiln Launcher is already running");
});

test("what is offered for each kind of holder", () => {
  expect(peerChoices([newer])).toMatchObject({ show: true, close: true, unknown: false });
  expect(peerChoices([older])).toMatchObject({ show: false, close: true, unknown: false });
  expect(peerChoices([])).toMatchObject({ show: false, close: false, unknown: true });
  expect(peerChoices(undefined)).toMatchObject({ unknown: true });
});

test("a launcher that answers: Quit, Show it, Close it and continue; no beta words anywhere", () => {
  const html = screen([newer]);
  expect(buttons(html)).toEqual(["Quit", "Show it", "Close it and continue"]);
  expect(html).toContain("Another Kiln Launcher is using your settings, profiles and mods, so this one waits.");
  expect(html).toContain("hidden or minimised");
  expect(html.toLowerCase()).not.toContain("beta");
});

test("an older launcher cannot be shown, only closed", () => {
  const html = screen([older]);
  expect(buttons(html)).toEqual(["Quit", "Close it and continue"]);
  expect(html).toContain("It is an older launcher, so it cannot be brought forward from here.");
});

test("one that does not answer is ended only after its own confirmation", () => {
  const html = screen([older], "confirmEnd");
  expect(buttons(html)).toEqual(["Back", "End it and continue"]);
  expect(html).toContain("The other launcher does not answer.");
  expect(html).toContain("your saved settings, profiles and mods stay as they are");
});

test("where the system cannot confirm it, the player closes it: Try again, never End it", () => {
  const html = screen([olderWindows], "cannotEnd");
  expect(buttons(html)).toEqual(["Quit", "Try again"]);
  expect(html).not.toContain("End it");
  expect(html).toContain("Close it yourself");
});

test("a holder the system does not name: close it yourself, Try again", () => {
  const html = screen([]);
  expect(buttons(html)).toEqual(["Quit", "Try again"]);
  expect(html).toContain("Kiln cannot tell which program it is.");
});

test("while it closes, and when it stays open", () => {
  expect(screen([newer], "closing")).toContain("Asking the other launcher to close");
  expect(screen([newer], "closing")).toMatch(/<button[^>]*disabled=""[^>]*>Show it/);
  const still = screen([newer], "stillRunning");
  expect(still).toContain("It may be asking you something in its window");
  expect(buttons(still)).toEqual(["Quit", "Show it", "Try again", "Close it and continue"]);
  const notShown = screen([newer], "notShown");
  expect(buttons(notShown)).toEqual(["Quit", "Close it and continue"]);
  expect(screen([newer], "ask", "That launcher no longer holds the data folder.")).toContain('role="alert"');
});

test("after a failed request the step offers the Try again its line asks for, and focuses it", () => {
  const focused = (html: string) => [...html.matchAll(/<button[^>]*data-autofocus[^>]*>(?:<[^>]+>)*([^<]+)</g)].map((m) => m[1]);
  for (const k of ["errUnreachable", "errEndFailed", "errGone"]) {
    const html = screen([newer], "ask", t(`shell.alreadyRunning.${k}`));
    expect(buttons(html)).toEqual(["Quit", "Show it", "Try again", "Close it and continue"]);
    expect(focused(html)).toEqual(["Try again"]);
  }
  expect(buttons(screen([older], "ask", t("shell.alreadyRunning.errEndFailed")))).toEqual(["Quit", "Try again", "Close it and continue"]);
  // no error: no Try again on the first step (the quiet retries run)
  expect(buttons(screen([newer]))).not.toContain("Try again");
});

test("no process ids or file names on the screen", () => {
  for (const step of ["ask", "closing", "ending", "confirmEnd", "cannotEnd", "stillRunning", "notShown"] as PeerStep[])
    for (const h of [[newer], [older], [olderWindows], []]) {
      const html = screen(h, step);
      expect(html).not.toContain("4242");
      expect(html).not.toContain(".lock");
    }
});

// (0.2.0-dev.32.7 review) the backend's messages name a pid or a path ("Process 4242 is not a Kiln Launcher…", "/run/user/…:
// not a private folder of this user"): the screen shows its own words by error code, never the message
const err = (code: string, message = "Process 4242 at /run/user/1000/kiln-launcher/0123: refused") => ({ code, message });

test("every backend error is the screen's own words, chosen by its code", () => {
  expect(peerErrorKey("show", err("not_found"))).toBe("shell.alreadyRunning.errGone");
  expect(peerErrorKey("close", err("conflict"))).toBe("shell.alreadyRunning.errNotWaiting");
  expect(peerErrorKey("show", err("refused"))).toBe("shell.alreadyRunning.errUnreachable");
  expect(peerErrorKey("close", err("io"))).toBe("shell.alreadyRunning.errUnreachable");
  expect(peerErrorKey("end", err("refused"))).toBe("cannotEnd");
  expect(peerErrorKey("end", err("unsupported"))).toBe("cannotEnd");
  expect(peerErrorKey("end", err("io"))).toBe("shell.alreadyRunning.errEndFailed");
  expect(peerErrorKey("retry", err("busy"))).toBe("shell.alreadyRunning.errStillHeld");
  expect(peerErrorKey("retry", err("data_folder"))).toBe("shell.alreadyRunning.errFailed");
  expect(peerErrorKey("retry", new Error("boom"))).toBe("shell.alreadyRunning.errFailed");
  const keys = new Set(["not_found", "conflict", "refused", "unsupported", "io", "busy", "internal", "invalid_argument", "data_folder"]
    .flatMap((code) => (["show", "close", "end", "retry"] as const).map((a) => peerErrorKey(a, err(code)))));
  const table = flatten(en as never);
  for (const k of keys) if (k !== "cannotEnd") {
    expect(table[k]).toBeTruthy();
    const html = screen([newer], "ask", t(k));
    expect(html).not.toContain("4242");
    expect(html).not.toContain("/run/");
  }
});

test("the error lines are in every locale", () => {
  const dir = import.meta.dir + "/../src/i18n/";
  for (const f of readdirSync(dir).filter((f) => f.endsWith(".json"))) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8")));
    for (const k of ["errGone", "errNotWaiting", "errUnreachable", "errEndFailed", "errStillHeld", "errFailed"])
      expect(table[`shell.alreadyRunning.${k}`], `${f} ${k}`).toBeTruthy();
  }
});

test("each step focuses a choice that changes nothing for the other launcher, never Close it or End it", () => {
  const focused = (html: string) => [...html.matchAll(/<button[^>]*data-autofocus[^>]*>(?:<[^>]+>)*([^<]+)</g)].map((m) => m[1]);
  expect(focused(screen([newer]))).toEqual(["Show it"]);
  expect(focused(screen([older]))).toEqual(["Quit"]);
  expect(focused(screen([older], "confirmEnd"))).toEqual(["Back"]);
  expect(focused(screen([olderWindows], "cannotEnd"))).toEqual(["Try again"]);
  expect(focused(screen([]))).toEqual(["Try again"]);
  expect(focused(screen([newer], "stillRunning"))).toEqual(["Try again"]);
  expect(focused(screen([newer], "notShown"))).toEqual(["Quit"]);
  // while a request runs, none (Quit is the only button left: a stray Enter does not quit half way)
  expect(focused(screen([newer], "closing"))).toEqual([]);
  expect(focused(screen([older], "ending"))).toEqual([]);
  for (const step of ["ask", "closing", "ending", "confirmEnd", "cannotEnd", "stillRunning", "notShown"] as PeerStep[])
    for (const h of [[newer], [older], [olderWindows], []])
      for (const b of focused(screen(h, step))) expect(["Close it and continue", "End it and continue"]).not.toContain(b);
});

test("a launcher that is closing is not shown as an unknown program for a moment", () => {
  const start = { shown: [newer], since: null };
  // Windows / macOS: its presence went at its exit, its lock not yet
  const a = steadyHolders(start, [], 1000);
  expect(a.shown).toEqual([newer]);
  expect(steadyHolders(a, [], 1000 + HOLD_GONE_MS - 1).shown).toEqual([newer]);
  // still unnamed after one more retry: a real unknown holder, shown as it is
  expect(steadyHolders(a, [], 1000 + HOLD_GONE_MS).shown).toEqual([]);
  // back with a presence: shown at once, the wait forgotten
  expect(steadyHolders(a, [newer], 2000)).toEqual({ shown: [newer], since: null });
  // Linux: the same pid without its presence is not "an older launcher" for that moment either
  const linux = steadyHolders(start, [{ ...newer, version: null, answers: false }], 1000);
  expect(linux.shown).toEqual([newer]);
  // an unknown holder from the start, and an older launcher from the start, show at once
  expect(steadyHolders({ shown: [], since: null }, [], 0).shown).toEqual([]);
  expect(steadyHolders({ shown: undefined, since: null }, [older], 0).shown).toEqual([older]);
  // another launcher in its place is no loss: shown at once
  expect(steadyHolders(start, [{ ...older, pid: 77 }], 0).shown).toEqual([{ ...older, pid: 77 }]);
});

test("the controller's native reader runs on the start's screens only for a Deck start", () => {
  expect(deckStart({ deck: { forced: "deck", detected: false } } as never)).toBe(true);
  expect(deckStart({ deck: { forced: null, detected: true } } as never)).toBe(true);
  expect(deckStart({ deck: { forced: "desktop", detected: true } } as never)).toBe(false);
  expect(deckStart({ deck: { forced: null, detected: false } } as never)).toBe(false);
  expect(deckStart(null)).toBe(false);
});

test("the native reader's hand-over from the start's screens to the Deck UI never leaves it off", async () => {
  let running = false, inFlight = 0, most = 0;
  const sent: boolean[] = [];
  // a call answers after a while; the stop takes longer than the start (it joins the reader thread)
  const send = (on: boolean) => {
    most = Math.max(most, ++inFlight);
    return new Promise<GamepadStatus>((r) => setTimeout(() => {
      inFlight--; sent.push(on); running = on;
      r({ native: true, running, devices: [], denied: 0 });
    }, on ? 2 : 15));
  };
  const reader = readerSwitch(send);
  expect(await reader.on()).not.toBeNull();
  expect(running).toBe(true);
  // the start's screen goes, its stop is under way; the Deck UI's start comes while it runs
  const stop = reader.off();
  await Promise.resolve();
  await Promise.resolve();
  const deck = reader.on();
  await Promise.all([stop, deck]);
  expect(running).toBe(true);
  // both in one go (one render): the stop is not sent at all
  sent.length = 0;
  reader.off();
  await reader.on();
  expect(sent).toEqual([true]);
  expect(running).toBe(true);
  // the last user goes: off
  expect(await reader.off()).not.toBeNull();
  expect(running).toBe(false);
  // React's development mode mounts the Deck UI twice: on, off, on
  reader.on(); reader.off();
  await reader.on();
  expect(running).toBe(true);
  await reader.off();
  expect(running).toBe(false);
  // a start whose user left before it ran is not sent
  sent.length = 0;
  const late = reader.on();
  await reader.off();
  expect(await late).toBeNull();
  expect(running).toBe(false);
  expect(sent).toEqual([false]);
  // never two calls at once
  expect(most).toBe(1);
});
