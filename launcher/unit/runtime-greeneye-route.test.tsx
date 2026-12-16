// #316 RuntimePage narrow confirmed GreenEye activation/repair route:
//   When Greeneye was deliberately deselected, Runtime greys out "Installed" on the bundle table and previously
//   offered no way to turn GreenEye support back on. Runtime now exposes the same narrow confirmed GreenEye
//   activation/repair route when applicable, covering deselected, missing/modified, disabled/running/steamUpdating/busy,
//   blocked, missing-parts (both other parts missing and greeneye missing), no-bundle/unverified, and healthy cases,
//   while preserving user choices on cancel and confirm.
import { afterEach, expect, spyOn, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import * as virtual from "@tanstack/react-virtual";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import type { GameInstall, InstallReceipt, InstallResult, InstallState, RuntimeBundle } from "../src/api/commands";
import * as api from "../src/api/commands";
import { qk, useRuntimeChanges } from "../src/api/hooks";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import de from "../src/i18n/de.json";
import RuntimePage from "../src/pages/RuntimePage";
import { applyRuntimeGreeneye, runtimeGreeneyeAction } from "../src/shell/greeneye";
import { GREENEYE_DLL, GREENEYE_PART, installedParts, partRows } from "../src/shell/parts";
import * as ui from "../src/ui";

const game = { id: "ge-rt-game", kind: "client", platform: "windows", path: "/fixture/game", exe: "enshrouded.exe" } as GameInstall;
const bundle: RuntimeBundle = {
  version: "0.2.0-dev+20261215.abcdef1",
  kiln: "0.2.0-dev",
  file: "/fixture/bundle.zip",
  sha256: "abc123",
  created: null,
  sides: ["client"],
  components: ["core", "emf", "greeneye"],
  parts: [
    { name: "core", sides: ["client"], default: true },
    { name: "emf", sides: ["client"], default: true, requires: ["core"] },
    { name: "greeneye", sides: ["client"], default: true, requires: ["core"] },
  ],
};

function makeReceipt(components: string[], deselected: string[] = []): InstallReceipt {
  return {
    format: 1,
    installId: game.id,
    installed: "2026-12-15T12:00:00Z",
    side: "client",
    runtime: { version: bundle.version, components, deselected },
    files: [],
    replaced: [],
  };
}

const clients: QueryClient[] = [];
let tableSpy: ReturnType<typeof spyOn> | undefined;

afterEach(() => {
  tableSpy?.mockRestore();
  tableSpy = undefined;
  resetLocalesForTests();
  setLanguage("en");
  clients.splice(0).forEach((c) => c.clear());
  useRuntimeChanges.setState({ last: {} });
});

function renderRuntime(
  over: Partial<InstallState> = {},
  opts: { running?: boolean; steamUpdating?: boolean; available?: boolean; bundles?: RuntimeBundle[] } = {},
) {
  tableSpy?.mockRestore();
  tableSpy = spyOn(virtual, "useVirtualizer").mockReturnValue({ getTotalSize: () => 50, getVirtualItems: () => [{ index: 0, start: 0 }] } as never);
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  const runtime: InstallState = {
    installed: true,
    receipt: makeReceipt(["core", "emf"], ["greeneye"]),
    proxy: null,
    modified: [],
    missingFiles: [],
    upgradeAvailable: null,
    greeneye: "off",
    greeneyeCanApply: true,
    ...over,
  };
  qc.setQueryData(qk.games, [game]);
  qc.setQueryData(qk.settings, { defaultGameId: game.id });
  qc.setQueryData(qk.gameStatus(game.id), { running: !!opts.running, steamUpdating: !!opts.steamUpdating, runtime });
  qc.setQueryData(qk.launchState(game.id), { boot: null, stale: true });
  qc.setQueryData(qk.runtimeStatus(game.id), runtime);
  qc.setQueryData(qk.runtimeList, opts.bundles ?? (opts.available === false ? [] : [bundle]));
  return renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/runtime"]}>
        <RuntimePage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

test("RuntimePage exposes narrow Install GreenEye support when Greeneye was deliberately deselected, even while bundle Installed stays disabled", () => {
  const html = renderRuntime({
    receipt: makeReceipt(["core", "emf"], ["greeneye"]),
    greeneye: "off",
    greeneyeCanApply: true,
  });
  expect(html).toMatch(/<button[^>]*disabled=""[^>]*>Installed<\/button>/);
  expect(html).toContain('data-testid="runtime-greeneye-action"');
  expect(html).toMatch(/data-testid="runtime-greeneye-action"[^>]*>Install GreenEye support<\/button>/);
  const btn = /<button[^>]*data-testid="runtime-greeneye-action"[^>]*>/.exec(html)?.[0] ?? "";
  expect(btn).not.toContain("disabled");
});

test("RuntimePage exposes narrow Repair GreenEye support when kiln-greeneye.dll is missing or modified and narrow-eligible", () => {
  for (const issue of ["missing", "modified"] as const) {
    const html = renderRuntime({
      receipt: makeReceipt(["core", "emf", "greeneye"]),
      greeneye: issue,
      greeneyeCanApply: true,
      modified: [GREENEYE_DLL],
      missingFiles: issue === "missing" ? [GREENEYE_DLL] : [],
    });
    expect(html).toMatch(/data-testid="runtime-greeneye-action"[^>]*>Repair GreenEye support<\/button>/);
  }
});

test("RuntimePage disables narrow GreenEye action while running, steamUpdating, or another runtime change is busy", () => {
  for (const hold of [{ running: true }, { steamUpdating: true }]) {
    const html = renderRuntime({}, hold);
    const btn = /<button[^>]*data-testid="runtime-greeneye-action"[^>]*>/.exec(html)?.[0] ?? "";
    expect(btn).toContain("disabled");
  }
  const initial = useRuntimeChanges.getInitialState();
  const prev = initial.last;
  initial.last = { [game.id]: { what: "Install", version: bundle.version, taskId: null, state: "running", error: null, at: 0 } };
  try {
    const html = renderRuntime();
    const btn = /<button[^>]*data-testid="runtime-greeneye-action"[^>]*>/.exec(html)?.[0] ?? "";
    expect(btn).toContain("disabled");
  } finally {
    initial.last = prev;
  }
});

test("RuntimePage hides narrow GreenEye action when healthy, blocked, unverified, ShroudForge, missing bundle, other file modified, or not narrow-eligible", () => {
  // Healthy
  const healthy = renderRuntime({
    receipt: makeReceipt(["core", "emf", "greeneye"]),
    greeneye: undefined,
    greeneyeCanApply: false,
  });
  expect(healthy).not.toContain('data-testid="runtime-greeneye-action"');

  // Blocked
  const blocked = renderRuntime({
    repairBlocked: "Another file already occupies dinput8.dll",
    greeneye: "off",
    greeneyeCanApply: true,
  });
  expect(blocked).not.toContain('data-testid="runtime-greeneye-action"');

  // Unverified / cannot apply
  const unverified = renderRuntime({ greeneye: "unverified", greeneyeCanApply: false });
  expect(unverified).not.toContain('data-testid="runtime-greeneye-action"');
  const cannotApply = renderRuntime({ greeneye: "off", greeneyeCanApply: false });
  expect(cannotApply).not.toContain('data-testid="runtime-greeneye-action"');

  // Another file modified alongside kiln-greeneye.dll: never offer narrow route
  const otherModified = renderRuntime({
    receipt: makeReceipt(["core", "emf", "greeneye"]),
    greeneye: "missing",
    greeneyeCanApply: true,
    modified: [GREENEYE_DLL, "kiln/kiln-core.dll"],
    missingFiles: [GREENEYE_DLL],
  });
  expect(otherModified).not.toContain('data-testid="runtime-greeneye-action"');

  // ShroudForge occupying proxy
  const sf = renderRuntime({ proxy: { kind: "shroudforge", version: null } as never, greeneye: "off", greeneyeCanApply: true });
  expect(sf).not.toContain('data-testid="runtime-greeneye-action"');

  // Bundle unavailable
  const noBundle = renderRuntime({ greeneye: "off", greeneyeCanApply: true }, { available: false });
  expect(noBundle).not.toContain('data-testid="runtime-greeneye-action"');
});

test("RuntimePage missing-parts cases: healthy greeneye with missing emf, deselected greeneye with missing emf, and missing greeneye part", () => {
  // Healthy greeneye + missing emf: only Reinstall, no GreenEye button.
  const healthyGeMissingEmf = renderRuntime({
    receipt: makeReceipt(["core", "greeneye"]),
    missingParts: ["emf"],
    greeneye: undefined,
    greeneyeCanApply: false,
  });
  expect(healthyGeMissingEmf).toContain(">Reinstall</button>");
  expect(healthyGeMissingEmf).not.toContain('data-testid="runtime-greeneye-action"');

  // Deselected greeneye + missing emf: Reinstall stays for emf AND narrow GreenEye install stays available for greeneye.
  const offGeMissingEmf = renderRuntime({
    receipt: makeReceipt(["core"], ["greeneye"]),
    missingParts: ["emf"],
    greeneye: "off",
    greeneyeCanApply: true,
  });
  expect(offGeMissingEmf).toContain(">Reinstall</button>");
  expect(offGeMissingEmf).toContain('data-testid="runtime-greeneye-action"');
  expect(offGeMissingEmf).toContain("Install GreenEye support");

  // Missing greeneye part (not in components and not deselected): shows Missing pill + Install GreenEye support alongside Reinstall.
  const missingGe = renderRuntime({
    receipt: makeReceipt(["core", "emf"], []),
    missingParts: [GREENEYE_PART],
    greeneye: "off",
    greeneyeCanApply: true,
  });
  expect(missingGe).toContain('aria-label="greeneye: Missing"');
  expect(missingGe).toContain(">Reinstall</button>");
  expect(missingGe).toMatch(/data-testid="runtime-greeneye-action"[^>]*>Install GreenEye support<\/button>/);
});

test("partRows keeps deselected parts without bundle, and older bundle without separate greeneye part still renders narrow repair row", () => {
  expect(partRows(null, "client", makeReceipt(["core"], [GREENEYE_PART]))).toEqual([
    { name: "core", state: "installed", part: null },
    { name: GREENEYE_PART, state: "off", part: null },
  ]);
  const legacyBundle: RuntimeBundle = {
    ...bundle,
    components: ["core", "emf"],
    parts: bundle.parts.filter((p) => p.name !== GREENEYE_PART),
  };
  const html = renderRuntime(
    {
      receipt: makeReceipt(["core", "emf"]),
      greeneye: "missing",
      greeneyeCanApply: true,
      modified: [GREENEYE_DLL],
      missingFiles: [GREENEYE_DLL],
    },
    { bundles: [legacyBundle] },
  );
  expect(html).toMatch(/data-testid="runtime-greeneye-action"[^>]*>Repair GreenEye support<\/button>/);
});

test("applyRuntimeGreeneye uses narrow { greeneye } route and preserves unrelated missingParts/upgradeAvailable in cache", async () => {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  const before: InstallState = {
    installed: true,
    receipt: makeReceipt(["core"], ["greeneye", "eml"]),
    proxy: null,
    modified: [],
    missingFiles: [],
    missingParts: ["emf", GREENEYE_PART],
    upgradeAvailable: "0.2.0-dev+20261216.next",
    greeneye: "off",
    greeneyeCanApply: true,
  };
  qc.setQueryData(qk.runtimeStatus(game.id), before);
  qc.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: before });

  const afterReceipt: InstallResult = {
    ...makeReceipt(["core", GREENEYE_PART], ["eml"]),
    changedBackedUp: [],
    backup: null,
    resumedProfile: null,
    activation: null,
  };
  const installSpy = spyOn(api, "runtimeInstall").mockResolvedValue("task-ge-1");
  const taskSpy = spyOn(ui, "runTask").mockImplementation(async (start) => {
    await start();
    return afterReceipt as never;
  });
  const notifySpy = spyOn(ui.toast, "info").mockImplementation(() => "");
  try {
    const act = runtimeGreeneyeAction(before, { hasBundle: true })!;
    expect(act.issue).toBe("off");
    const ok = await applyRuntimeGreeneye(qc, game, act);
    expect(ok).toBe(true);
    expect(installSpy).toHaveBeenCalledTimes(1);
    expect(installSpy).toHaveBeenCalledWith(game.id, bundle.version, { greeneye: "off" });
    const cached = qc.getQueryData<InstallState>(qk.runtimeStatus(game.id))!;
    expect(cached.greeneye).toBeUndefined();
    expect(cached.missingParts).toEqual(["emf"]);
    expect(cached.upgradeAvailable).toBe("0.2.0-dev+20261216.next");
    expect(cached.receipt?.runtime.deselected).toEqual(["eml"]);
  } finally {
    installSpy.mockRestore();
    taskSpy.mockRestore();
    notifySpy.mockRestore();
  }
});

test("runtimeGreeneyeAction contract and localization across all 11 locales", () => {
  const st: InstallState = {
    installed: true,
    receipt: makeReceipt(["core", "emf"], ["greeneye"]),
    proxy: null,
    modified: [],
    missingFiles: [],
    upgradeAvailable: null,
    greeneye: "off",
    greeneyeCanApply: true,
  };
  const act = runtimeGreeneyeAction(st, { hasBundle: true });
  expect(act).toMatchObject({ issue: "off", version: bundle.version, action: "Install GreenEye support", disabled: false });
  expect(act?.detail).toContain("kiln-greeneye.dll");
  expect(act?.detail).toContain("other runtime parts");

  const missingAct = runtimeGreeneyeAction(
    { ...st, receipt: makeReceipt(["core", "emf", "greeneye"]), greeneye: "missing", modified: [GREENEYE_DLL], missingFiles: [GREENEYE_DLL] },
    { hasBundle: true },
  );
  expect(missingAct?.action).toBe("Repair GreenEye support");
  expect(missingAct?.detail).toContain("quarantined");

  const dir = new URL("../src/i18n/", import.meta.url);
  const locales = readdirSync(dir).filter((f) => f.endsWith(".json"));
  expect(locales).toHaveLength(11);
  for (const f of locales) {
    const words = JSON.parse(readFileSync(new URL(f, dir), "utf8"));
    expect(words.companions.runtimeNarrowHint, f).toBeString();
    expect(words.companions.runtimeNarrowHint, f).toContain("kiln-greeneye.dll");
  }

  registerLocale("de", de);
  setLanguage("de");
  const deAct = runtimeGreeneyeAction(st, { hasBundle: true });
  expect(deAct?.action).toBe("GreenEye-Unterstützung installieren");
  expect(deAct?.detail).toContain("kiln-greeneye.dll");
});

test("review regressions: RuntimePage wait/busy copy stays on Runtime, loading/errored bundles hide action, and installWithout cache marks greeneye off", async () => {
  const st: InstallState = {
    installed: true,
    receipt: makeReceipt(["core", "emf"], ["greeneye"]),
    proxy: null,
    modified: [],
    missingFiles: [],
    upgradeAvailable: null,
    greeneye: "off",
    greeneyeCanApply: true,
  };
  // Waiting copy on Runtime must describe Runtime waiting (never telling the user to "retry in Mods").
  const runAct = runtimeGreeneyeAction(st, { hasBundle: true, running: true })!;
  expect(runAct.disabled).toBe(true);
  expect(runAct.detail).toContain("Close the game");
  expect(runAct.detail).not.toContain("retry in Mods");

  const steamAct = runtimeGreeneyeAction(st, { hasBundle: true, steamUpdating: true })!;
  expect(steamAct.disabled).toBe(true);
  expect(steamAct.detail).toContain("Steam is updating");
  expect(steamAct.detail).not.toContain("retry in Mods");

  const busyAct = runtimeGreeneyeAction(st, { hasBundle: true, busy: true })!;
  expect(busyAct.disabled).toBe(true);
  expect(busyAct.detail).toContain("A runtime change is already running");

  // While bundles query has not succeeded (loading or error), RuntimePage must not expose an unverified narrow button.
  tableSpy?.mockRestore();
  tableSpy = spyOn(virtual, "useVirtualizer").mockReturnValue({ getTotalSize: () => 50, getVirtualItems: () => [] } as never);
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  qc.setQueryData(qk.games, [game]);
  qc.setQueryData(qk.settings, { defaultGameId: game.id });
  qc.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: st });
  qc.setQueryData(qk.launchState(game.id), { boot: null, stale: true });
  qc.setQueryData(qk.runtimeStatus(game.id), st);
  // runtimeList intentionally absent (loading state)
  const loadingHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/runtime"]}>
        <RuntimePage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(loadingHtml).not.toContain('data-testid="runtime-greeneye-action"');

  // Full installWithout("greeneye") transitions optimistic cache to greeneye: "off".
  const { installWithout } = await import("../src/shell/runtimeChange");
  const qc2 = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc2);
  const beforeMissing: InstallState = {
    installed: true,
    receipt: makeReceipt(["core", "emf", "greeneye"], []),
    proxy: null,
    modified: [GREENEYE_DLL],
    missingFiles: [GREENEYE_DLL],
    missingParts: [],
    upgradeAvailable: null,
    greeneye: "missing",
    greeneyeCanApply: true,
  };
  qc2.setQueryData(qk.runtimeStatus(game.id), beforeMissing);
  qc2.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: beforeMissing });
  const afterOff: InstallResult = {
    ...makeReceipt(["core", "emf"], [GREENEYE_PART]),
    changedBackedUp: [],
    backup: null,
    resumedProfile: null,
    activation: null,
  };
  const installSpy = spyOn(api, "runtimeInstall").mockResolvedValue("task-without-ge");
  const taskSpy = spyOn(ui, "runTask").mockImplementation(async (start) => {
    await start();
    return afterOff as never;
  });
  const notifySpy = spyOn(ui.toast, "info").mockImplementation(() => "");
  try {
    expect(await installWithout(qc2, game, bundle, [bundle], beforeMissing.receipt, GREENEYE_PART)).toBe(true);
    expect(qc2.getQueryData<InstallState>(qk.runtimeStatus(game.id))?.greeneye).toBe("off");
  } finally {
    installSpy.mockRestore();
    taskSpy.mockRestore();
    notifySpy.mockRestore();
  }
});

test("#316 Change parts button lets players edit installed parts (including when greeneyeCanApply is false or other parts are off) and stays localized", () => {
  // installedParts keeps only actually-installed parts (without re-adding turned-off or missing defaults).
  expect(installedParts(bundle, "client", makeReceipt(["core"], ["greeneye"]))).toEqual(["core"]);
  expect(installedParts(bundle, "client", makeReceipt(["core", "emf"], ["greeneye"]))).toEqual(["core", "emf"]);

  // Deselected greeneye with greeneyeCanApply=false: narrow GreenEye button is hidden, yet Change parts is enabled!
  const html = renderRuntime({
    receipt: makeReceipt(["core", "emf"], ["greeneye"]),
    greeneye: "off",
    greeneyeCanApply: false,
  });
  expect(html).not.toContain('data-testid="runtime-greeneye-action"');
  expect(html).toMatch(/data-testid="runtime-change-parts"[^>]*>Change parts<\/button>/);
  const btn = /<button[^>]*data-testid="runtime-change-parts"[^>]*>/.exec(html)?.[0] ?? "";
  expect(btn).not.toContain("disabled");

  // Disabled while running or steamUpdating.
  for (const hold of [{ running: true }, { steamUpdating: true }]) {
    const busyHtml = renderRuntime({}, hold);
    const busyBtn = /<button[^>]*data-testid="runtime-change-parts"[^>]*>/.exec(busyHtml)?.[0] ?? "";
    expect(busyBtn).toContain("disabled");
  }

  // Hidden when repairBlocked, ShroudForge proxy, bundle unavailable, or bundle has only `core`.
  expect(renderRuntime({ repairBlocked: "blocked" })).not.toContain('data-testid="runtime-change-parts"');
  expect(renderRuntime({ proxy: { kind: "shroudforge", version: null } as never })).not.toContain('data-testid="runtime-change-parts"');
  expect(renderRuntime({}, { available: false })).not.toContain('data-testid="runtime-change-parts"');
  const coreOnly: RuntimeBundle = { ...bundle, components: ["core"], parts: [{ name: "core", sides: ["client"], default: true }] };
  expect(renderRuntime({ receipt: makeReceipt(["core"]) }, { bundles: [coreOnly] })).not.toContain('data-testid="runtime-change-parts"');

  // All 11 locales ship the new Change parts strings.
  const dir = new URL("../src/i18n/", import.meta.url);
  for (const f of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
    const words = JSON.parse(readFileSync(new URL(f, dir), "utf8"));
    for (const k of ["changeParts", "changePartsTitle", "changePartsHint", "applyParts"]) {
      expect(words.runtime[k], `${f}:runtime.${k}`).toBeString();
      expect(words.runtime[k].length, `${f}:runtime.${k}`).toBeGreaterThan(0);
    }
    expect(words.runtime.changePartsTitle, f).toContain("{version}");
    expect(words.shell.runtimeChange.changeParts, `${f}:shell.runtimeChange.changeParts`).toContain("{version}");
  }
});
