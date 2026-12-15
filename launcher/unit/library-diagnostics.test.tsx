import { afterEach, beforeEach, expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { BootState, LibraryEntry, LibraryReport, LibraryVersion, Profile, ProfileMod, ResolvePreview } from "../src/api/commands";
import { emptyMods } from "../src/api/kinds";
import { resetLocalesForTests, setLanguage } from "../src/i18n";
import { ModDetails } from "../src/pages/mods/ModDetails";
import { declaredLibraries } from "../src/pages/mods/details";
import { buildRows, libraryMemberIssue, type ModInputs, type ModRow } from "../src/shell/mods";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const makeVersion = (id: string, version: string, manifest: Record<string, unknown> | null = null): LibraryVersion => ({
  version, hash: hash(id + version), folder: `/private/lib/${id}/${version}`,
  imported: "2026-12-15T10:00:00Z", side: "server", clients: "none", size: 1024,
  source: { type: "file", from: "/private/downloads/secret.kiln" }, manifestId: id, manifest,
});
const makeLib = (id: string, name: string, version: string, manifest: Record<string, unknown> | null = null): LibraryEntry => ({
  kind: "kiln", id, name, versions: [makeVersion(id, version, manifest)],
});
const pm = (id: string, version = "1.0.0", enabled = true): ProfileMod => ({
  id, version, hash: hash(id + version), enabled,
});
const profile = (kiln: ProfileMod[]): Profile => ({
  format: 1, id: "p", name: "P", created: "", updated: "", generation: 3, notes: "",
  mods: { ...emptyMods(), kiln }, dropins: [], dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({
  library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x,
});

function renderDetails(row: ModRow, opts: { rows?: ModRow[]; previewWarnings?: readonly string[] } = {}): string {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ModDetails
        row={row}
        rows={opts.rows}
        previewWarnings={opts.previewWarnings}
        updateStatus={undefined}
        nexusEnabled={false}
        onClose={() => {}}
      />
    </QueryClientProvider>,
  );
}

beforeEach(() => { resetLocalesForTests(); setLanguage("en"); });
afterEach(() => { resetLocalesForTests(); });

const LOCAL_BAROMETER_MANIFEST = {
  id: "barometer", version: "1.0.0", apiVersion: "0.2.63", side: "server", gate: 1,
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

const LOCAL_WEATHERLOG_MANIFEST = {
  id: "weatherlog", version: "1.0.0", apiVersion: "0.2.63", side: "server", gate: 1,
  entryAssembly: "Weatherlog.dll",
  dependencies: { skytime: "^1" },
  libraries: {
    format: 1, binding: 1,
    provides: [{
      name: "api.last", version: "1.0.0", kind: "call", role: "authority",
      thread: "serverTick", scope: "world", effect: "query", input: "bool", output: "i64", units: "sampleTimestamp",
    }],
    uses: [{
      id: "skytime:api.sample", range: "^1", major: 1, kind: "function", role: "authority",
      thread: "serverTick", scope: "world", effect: "query", input: "i64",
      units: "sampleTimestamp", stage: "observe", sides: ["server"], capabilities: ["weatherSample"],
    }],
    observations: { "api.last": "skytime:api.sample" },
  },
};

function sampleReport(overrides: Partial<LibraryReport> = {}, memberOverrides: Partial<LibraryReport["members"][number]> = {}): LibraryReport {
  return {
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
      ...memberOverrides,
    }],
    ...overrides,
  };
}

test("distinguishes live session from stale previous start and renders side, API, counters, aliases and ordered observers", () => {
  const bootId = "a".repeat(32);
  const report = sampleReport();
  const makeLaunch = (stale: boolean) => ({
    boot: { pid: 42, written: "2026-12-15T12:00:00Z", side: "server", bootId, profile: { id: "p", generation: 3 } },
    mods: {
      format: 1, pid: 42, written: "2026-12-15T12:00:01Z", generation: 1, bootId, side: "server", api: "0.2.63",
      profile: { id: "p", generation: 3 },
      mods: [{ id: "barometer", version: "1.0.0", state: "loaded", source: "profile", library: report }],
    },
    stale, native: null,
  }) as unknown as BootState;

  const [liveRow] = buildRows(inputs({
    library: [makeLib("barometer", "Barometer", "1.0.0", LOCAL_BAROMETER_MANIFEST)],
    profile: profile([pm("barometer")]),
    launch: makeLaunch(false),
  }));
  expect(liveRow.lastLibraryLive).toBe(true);
  const liveHtml = renderDetails(liveRow);
  expect(liveHtml).toContain("Live session · server · Kiln 0.2.0-dev");
  expect(liveHtml).toContain("Running now · 1.0.0 · API 0.2.63 · gen 2");
  expect(liveHtml).toContain("7 calls · 0 refusals · Success");
  expect(liveHtml).toContain("caller barometer · executes as barometer");
  expect(liveHtml).toContain("Shared site · barometer:api.reading, skytime:api.sample");
  expect(liveHtml).toContain("cloudwatch 1.0.0");
  expect(liveHtml).toContain("1 call");
  expect(liveHtml).toContain("Disabled");
  expect(liveHtml).toContain("weatherlog 1.0.0");
  expect(liveHtml).toContain("via skytime:api.sample");
  expect(liveHtml).toContain("6 calls");
  expect(liveHtml).not.toContain("/private/");

  const [staleRow] = buildRows(inputs({
    library: [makeLib("barometer", "Barometer", "1.0.0", LOCAL_BAROMETER_MANIFEST)],
    profile: profile([pm("barometer")]),
    launch: makeLaunch(true),
  }));
  expect(staleRow.lastLibraryLive).toBe(false);
  const staleHtml = renderDetails(staleRow);
  expect(staleHtml).toContain("Last start · server · Kiln 0.2.0-dev");
  expect(staleHtml).toContain("Previous run (not running) · 1.0.0 · API 0.2.63 · gen 2");
  expect(staleHtml).not.toContain("Live session");
});

test("issue classification mirrors host rules: voluntary withdrawal is clean, partial failure/refusal warn, required beats optional", () => {
  const withdrawn = sampleReport({ owner: "firstquote" }, {
    id: "market:api.quoted", kind: "notice", direction: "uses", stage: "final",
    provider: "market", chain: ["firstquote", "market"], status: "Unbound",
    remedy: "The consumer removed its listener. No action is needed.",
    summary: "firstquote 1.0.0 uses market:api.quoted. authority/world Unbound. The consumer removed its listener. No action is needed.",
    aliases: [], order: [],
  });
  expect(libraryMemberIssue(withdrawn.members[0])).toBe(false);

  const failedRemoved = {
    ...withdrawn.members[0],
    remedy: "The removed listener failed. Correct the handler and reload its owner.",
  };
  expect(libraryMemberIssue(failedRemoved)).toBe(true);

  const partial = {
    ...withdrawn.members[0],
    status: "Ready",
    remedy: "One listener is disabled. Another is still active. Fix the handler and reload.",
  };
  expect(libraryMemberIssue(partial)).toBe(true);

  const reentry = {
    ...withdrawn.members[0],
    status: "Ready",
    remedy: "",
    lastCallRefusal: { reason: "Reentrant" as const, caller: "shop", omitted: 0, path: ["market:api.quote", "market:api.quote"] },
  };
  expect(libraryMemberIssue(reentry)).toBe(true);

  const makeBoot = (owner: string, report: LibraryReport, stale: boolean) => ({
    boot: { pid: 42, written: "2026-12-15T12:00:00Z", side: "server", bootId: "b".repeat(32) },
    mods: {
      format: 1, pid: 42, written: "2026-12-15T12:00:01Z", generation: 1, bootId: "b".repeat(32), side: "server", api: "0.2.63",
      mods: [{ id: owner, version: "1.0.0", state: "loaded", source: "profile", library: report }],
    },
    stale, native: null,
  }) as unknown as BootState;

  // Voluntary withdrawal produces NO row warning badge.
  const [fqRow] = buildRows(inputs({
    library: [makeLib("firstquote", "FirstQuote", "1.0.0")],
    profile: profile([pm("firstquote")]),
    launch: makeBoot("firstquote", withdrawn, false),
  }));
  expect(fqRow.note).toBeNull();

  // When an optional member fails before a required member, the required warning wins (and live label is used when live).
  const mixedReport: LibraryReport = {
    ...withdrawn,
    owner: "shop",
    members: [
      { ...withdrawn.members[0], id: "alpha:api.opt", optional: true, status: "MissingDependency", remedy: "Install a compatible provider and reload the integration.", summary: "optional missing" },
      { ...partial, id: "market:api.discount", optional: false, summary: "required partial disabled" },
    ],
  };
  const [shopLive] = buildRows(inputs({
    library: [makeLib("shop", "Shop", "1.0.0")],
    profile: profile([pm("shop")]),
    launch: makeBoot("shop", mixedReport, false),
  }));
  expect(shopLive.note).toMatchObject({ text: "Integration issue", tone: "warn", title: "required partial disabled" });

  const [shopStale] = buildRows(inputs({
    library: [makeLib("shop", "Shop", "1.0.0")],
    profile: profile([pm("shop")]),
    launch: makeBoot("shop", mixedReport, true),
  }));
  expect(shopStale.note).toMatchObject({ text: "Integration issue at last start", tone: "warn", title: "required partial disabled" });
});

test("static preview surfaces known community library status prefixes, refusal reason, and backed observations while excluding unrelated warnings", () => {
  const preview: ResolvePreview = {
    side: "client", native: [], withWorld: [],
    warnings: [
      "kiln mod unrelated-mod 1.0.0 is not in the library",
      "Community libraries note mentioning unverified third-party files",
      "Community library runtime unverified. Select an installed bundle with matching host and API files, enable mods.community_libraries in kiln.json and restart.",
    ],
    kiln: {
      order: [],
      rejected: [{
        id: "weatherlog", dir: "weatherlog", state: "failed",
        reason: "Unavailable: weatherlog 1.0.0 needs library format 1 binding 1. Verify the target runtime before loading.",
      }],
    },
  };
  const [row] = buildRows(inputs({
    library: [makeLib("weatherlog", "Weatherlog", "1.0.0", LOCAL_WEATHERLOG_MANIFEST)],
    profile: profile([pm("weatherlog")]),
    preview,
  }));
  expect(row.previewReason).toContain("needs library format 1 binding 1");
  expect(declaredLibraries(row).find(d => d.id === "weatherlog:api.last")?.observation).toBe("skytime:api.sample");

  const html = renderDetails(row, { rows: [row], previewWarnings: preview.warnings });
  expect(html).toContain("Declared integrations");
  expect(html).toContain("class=\"k-tone-warn\" data-testid=\"mod-library-preview-notice\"");
  expect(html).toContain("enable mods.community_libraries in kiln.json and restart");
  expect(html).toContain("needs library format 1 binding 1");
  expect(html).toContain("Backed by observation skytime:api.sample");
  expect(html).not.toContain("unrelated-mod");
  expect(html).not.toContain("mentioning unverified third-party files");
  expect(html).not.toContain("Live session");
  expect(html).not.toContain("Last start");
  expect(html).not.toContain("/private/");

  const matchedHtml = renderDetails(row, {
    rows: [row],
    previewWarnings: [
      "native mod unrelated-native: skipped",
      "Community libraries have a matching installation. This is a static preview. Check the running host for live status.",
    ],
  });
  expect(matchedHtml).toContain("<p data-testid=\"mod-library-preview-notice\">Community libraries have a matching installation. This is a static preview. Check the running host for live status.</p>");
  expect(matchedHtml).not.toContain("unrelated-native");
});
