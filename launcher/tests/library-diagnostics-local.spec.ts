import { expect, test } from "@playwright/test";
import boot from "../../schema/examples/state-boot.json" with { type: "json" };

const LOCAL_BAROMETER = {
  id: "barometer", version: "1.0.0", apiVersion: "0.2.63", side: "both", gate: 1,
  entryAssembly: "Barometer.dll",
  libraries: {
    format: 1, binding: 1,
    provides: [{
      name: "api.reading", version: "1.0.0", kind: "function", role: "authority",
      thread: "serverTick", scope: "world", effect: "query", input: "i64",
      units: "sampleTimestamp", stage: "observe", sides: ["server"], capabilities: ["weatherSample"], mapping: "weatherClock",
    }],
  },
};

const LOCAL_CLOUDWATCH = {
  id: "cloudwatch", version: "1.0.0", apiVersion: "0.2.63", side: "both", gate: 1,
  entryAssembly: "Cloudwatch.dll",
  dependencies: { barometer: "^1" },
  libraries: {
    format: 1, binding: 1,
    uses: [{
      id: "barometer:api.reading", range: "^1", major: 1, kind: "function", role: "authority",
      thread: "serverTick", scope: "world", effect: "query", input: "i64",
      units: "sampleTimestamp", stage: "observe", sides: ["server"], capabilities: ["weatherSample"],
    }],
  },
};

const LOCAL_MODS_STATE = {
  format: 1, pid: 42, written: "2026-12-15T12:00:00Z", generation: 3,
  side: "server", api: "0.2.63",
  mods: [
    {
      id: "barometer", version: "1.0.0", state: "loaded", side: "server", source: "profile",
      library: {
        format: 1, api: "0.2.63", build: "0.2.0-dev", owner: "barometer", version: "1.0.0", side: "server",
        generation: 2, truncated: false,
        members: [{
          id: "barometer:api.reading", kind: "function", direction: "provides", stage: "observe",
          role: "authority", scope: "world", provider: "barometer", providerVersion: "1.0.0",
          packageRange: null, contractRange: null, contractVersion: "1.0.0", optional: false,
          chain: ["barometer"], generation: 2, status: "Ready", conflictField: null,
          caller: "barometer", executionOwner: "barometer", lastResult: "Success",
          calls: 7, refusals: 0, cycle: false, truncated: false,
          aliases: ["barometer:api.reading", "skytime:api.sample"],
          order: [
            { position: 1, owner: "cloudwatch", version: "1.0.0", generation: 3, member: "barometer:api.reading", priority: 10, before: [], after: [], calls: 1, status: "Disabled" },
            { position: 2, owner: "weatherlog", version: "1.0.0", generation: 4, member: "skytime:api.sample", priority: 5, before: [], after: [], calls: 6, status: "Ready" },
          ],
          remedy: "", summary: "barometer 1.0.0 provides barometer:api.reading. authority/world Ready. Order cloudwatch > weatherlog.",
        }],
      },
    },
    {
      id: "cloudwatch", version: "1.0.0", state: "loaded", side: "server", source: "profile",
      library: {
        format: 1, api: "0.2.63", build: "0.2.0-dev", owner: "cloudwatch", version: "1.0.0", side: "server",
        generation: 3, truncated: false,
        members: [{
          id: "barometer:api.reading", kind: "function", direction: "uses", stage: "observe",
          role: "authority", scope: "world", provider: "barometer", providerVersion: "1.0.0",
          packageRange: "^1", contractRange: "^1", contractVersion: "1.0.0", optional: false,
          chain: ["cloudwatch", "barometer"], generation: 2, status: "Disabled", conflictField: null,
          caller: "barometer", executionOwner: "cloudwatch", lastResult: "ProviderFault",
          calls: 1, refusals: 0, cycle: false, truncated: false,
          aliases: ["barometer:api.reading", "skytime:api.sample"],
          order: [],
          remedy: "Correct the failed handler and reload its owner.",
          summary: "cloudwatch 1.0.0 uses barometer:api.reading (package ^1, contract ^1). Found 1.0.0, contract 1.0.0. authority/world Disabled. Correct the failed handler and reload its owner.",
        }],
      },
    },
  ],
};

for (const live of [true, false]) {
  test(`local 0.2.63 shared observation evidence renders cleanly in ${live ? "live session" : "stale previous run"}`, async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 660 });
    await page.addInitScript(({ example, mods, isLive }) => {
      const result = {
        boot: { ...example, pid: mods.pid, side: mods.side, written: mods.written },
        mods: { ...mods, bootId: example.bootId },
        stale: !isLive, native: null,
      };
      Object.assign(window, { __kilnMockPlans: { launch_state: Array(30).fill({ result }) } });
    }, { example: boot, mods: LOCAL_MODS_STATE, isLive: live });

    await page.goto("/#/about");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await page.waitForFunction(() => "__kilnMock" in window);
    await page.evaluate(({ bar, cw }) => {
      const mock = (window as unknown as { __kilnMock: {
        addLibraryMod(kind: string, m: Record<string, unknown>): unknown;
        profileMod(profile: string, mod: unknown): void;
      } }).__kilnMock;
      mock.profileMod("ember-run", mock.addLibraryMod("kiln", { ...bar, name: "Barometer" }));
      mock.profileMod("ember-run", mock.addLibraryMod("kiln", { ...cw, name: "Cloudwatch" }));
      location.hash = "#/";
    }, { bar: LOCAL_BAROMETER, cw: LOCAL_CLOUDWATCH });

    await page.locator(".k-hero .k-mod-name").filter({ hasText: /^Barometer$/ }).click();
    const snap = page.getByTestId("mod-library-snapshot");
    await expect(snap).toBeVisible();
    await expect(snap).toHaveAttribute("data-live", live ? "true" : "false");
    await expect(snap).toContainText(live ? "Live session · server · Kiln 0.2.0-dev" : "Last start · server · Kiln 0.2.0-dev");
    await expect(snap).toContainText(live ? "Running now · 1.0.0 · API 0.2.63 · gen 2" : "Previous run (not running) · 1.0.0 · API 0.2.63 · gen 2");
    await expect(snap).toContainText("7 calls · 0 refusals · Success");
    await expect(snap).toContainText("Shared site · barometer:api.reading, skytime:api.sample");
    await expect(snap).toContainText("cloudwatch 1.0.0 · priority 10 · 1 call · Disabled");
    await expect(snap).toContainText("weatherlog 1.0.0 · via skytime:api.sample · priority 5 · 6 calls · Ready");
    expect(await snap.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();

    await page.locator(".k-hero .k-mod-name").filter({ hasText: /^Cloudwatch$/ }).click();
    await expect(snap).toContainText("cloudwatch → barometer");
    await expect(snap).toContainText("Correct the failed handler and reload its owner.");
    await expect(snap).toContainText("caller barometer · executes as cloudwatch");
    expect(await snap.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();
  });
}

test("unverified local runtime preview warning and refusal reason show in Declared integrations at Deck width", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  const previewResult = {
    side: "client", native: [], withWorld: [],
    warnings: [
      "Community library runtime unverified. Select an installed bundle with matching host and API files, enable mods.community_libraries in kiln.json and restart.",
    ],
    kiln: {
      order: [],
      rejected: [{
        id: "cloudwatch", dir: "cloudwatch", state: "failed",
        reason: "Unavailable: cloudwatch 1.0.0 needs library format 1 binding 1. Verify the target runtime before loading.",
      }],
    },
  };
  await page.addInitScript(({ preview }) => {
    Object.assign(window, { __kilnMockPlans: { profile_resolve: Array(30).fill({ result: preview }) } });
  }, { preview: previewResult });

  await page.goto("/#/about");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => "__kilnMock" in window);
  await page.evaluate(({ cw }) => {
    const mock = (window as unknown as { __kilnMock: {
      addLibraryMod(kind: string, m: Record<string, unknown>): unknown;
      profileMod(profile: string, mod: unknown): void;
    } }).__kilnMock;
    mock.profileMod("ember-run", mock.addLibraryMod("kiln", { ...cw, name: "Cloudwatch" }));
    location.hash = "#/";
  }, { cw: LOCAL_CLOUDWATCH });

  await page.locator(".k-hero .k-mod-name").filter({ hasText: /^Cloudwatch$/ }).click();
  const declared = page.getByTestId("mod-library-declared");
  await declared.locator("summary").click();
  await expect(page.getByTestId("mod-library-preview-notice")).toContainText("enable mods.community_libraries in kiln.json and restart");
  await expect(page.getByTestId("mod-library-preview-reason")).toContainText("needs library format 1 binding 1");
  await expect(page.getByTestId("mod-library-snapshot")).toHaveCount(0);
  expect(await declared.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();
});
