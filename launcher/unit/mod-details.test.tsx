import { afterEach, beforeEach, expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { FoundMod, LibraryEntry, LibraryVersion, ModKind, ProfileMod } from "../src/api/commands";
import type { ModUpdateStatus } from "../src/api/updates";
import { resetLocalesForTests, setLanguage } from "../src/i18n";
import { MOD_DETAILS_ID, ModDetails, type ModDetailsActions } from "../src/pages/mods/ModDetails";
import {
  deriveGithubReleasesUrl,
  deriveNexusReleasesUrl,
  extractModDetails,
  neighbourKey,
  nextDetailEscapeAction,
  resolveDetailRow,
  rowStep,
  safeExternalUrl,
  toggleDetailKey,
} from "../src/pages/mods/details";
import type { ModRow } from "../src/shell/mods";

function makeVersion(overrides: Partial<LibraryVersion> = {}): LibraryVersion {
  return {
    version: "1.2.0",
    hash: "sha256:abc",
    folder: "/lib/kiln/test-mod/1.2.0",
    imported: "2026-12-01T00:00:00Z",
    side: "both",
    clients: "kiln",
    size: 1024,
    source: null,
    manifestId: null,
    manifest: null,
    ...overrides,
  };
}

function makeRow(opts: {
  id?: string;
  name?: string;
  kind?: ModKind | null;
  version?: string | null;
  on?: boolean;
  entry?: ProfileMod | null;
  lib?: LibraryEntry | null;
  found?: FoundMod | null;
} = {}): ModRow {
  const kind = opts.kind === undefined ? "kiln" : opts.kind;
  const id = opts.id ?? "test-mod";
  return {
    key: opts.found ? `found:${opts.found.path}` : `${kind}/${id}`,
    kind,
    id,
    name: opts.name ?? "Test Mod",
    version: opts.version === undefined ? "1.2.0" : opts.version,
    on: opts.on ?? true,
    entry: opts.entry === undefined ? { id, version: "1.2.0", hash: "sha256:abc", enabled: true } : opts.entry,
    lib: opts.lib === undefined
      ? {
          kind: kind ?? "kiln",
          id,
          name: opts.name ?? "Test Mod",
          versions: [makeVersion()],
        }
      : opts.lib,
    found: opts.found ?? null,
    note: null,
    wontRun: null,
    changed: null,
    withWorld: false,
    staysOff: false,
  };
}

function renderDetails(row: ModRow, opts: { updateStatus?: ModUpdateStatus; nexusEnabled?: boolean; actions?: ModDetailsActions; rows?: ModRow[] } = {}): string {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // the Classic panel these checks were written for: since 33.12 a player who never chose gets Hearth Dusk
  qc.setQueryData(["app_settings"], { newLook: false });
  return renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ModDetails
        row={row}
        rows={opts.rows}
        updateStatus={opts.updateStatus}
        nexusEnabled={opts.nexusEnabled ?? true}
        actions={opts.actions}
        onClose={() => {}}
      />
    </QueryClientProvider>,
  );
}

beforeEach(() => setLanguage("en"));
afterEach(() => {
  resetLocalesForTests();
  setLanguage("en");
});

test("extractModDetails reads title, authors, description, homepage, GitHub releases, license, and changelog", () => {
  const older = makeVersion({
    version: "1.1.0",
    hash: "sha256:old",
    manifest: { description: "Older copy", authors: ["Legacy Author"], url: "https://example.org/old" },
  });
  const active = makeVersion({
    version: "1.2.0",
    hash: "sha256:active",
    side: "client",
    manifest: {
      id: "better-lantern",
      name: "Better Lantern",
      version: "1.2.0",
      authors: ["  Pawz  ", "Rowan", "Pawz", ""],
      description: "Warmer torchlight with custom radius.\nPreserves cave shadows.",
      url: "https://example.org/better-lantern",
      license: "MIT",
      updates: { provider: "github", repository: "pawz-mods/better-lantern" },
      changelog: [
        { version: "1.2.0", date: "2026-12-03", notes: ["Added dimmer preset", "Fixed fog tint"] },
        { version: "1.1.0", notes: ["Initial release"] },
      ],
    },
  });

  const row = makeRow({
    id: "better-lantern",
    name: "Better Lantern",
    version: "1.2.0",
    entry: { id: "better-lantern", version: "1.2.0", hash: "sha256:active", enabled: true },
    lib: { kind: "kiln", id: "better-lantern", name: "Better Lantern", versions: [older, active] },
  });

  const info = extractModDetails(row, undefined, true);
  expect(info.title).toBe("Better Lantern");
  expect(info.id).toBe("better-lantern");
  expect(info.version).toBe("1.2.0");
  expect(info.kind).toBe("kiln");
  expect(info.authors).toEqual(["Pawz", "Rowan"]);
  expect(info.description).toBe("Warmer torchlight with custom radius.\nPreserves cave shadows.");
  expect(info.homepage).toBe("https://example.org/better-lantern");
  expect(info.releases).toEqual({
    provider: "github",
    url: "https://github.com/pawz-mods/better-lantern/releases",
  });
  expect(info.license).toBe("MIT");
  expect(info.side).toBe("client");
  expect(info.changelog).toEqual([
    { version: "1.2.0", date: "2026-12-03", notes: ["Added dimmer preset", "Fixed fog tint"] },
    { version: "1.1.0", date: null, notes: ["Initial release"] },
  ]);
});

test("extractModDetails supports singular author fallback and engine homepage aliases", () => {
  const row = makeRow({
    kind: "emf",
    id: "custom-stack",
    name: "Custom Stack",
    lib: {
      kind: "emf",
      id: "custom-stack",
      name: "Custom Stack",
      versions: [
        makeVersion({
          manifest: {
            author: "Solo Author",
            homepage: "HTTPS://ModSite.example/custom-stack",
            description: "Engine mod pack",
          },
        }),
      ],
    },
  });

  const info = extractModDetails(row, undefined, false);
  expect(info.authors).toEqual(["Solo Author"]);
  expect(info.homepage).toBe("https://ModSite.example/custom-stack");
  expect(info.description).toBe("Engine mod pack");
});

test("safeExternalUrl and updates derivation block unsafe URL schemes and path traversal", () => {
  expect(safeExternalUrl("https://frostdev.io/kiln")).toBe("https://frostdev.io/kiln");
  expect(safeExternalUrl("HTTPS://github.com/owner/repo")).toBe("https://github.com/owner/repo");

  const unsafeInputs = [
    "",
    "   ",
    null,
    undefined,
    "javascript:alert(1)",
    "JAVASCRIPT:alert(document.cookie)",
    "file:///etc/passwd",
    "file://localhost/C:/Windows/win.ini",
    "data:text/html,<script>alert(1)</script>",
    "vbscript:msgbox(1)",
    "http://example.com/mod",
    "https://localhost/mod",
    "https://127.0.0.1/mod",
    "https://user:pass@example.com/mod",
    "https://evil.com\\@example.com/mod",
    "https://example.com/mod\nLocation: evil",
    "https://example.com/mod\u202E",
  ];
  for (const raw of unsafeInputs) {
    expect(safeExternalUrl(raw)).toBeNull();
  }

  expect(deriveGithubReleasesUrl("owner/repo")).toBe("https://github.com/owner/repo/releases");
  expect(deriveGithubReleasesUrl("../evil/repo")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/..")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/.")).toBeNull();
  expect(deriveGithubReleasesUrl("./repo")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/repo?foo=bar")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/repo#frag")).toBeNull();
  expect(deriveGithubReleasesUrl("owner /repo")).toBeNull();
  expect(deriveGithubReleasesUrl("owner%2f/repo")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/repo%2fsub")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/repo\n")).toBeNull();
  expect(deriveGithubReleasesUrl("owner/repo\0")).toBeNull();
  expect(deriveGithubReleasesUrl("https://github.com/owner/repo")).toBeNull();

  expect(deriveNexusReleasesUrl(310, 5811, true)).toBe("https://www.nexusmods.com/enshrouded/mods/310?tab=files");
  expect(deriveNexusReleasesUrl("310", "5811", true)).toBe("https://www.nexusmods.com/enshrouded/mods/310?tab=files");
  expect(deriveNexusReleasesUrl(310, undefined, true)).toBe("https://www.nexusmods.com/enshrouded/mods/310?tab=files");
  expect(deriveNexusReleasesUrl(310, 5811, false)).toBeNull();
  expect(deriveNexusReleasesUrl(310, 9999, true)).toBeNull();
  expect(deriveNexusReleasesUrl(0, 5811, true)).toBeNull();
  expect(deriveNexusReleasesUrl(-5, 5811, true)).toBeNull();
  expect(deriveNexusReleasesUrl(12.5, 5811, true)).toBeNull();
  expect(deriveNexusReleasesUrl("0310", 5811, true)).toBeNull();
  expect(deriveNexusReleasesUrl("310\n", 5811, true)).toBeNull();
  expect(deriveNexusReleasesUrl(310, "5811\n", true)).toBeNull();
});

test("extractModDetails respects KILN_NEXUS_ENABLED and uses update status fallback safely", () => {
  const nexusManifestRow = makeRow({
    id: "nexus-mod",
    name: "Nexus Mod",
    lib: {
      kind: "kiln",
      id: "nexus-mod",
      name: "Nexus Mod",
      versions: [
        makeVersion({
          manifest: { updates: { provider: "nexus", gameId: 5811, modId: 442, fileChainId: "9901" } },
        }),
      ],
    },
  });

  expect(extractModDetails(nexusManifestRow, undefined, true).releases).toEqual({
    provider: "nexus",
    url: "https://www.nexusmods.com/enshrouded/mods/442?tab=files",
  });
  expect(extractModDetails(nexusManifestRow, undefined, false).releases).toBeNull();

  const noUpdatesRow = makeRow({ id: "fallback-mod", name: "Fallback Mod" });
  const statusFromUpdates: ModUpdateStatus = {
    libraryRef: { kind: "kiln", id: "fallback-mod", version: "1.2.0", hash: "sha256:abc" },
    name: "Fallback Mod",
    source: { provider: "github", destination: "example/fallback-mod", origin: "manual", authenticated: false },
    installedVersion: "1.2.0",
    candidateVersion: "1.3.0",
    candidateIdentity: null,
    state: "available",
    compatibility: "compatible",
    coverage: "complete",
    checkedAt: "2026-12-09T00:00:00Z",
    stale: false,
    reason: null,
    pageUrl: "https://github.com/example/fallback-mod/releases/tag/v1.3.0",
  };

  expect(extractModDetails(noUpdatesRow, statusFromUpdates, true).releases).toEqual({
    provider: "github",
    url: "https://github.com/example/fallback-mod/releases/tag/v1.3.0",
  });

  const spoofedPageStatus: ModUpdateStatus = {
    ...statusFromUpdates,
    pageUrl: "javascript:alert(1)",
  };
  expect(extractModDetails(noUpdatesRow, spoofedPageStatus, true).releases).toEqual({
    provider: "github",
    url: "https://github.com/example/fallback-mod/releases",
  });

  const nonRepoGithubPage: ModUpdateStatus = {
    ...statusFromUpdates,
    pageUrl: "https://github.com/login",
  };
  expect(extractModDetails(noUpdatesRow, nonRepoGithubPage, true).releases).toEqual({
    provider: "github",
    url: "https://github.com/example/fallback-mod/releases",
  });

  const traversalGithubPage: ModUpdateStatus = {
    ...statusFromUpdates,
    pageUrl: "https://github.com/example/fallback-mod/../../evil",
  };
  expect(extractModDetails(noUpdatesRow, traversalGithubPage, true).releases).toEqual({
    provider: "github",
    url: "https://github.com/example/fallback-mod/releases",
  });

  const nexusWrongGamePage: ModUpdateStatus = {
    ...statusFromUpdates,
    source: { provider: "nexus", destination: "enshrouded/310/1001", origin: "manual", authenticated: false },
    pageUrl: "https://www.nexusmods.com/skyrimspecialedition/mods/999",
  };
  expect(extractModDetails(noUpdatesRow, nexusWrongGamePage, true).releases).toEqual({
    provider: "nexus",
    url: "https://www.nexusmods.com/enshrouded/mods/310?tab=files",
  });
  expect(extractModDetails(noUpdatesRow, nexusWrongGamePage, false).releases).toBeNull();
});

test("ModDetails component renders fields, omits blocked links, escapes HTML, and handles missing fields cleanly", () => {
  const fullRow = makeRow({
    id: "hearth-lamp",
    name: "Hearth Lamp",
    version: "2.0.1",
    lib: {
      kind: "kiln",
      id: "hearth-lamp",
      name: "Hearth Lamp",
      versions: [
        makeVersion({
          version: "2.0.1",
          side: "both",
          manifest: {
            authors: ["James"],
            description: 'Warm <img src=x onerror="window.__xss=1"> glow.',
            url: "https://example.org/hearth-lamp",
            license: "Apache-2.0",
            updates: { provider: "github", repository: "frostdev-ops/hearth-lamp" },
            changelog: [{ version: "2.0.1", date: "2026-12-08", notes: ["Brighter embers"] }],
          },
        }),
      ],
    },
  });

  const html = renderDetails(fullRow, { nexusEnabled: true });
  expect(html).toContain("Hearth Lamp");
  expect(html).toContain("2.0.1");
  expect(html).toContain("Kiln");
  expect(html).toContain("James");
  expect(html).toContain("hearth-lamp");
  expect(html).toContain("Apache-2.0");
  expect(html).toContain("Client &amp; server");
  expect(html).toContain("https://example.org/hearth-lamp");
  expect(html).toContain("https://github.com/frostdev-ops/hearth-lamp/releases");
  expect(html).toContain("data-testid=\"mod-details-homepage\"");
  expect(html).toContain("data-testid=\"mod-details-releases\"");
  expect(html).toContain("Brighter embers");
  expect(html).not.toContain("<img src=x");
  expect(html).toContain("&lt;img src=x");

  const unsafeRow = makeRow({
    id: "unsafe-mod",
    name: "Unsafe Mod",
    lib: {
      kind: "kiln",
      id: "unsafe-mod",
      name: "Unsafe Mod",
      versions: [
        makeVersion({
          manifest: {
            url: "javascript:alert(1)",
            homepage: "file:///etc/passwd",
            website: "data:text/html,hi",
            updates: { provider: "nexus", gameId: 5811, modId: 99 },
          },
        }),
      ],
    },
  });

  const safeOnlyHtml = renderDetails(unsafeRow, { nexusEnabled: false });
  expect(safeOnlyHtml).toContain("No description provided by this mod.");
  expect(safeOnlyHtml).not.toContain("javascript:");
  expect(safeOnlyHtml).not.toContain("file:///");
  expect(safeOnlyHtml).not.toContain("data:text/html");
  expect(safeOnlyHtml).not.toContain("mod-details-homepage");
  expect(safeOnlyHtml).not.toContain("mod-details-releases");
  expect(safeOnlyHtml).not.toContain("mod-details-links");

  const foundRow = makeRow({
    id: "loose.dll",
    name: "Loose Dropin",
    kind: "native",
    version: null,
    entry: null,
    lib: null,
    found: {
      kind: "native",
      name: "Loose Dropin",
      id: "loose.dll",
      version: null,
      path: "mods/loose.dll",
      state: "untracked",
      reason: "Found directly in mods/",
      fix: "add",
    },
  });
  const foundHtml = renderDetails(foundRow);
  expect(foundHtml).toContain("Loose Dropin");
  expect(foundHtml).toContain("This mod sits directly in the game folder.");
  expect(foundHtml).toContain("mods/loose.dll");
  expect(foundHtml).toContain("Found directly in mods/");

  const conflictFoundRow = makeRow({
    id: "conflict-mod",
    name: "Conflict Mod",
    kind: "kiln",
    version: null,
    entry: null,
    lib: null,
    found: {
      kind: "kiln",
      name: "Conflict Mod",
      id: "conflict-mod",
      version: null,
      path: "kiln/mods/conflict-mod",
      state: "loads",
      reason: "package-folder-conflict",
    },
  });
  const conflictHtml = renderDetails(conflictFoundRow);
  expect(conflictHtml).toContain("kiln/mods/conflict-mod");
  expect(conflictHtml).not.toContain("package-folder-conflict");
});

test("detail selection transitions handle open, toggle, switch mod, mod removal, and Escape precedence", () => {
  const rowA = makeRow({ id: "mod-a", name: "Mod A" });
  const rowB = makeRow({ id: "mod-b", name: "Mod B" });
  const rows = [rowA, rowB];

  // Closed -> none
  expect(resolveDetailRow(rows, null)).toBeNull();
  // Open Mod A -> switch Mod B -> toggle Mod B off
  expect(toggleDetailKey(null, rowA.key)).toBe(rowA.key);
  expect(toggleDetailKey(rowA.key, rowB.key)).toBe(rowB.key);
  expect(toggleDetailKey(rowB.key, rowB.key)).toBeNull();
  expect(resolveDetailRow(rows, rowA.key)?.id).toBe("mod-a");
  expect(resolveDetailRow(rows, rowB.key)?.id).toBe("mod-b");
  // Missing / uninstalled / filtered-out mod -> closes cleanly
  expect(resolveDetailRow([rowB], rowA.key)).toBeNull();

  // Escape inside details panel closes and restores focus to row button
  expect(
    nextDetailEscapeAction({ inDetail: true, inList: false, selecting: true, hasDetail: true }),
  ).toBe("close-and-focus");
  // Escape inside list clears bulk selection first before closing details
  expect(
    nextDetailEscapeAction({ inDetail: false, inList: true, selecting: true, hasDetail: true }),
  ).toBe("clear-selection");
  // Escape inside list without bulk selection closes open details
  expect(
    nextDetailEscapeAction({ inDetail: false, inList: true, selecting: false, hasDetail: true }),
  ).toBe("close");
  // Escape outside or with nothing open does nothing
  expect(
    nextDetailEscapeAction({ inDetail: false, inList: true, selecting: false, hasDetail: false }),
  ).toBeNull();
  expect(
    nextDetailEscapeAction({ inDetail: false, inList: false, selecting: false, hasDetail: true }),
  ).toBeNull();
});

test("extractModDetails prefers a saved manual update source over the manifest updates link", () => {
  const row = makeRow({
    id: "override-mod",
    name: "Override Mod",
    lib: {
      kind: "kiln",
      id: "override-mod",
      name: "Override Mod",
      versions: [
        makeVersion({
          manifest: {
            updates: { provider: "github", repository: "upstream/override-mod" },
          },
        }),
      ],
    },
  });
  const manualStatus: ModUpdateStatus = {
    libraryRef: { kind: "kiln", id: "override-mod", version: "1.2.0", hash: "sha256:abc" },
    name: "Override Mod",
    source: {
      provider: "github",
      destination: "player-fork/override-mod",
      origin: "manual",
      authenticated: false,
      spec: { provider: "github", repository: "player-fork/override-mod" },
    },
    installedVersion: "1.2.0",
    candidateVersion: null,
    candidateIdentity: null,
    state: "unknown",
    compatibility: "unknown",
    coverage: "incomplete",
    checkedAt: null,
    stale: false,
    reason: "not_checked",
    pageUrl: "https://github.com/player-fork/override-mod/releases",
  };

  expect(extractModDetails(row, manualStatus, false).releases).toEqual({
    provider: "github",
    url: "https://github.com/player-fork/override-mod/releases",
  });
  // Before update status loads, the manifest link still renders as fallback.
  expect(extractModDetails(row, undefined, false).releases).toEqual({
    provider: "github",
    url: "https://github.com/upstream/override-mod/releases",
  });
});

test("ModDetails shows Turn off or Turn on and Remove only for the actions the row can do", () => {
  const noop = () => {};
  // the whole opening tag of the button with this test id (attribute order is React's, not the test's)
  const tag = (html: string, id: string) => html.match(new RegExp(`<button[^>]*data-testid="${id}"[^>]*>[^<]*`))?.[0] ?? "";

  const on = renderDetails(makeRow({ on: true }), { actions: { toggle: { on: true, onClick: noop }, remove: { onClick: noop } } });
  expect(on).toContain('data-testid="mod-details-actions"');
  expect(tag(on, "mod-details-toggle")).toEndWith(">Turn off");
  expect(tag(on, "mod-details-remove")).toEndWith(">Remove");
  expect(tag(on, "mod-details-remove")).not.toContain("disabled");

  const off = renderDetails(makeRow({ on: false }), { actions: { toggle: { on: false, onClick: noop }, remove: { disabled: true, onClick: noop } } });
  expect(tag(off, "mod-details-toggle")).toEndWith(">Turn on");
  expect(tag(off, "mod-details-remove")).toContain("disabled");

  // no profile loaded: Remove only; a mod found in the game folder (no actions given): neither
  const removeOnly = renderDetails(makeRow(), { actions: { remove: { onClick: noop } } });
  expect(removeOnly).not.toContain("mod-details-toggle");
  expect(removeOnly).toContain("mod-details-remove");
  const none = renderDetails(makeRow());
  expect(none).not.toContain("mod-details-actions");
});

test("ModDetails names its actions' group by the mod's title, says why Remove is off, and has the id the row points at", () => {
  const noop = () => {};
  const html = renderDetails(makeRow({ on: true }), { actions: { toggle: { on: true, onClick: noop }, remove: { disabled: true, title: "Close the game first", onClick: noop } } });
  expect(html).toContain(`id="${MOD_DETAILS_ID}"`);
  const titleId = html.match(/<h3 class="k-mod-detail-title" id="([^"]+)"/)?.[1];
  expect(titleId).toBeTruthy();
  expect(html).toMatch(new RegExp(`<div[^>]*role="group"[^>]*aria-labelledby="${titleId}"[^>]*data-testid="mod-details-actions"`));
  const remove = html.match(/<button[^>]*data-testid="mod-details-remove"[^>]*>/)?.[0] ?? "";
  expect(remove).toContain('title="Close the game first"');
  expect(remove).toContain("disabled");
});

test("neighbourKey: the row after a removed one, else the one before, else none", () => {
  const rows = [{ key: "a" }, { key: "b" }, { key: "c" }];
  expect(neighbourKey(rows, "a")).toBe("b");
  expect(neighbourKey(rows, "b")).toBe("c");
  expect(neighbourKey(rows, "c")).toBe("b");
  expect(neighbourKey([{ key: "a" }], "a")).toBeNull();
  expect(neighbourKey(rows, "z")).toBeNull();
});

test("rowStep: Up/Down one row, Home/End to the ends, held at the ends, other keys none (33.23)", () => {
  expect(rowStep("ArrowDown", 2, 10)).toBe(3);
  expect(rowStep("ArrowUp", 2, 10)).toBe(1);
  expect(rowStep("ArrowUp", 0, 10)).toBe(0);
  expect(rowStep("ArrowDown", 9, 10)).toBe(9);
  expect(rowStep("Home", 5, 10)).toBe(0);
  expect(rowStep("End", 5, 10)).toBe(9);
  expect(rowStep("ArrowDown", 12, 10)).toBe(9);
  expect(rowStep("ArrowLeft", 2, 10)).toBeNull();
  expect(rowStep("Tab", 2, 10)).toBeNull();
  expect(rowStep("ArrowDown", 0, 0)).toBeNull();
  expect(rowStep("ArrowDown", Number.NaN, 10)).toBeNull();
});

import mismatch from "../../schema/fixtures/libraries/state/mismatch.json";
import overridden from "../../schema/fixtures/libraries/state/overridden.json";
import dependency from "../../schema/fixtures/libraries/state/dependency.json";
import unmatched from "../../schema/fixtures/libraries/state/unmatched.json";
import recursion from "../../schema/fixtures/libraries/state/recursion.json";
import repacked from "../../schema/fixtures/libraries/state/repacked.json";
import shop from "../../schema/fixtures/libraries/shop.json";
import market from "../../schema/fixtures/libraries/market.json";
import mint from "../../schema/fixtures/libraries/data/mint.json";
import orchard from "../../schema/fixtures/libraries/peers/orchard.json";
import stall from "../../schema/fixtures/libraries/peers/stall.json";
import type { LibraryReport } from "../src/api/commands";

test("a successful outer call keeps a separate bounded refusal path", () => {
  const row = makeRow({ id: "market", version: "1" });
  row.lastLibrary = recursion.mods[0].library as LibraryReport;
  const actual = renderDetails(row);
  expect(actual).toContain("Reentrant from shop");
  expect(actual).toContain("market:api.quote → market:api.price → market:api.quote");
  expect(actual).toContain("2 refusals · Success");
  expect(actual).toContain("Finish the active call");
  const quote = row.lastLibrary.members.find(m => m.lastCallRefusal)!;
  row.lastLibrary = { ...row.lastLibrary, members: [{ ...quote,
    lastCallRefusal: { reason: "DepthExceeded", caller: "shop", omitted: 17, path: ["market:api.quote"] },
  }] };
  expect(renderDetails(row)).toContain("17 earlier calls omitted");
  expect(renderDetails(row)).toContain("At most 32 calls");
  expect(actual).not.toContain("world-a");
});

test("the caller can identify its missing verified data pack without leaking the registry", () => {
  const row = makeRow({ id: "mint-shop", version: "1.0.0" });
  row.lastLibrary = repacked.mods.find(m => m.id === "mint-shop")!.library as LibraryReport;
  const actual = renderDetails(row);
  expect(actual).toContain("mint-shop → mint → amber");
  expect(actual).toContain("Restore the verified data pack amber");
  expect(actual).toContain("restart with its matching registry");
  expect(actual).not.toContain("amber:coin");
  expect(actual).not.toContain("currencies.json");
});

test("order reports count unmatched requests without exporting target names", () => {
  const row = makeRow({ id: "market", version: "2.3.0" });
  row.lastLibrary = unmatched.mods.find(m => m.id === "market")!.library as LibraryReport;
  const actual = renderDetails(row);
  expect(actual).toContain("no matching listener");
  expect(actual).toContain("1 unmatched “after” request");
  expect(actual).not.toContain("loyalty");
});

test("details keep static declarations separate from a recorded refusal and include the remedy", () => {
  const row = makeRow({ id: "shop", version: "1.0.0", entry: { id: "shop", version: "1.0.0", hash: "sha256:abc", enabled: true }, lib: {
    id: "shop", name: "Shop", kind: "kiln", versions: [makeVersion({ version: "1.0.0", manifest: shop })],
  } });
  const staticOnly = renderDetails(row);
  expect(staticOnly).toContain("Declared integrations");
  expect(staticOnly).toContain("market:api.quote");
  expect(staticOnly).not.toContain("Last start");
  row.lastLibrary = mismatch.mods.find(m => m.id === "shop")!.library as LibraryReport;
  const actual = renderDetails(row);
  expect(actual).toContain("Last start");
  expect(actual).toContain("Check units");
  expect(actual).toContain("Update the consumer");
  expect(actual).toContain("shop → market");
  expect(actual).toContain("2.4.1");
  expect(actual).not.toContain("silverMinor");
  row.lastLibrary = overridden.mods.find(m => m.id === "shop")!.library as LibraryReport;
  const failure = renderDetails(row);
  expect(failure).toContain("shop → market → rates");
  expect(failure).toContain("Restore the named edit from rates");
  expect(failure).not.toContain("market:torch");
  row.lastLibrary = dependency.mods.find(m => m.id === "shop")!.library as LibraryReport;
  const blocked = renderDetails(row);
  expect(blocked).toContain("shop → market → catalog → price-index");
  expect(blocked).toContain("Check price-index and its version");
  expect(blocked).not.toContain("private-catalog-folder");
});

const marketHash = "kdh1:" + "b".repeat(64);
function integrationRow(manifest: typeof market | typeof shop | typeof mint | typeof orchard | typeof stall, hash: string) {
  const { id, version } = manifest;
  return makeRow({ id, version, entry: { id, version, hash, enabled: true }, lib: {
    id, kind: "kiln", name: id, versions: [makeVersion({ version, hash, manifest,
      source: { type: "modpack", from: "/private/secret-pack-name" } })],
  } });
}

test("the static panel uses the profile pin and lists matching consumers before launch", () => {
  const customer = integrationRow(shop, "kdh1:" + "a".repeat(64));
  const provider = integrationRow(market, marketHash);
  const other = makeVersion({ version: provider.version!, hash: "kdh1:" + "c".repeat(64),
    manifest: { ...market, libraries: { ...market.libraries, provides: [] } } });
  provider.lib!.versions.unshift(other);
  const rows = [customer, provider];
  const info = renderDetails(customer, { rows });
  expect(info).toContain("Needs market ^2.3");
  expect(info).toContain("Profile copy · market 2.3.1");
  expect(info).toContain("Declares market:api.quote 1.1.0");
  expect(info).toContain("Mod pack");
  expect(info).toContain(marketHash);
  expect(info).not.toContain(other.hash);
  expect(info).not.toContain("secret-pack-name");
  expect(info).toContain("Restart");
  expect(info).not.toContain("Last start");
  const reverse = renderDetails(provider, { rows });
  expect(reverse).toContain("Used by shop 1.0.0");
  expect(reverse).toContain("market:api.quote ^1.0");
  expect(reverse).toContain("market ^2.3");
});

test("a missing or changed exact copy cannot borrow another build's declarations", () => {
  const customer = integrationRow(shop, "kdh1:" + "a".repeat(64));
  const provider = integrationRow(market, marketHash);
  const rows = [provider, customer];
  provider.entry!.hash = "kdh1:" + "c".repeat(64);
  expect(renderDetails(provider, { rows })).not.toContain("Declared integrations");
  expect(renderDetails(customer, { rows })).toContain("Pinned copy missing");
  provider.entry!.hash = marketHash;
  provider.lib!.versions[0].changed = true;
  expect(renderDetails(provider, { rows })).not.toContain("Declared integrations");
  expect(renderDetails(customer, { rows })).toContain("Files changed since import");
  expect(renderDetails(customer, { rows })).not.toContain("Declares market:api.quote");
});

test("optional intent, disabled, missing and ambiguous sources stay separate", () => {
  const customer = integrationRow(shop, "kdh1:" + "a".repeat(64));
  customer.lib!.versions[0].manifest = { ...shop, dependencies: [{ id: "market", optional: true, version: "^2.3" }] };
  const provider = integrationRow(market, marketHash);
  const missing = renderDetails(customer, { rows: [customer] });
  expect(missing).toContain("Optional · market ^2.3");
  expect(missing).toContain("No local copy");
  provider.entry!.enabled = provider.on = false;
  expect(renderDetails(customer, { rows: [customer, provider] })).toContain("Off in this profile");
  provider.entry!.enabled = provider.on = true;
  const folder = makeRow({ id: "market", lib: null, entry: null, found: {
    id: "market", kind: "kiln", path: "mods/private-folder", name: "other", version: "2.3.1", state: "loads", reason: "",
  } });
  for (const rows of [[customer, provider, folder], [folder, provider, customer]]) {
    const detail = renderDetails(customer, { rows });
    expect(detail).toContain("Multiple local sources");
    expect(detail).not.toContain("Declares market:api.quote");
    expect(detail).not.toContain("private-folder");
  }
});

test("a required remote client is never confused with an installed local interface", () => {
  const server = integrationRow(orchard, "kdh1:" + "1".repeat(64));
  const client = integrationRow(stall, "kdh1:" + "2".repeat(64));
  for (const rows of [[server], [server, client]]) {
    const panel = renderDetails(server, { rows });
    expect(panel).toContain("Required on each client · stall ^1.1");
    expect(panel).toContain("orchard:stall.prices · wire 1");
    expect(panel).toContain("stall:api.display ^1");
    expect(panel).not.toContain("No local copy");
    expect(panel).not.toContain("Profile copy · stall");
    expect(panel).not.toContain("Ready");
  }
  const clientPanel = renderDetails(client, { rows: [server, client] });
  expect(clientPanel).toContain("Client protocol · orchard:stall.prices · wire 1");
  expect(clientPanel).toContain("Needs signs ^1");
  expect(clientPanel).not.toContain("Used by orchard");
});

test("a required data pack shows the restart boundary, without exporting registry values", () => {
  const provider = integrationRow(mint, "kdh1:" + "a".repeat(64));
  const marketRow = integrationRow(market, marketHash);
  const rows = [provider, marketRow];
  const absent = renderDetails(provider, { rows });
  expect(absent).toContain("Data pack · amber ^1.0");
  expect(absent).toContain("Restart to apply changes to amber.");
  expect(absent).toContain("No local copy");
  expect(absent).not.toContain("amber:coin");
  const hash = "kdh1:" + "3".repeat(64);
  const amber = makeRow({ id: "amber", entry: { id: "amber", version: "1.2.0", enabled: true, hash },
    lib: { id: "amber", kind: "kiln", name: "Amber", versions: [makeVersion({ hash })] } });
  const installed = renderDetails(provider, { rows: [...rows, amber] });
  expect(installed).toContain("Profile copy · amber 1.2.0");
  expect(installed).toContain(hash);
  expect(installed).not.toContain("No local copy");
  expect(installed).not.toContain("No matching member declaration");
});
