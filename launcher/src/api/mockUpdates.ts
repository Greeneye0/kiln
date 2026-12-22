// Mock answers for updates_check (browser mock mode; src/api/mock.ts registers them). Three fixture mods of the mock
// Library show the three cases of the guided check:
//   new-items     its manifest names example-org/new-items on GitHub: 1.1.0 is published (update available)
//   big-stacks    no source at all (unsupported), like every other Library mod
//   night-sky     a GitHub source that was "up to date" two days ago: stale, so shown as unknown, never as up to date
// and the mod the mock Nexus catalog installed (weather-plus) follows mockNexus.ts's state.
// Tests and the console: `__kilnUpdatesMock.calls()` (every request so far), `.githubRequests()` (how many times a
// GitHub source was asked online), `.offline(true)` (the provider is not reachable: an online check answers like an
// offline one, with reason network), `.set(id, patch)`, `.crucible(id, offer | null)` (a Crucible pack offers a newer
// version of a mod with no source of its own; off by default, so no other test sees one; its install is refused with
// `conflict` until acceptAuthors as crucible::mod_updates refuses it: `otherAuthors` (reason authors), `noAuthors`
// (unknown), else a pack not installed (`pack.installed`, false by default: not-installed)), `.crucibleInstalls()`
// (the install requests so far), `.source(kind, id, repo, published?, answeredMsAgo?)` (0.2.0-dev.33.2: a GitHub source for
// a Library mod, as its manifest names one, with the version published there and when a check last asked it; a mod a
// server's Mods page shows, so the server's update marks read the same result as the main list's).
import type { KilnError, LibraryEntry } from "./commands";
import type { InstalledCatalogMod } from "./nexus";
import { NEXUS_MOCK_ENABLED } from "./mockNexus";
import type { CheckReport, CrucibleInstallRequest, CrucibleSource, CrucibleTrustReason, ModUpdateStatus, SourceChange, UpdateSourceInfo, UpdatesRequest, UpdatesSpec } from "./updates";
import { compareVersions } from "./updates";

type Handler = (args: Record<string, unknown>) => unknown;
type Emit = (name: string, payload: unknown) => void;

const iso = (ms: number) => new Date(ms).toISOString().replace(/\.\d+Z$/, "Z");

/** A pack's offer for the mock (`__kilnUpdatesMock.crucible`). */
export interface MockCrucibleOffer { version: string; pack?: Partial<CrucibleSource>; otherAuthors?: boolean; noAuthors?: boolean }

/** The second yes a mock install needs (kiln_manage::crucible::mod_updates::TrustReason, same order), with the lists. */
function secondYes(o: MockCrucibleOffer): { installed: string[] | null; candidate: string[] | null; reason: CrucibleTrustReason } | null {
  if (o.otherAuthors) return { installed: ["ember"], candidate: ["mallory"], reason: "authors" };
  if (o.noAuthors) return { installed: ["ember"], candidate: null, reason: "unknown" };
  if (!o.pack?.installed) return { installed: ["ember"], candidate: ["ember"], reason: "not-installed" };
  return null;
}

/** What mock.ts lends: its task runner and its Library import (a Crucible install puts a version into the Library). */
export interface UpdatesMockDeps {
  startTask: (kind: string, title: string, steps: readonly string[], finish: () => unknown, stepMs?: number) => string;
  importPaths: (paths: string[]) => { imported: { kind: string; id: string; version: string; hash: string }[]; existing: { kind: string; id: string; version: string; hash: string }[] };
}

const SHA = "5e".repeat(32);

/** The last check's answer, as the backend keeps it: what installing updates reads (../modInstall/mock.ts). */
export const mockReport: { last: CheckReport | null } = { last: null };

export function updatesMockHandlers(handlers: Record<string, Handler>, emit: Emit, deps?: UpdatesMockDeps): Record<string, Handler> {
  const calls: UpdatesRequest[] = [];
  const offers = new Map<string, MockCrucibleOffer>();
  const crucibleInstalls: CrucibleInstallRequest[] = [];
  let unreachable = false;
  let githubRequests = 0;
  // the accepted source per mod, and what a check last saw there
  const sources = new Map<string, { spec: UpdatesSpec; origin: UpdateSourceInfo["origin"] }>([
    ["kiln/new-items", { spec: { provider: "github", repository: "example-org/new-items" }, origin: "manifest" }],
    ["kiln/night-sky", { spec: { provider: "github", repository: "example-org/night-sky" }, origin: "manifest" }],
  ]);
  const published = new Map<string, string>([["example-org/new-items", "1.1.0"], ["example-org/night-sky", "0.9.0"]]);
  const lastAnswer = new Map<string, number>([["kiln/new-items", Date.now() - 3_600_000], ["kiln/night-sky", Date.now() - 2 * 86_400_000]]);
  const patches = new Map<string, Partial<ModUpdateStatus>>();
  const reject = (code: KilnError["code"], message: string): never => { throw { code, message } satisfies KilnError; };
  const dest = (s: UpdatesSpec) => (s.provider === "github" ? s.repository : `enshrouded/${s.modId}/${s.fileChainId}`);

  const change = (c: SourceChange) => {
    const key = `${c.kind}/${c.id}`;
    if (c.action === "unmap") { if (sources.get(key)?.origin === "manual") sources.delete(key); return; }
    if (c.action === "confirm") return;
    const spec = c.spec;
    if (spec.provider === "github" ? !/^[A-Za-z0-9_.-]{1,100}\/[A-Za-z0-9_.-]{1,100}$/.test(spec.repository) : !(spec.modId > 0 && /^[A-Za-z0-9_-]{1,32}$/.test(spec.fileChainId)))
      reject("invalid_argument", "That is not an update source: 'repository' must be owner/repo.");
    const old = sources.get(key);
    if (old && dest(old.spec).toLowerCase() !== dest(spec).toLowerCase() && !c.confirm)
      reject("conflict", `${c.id} is checked against ${dest(old.spec)} (${old.spec.provider}). Confirm the change to ${dest(spec)} (${spec.provider}) to use the new source.`);
    sources.set(key, { spec, origin: "manual" });
    lastAnswer.delete(key);
  };

  const status = (e: LibraryEntry, online: boolean, now: number): ModUpdateStatus => {
    const key = `${e.kind}/${e.id}`;
    const v = e.versions[0];
    const base: ModUpdateStatus = {
      libraryRef: { kind: e.kind, id: e.id, version: v?.version ?? "0.0.0", hash: v?.hash ?? "" }, name: e.name, source: null, installedVersion: v?.version ?? "0.0.0",
      candidateVersion: null, candidateIdentity: null, state: "unsupported", compatibility: "unknown", coverage: "incomplete", checkedAt: null, stale: false, reason: null, pageUrl: null,
    };
    // a build with Nexus Mods off asks nothing of it (the real NexusProvider has no catalog there)
    const nexus = ((NEXUS_MOCK_ENABLED ? handlers.nexus_installed?.({}) as InstalledCatalogMod[] | undefined : undefined) ?? []).find((i) => i.refs.some((r) => r.kind === e.kind && r.id === e.id));
    const src = sources.get(key);
    let s = base;
    if (src?.spec.provider === "github") {
      const repo = src.spec.repository;
      if (online) { githubRequests += 1; lastAnswer.set(key, now); }
      const at = lastAnswer.get(key);
      const newest = published.get(repo.toLowerCase());
      s = { ...base, source: { provider: "github", destination: repo, origin: src.origin, authenticated: false, spec: src.spec }, pageUrl: `https://github.com/${repo}/releases`, state: "unknown", reason: "not_checked" };
      if (at !== undefined && !newest) s = { ...s, reason: "not_found", checkedAt: iso(at), coverage: "complete" };
      else if (at !== undefined && newest) {
        // by precedence, as the backend compares (0.2.10 is above 0.2.9); the release's own zip imported is "current"
        // (the backend matches the archive's digest with the one GitHub lists), a copy above it too
        const order = compareVersions(newest, s.installedVersion);
        const newer = order === 1;
        s = { ...s, candidateVersion: newest, candidateIdentity: { releaseId: "9001", tag: `v${newest}`, assetId: null, assetName: null, artifactSha256: null, fileVersionId: null },
          coverage: "complete", checkedAt: iso(at), pageUrl: `https://github.com/${repo}/releases/tag/v${newest}`,
          ...(newer ? { state: "available" as const, reason: null } : order === null ? { state: "unknown" as const, reason: "non_semver" as const } : { state: "current" as const, reason: null }) };
        // an answer older than a day is stale: an update seen then stays, anything else is unknown
        if (now - at > 86_400_000 || (!online && unreachable)) s = { ...s, stale: true, ...(newer ? { reason: "network" as const } : { state: "unknown" as const, reason: "network" as const }) };
      } else if (!online) s = { ...s, reason: unreachable ? "network" : "not_checked" };
    } else if (nexus) {
      const i = nexus.info;
      s = { ...base, source: { provider: "nexus", destination: `enshrouded/${nexus.modId}/${nexus.fileId}`, origin: "receipt", authenticated: true }, installedVersion: nexus.version,
        candidateVersion: i.latestVersion, candidateIdentity: i.latestGsid ? { releaseId: null, tag: null, assetId: null, assetName: null, artifactSha256: null, fileVersionId: i.latestGsid } : null,
        state: i.updateAvailable ? "available" : i.latestVersion ? "current" : "unknown", reason: i.latestVersion ? null : "network", coverage: "complete", checkedAt: iso(now - 600_000),
        pageUrl: `https://www.nexusmods.com/enshrouded/mods/${nexus.modId}?tab=files`, name: nexus.name };
    } else if (!src && offers.has(key) && (online || lastAnswer.has(`crucible:${key}`))) {
      // a Crucible pack's newer version of a mod with no source of its own (crucible::mod_updates): found online, then
      // remembered; a version that is not higher is no candidate
      const o = offers.get(key)!;
      if (online) lastAnswer.set(`crucible:${key}`, now);
      if (compareVersions(o.version, base.installedVersion) === 1) {
        const crucible: CrucibleSource = { packId: "pck_ember", packName: "Ember run", versionId: "pv_ember2", packVersion: "1.0.1", creator: "Emberfox",
          credit: { author: "Ember", source: "https://example.com/mods" }, installed: false, size: 48_213, ...o.pack };
        s = { ...base, source: { provider: "crucible", destination: crucible.packName, origin: "crucible", authenticated: false, crucible }, state: "available",
          candidateVersion: o.version, candidateIdentity: { releaseId: crucible.versionId, tag: null, assetId: null, assetName: e.name, artifactSha256: SHA, fileVersionId: null },
          checkedAt: iso(lastAnswer.get(`crucible:${key}`)!), pageUrl: "https://frostdev.io/kiln/crucible/p/H7QK3MZP" };
      }
    } else if (src?.spec.provider === "nexus") {
      // a Nexus Mods file the catalog did not install: not checked (nexus.rs); in a build with Nexus Mods off its
      // provider is not there, and the mod is disabled with its source kept (coordinator.rs)
      const source = { provider: "nexus" as const, destination: dest(src.spec), origin: src.origin, authenticated: false, spec: src.spec };
      s = NEXUS_MOCK_ENABLED
        ? { ...base, source, state: "unknown", reason: "not_checked", pageUrl: `https://www.nexusmods.com/enshrouded/mods/${src.spec.modId}` }
        : { ...base, source, state: "disabled" };
    }
    return { ...s, ...(patches.get(e.id) ?? {}) };
  };

  if (typeof window !== "undefined") {
    (window as unknown as { __kilnUpdatesMock?: unknown }).__kilnUpdatesMock = {
      calls: () => JSON.parse(JSON.stringify(calls)),
      githubRequests: () => githubRequests,
      offline: (on: boolean) => { unreachable = on; },
      set: (id: string, patch: Partial<ModUpdateStatus>) => { patches.set(id, patch); },
      publish: (repo: string, version: string) => { published.set(repo.toLowerCase(), version); },
      crucible: (id: string, offer: MockCrucibleOffer | null) => { if (offer) offers.set(`kiln/${id}`, offer); else offers.delete(`kiln/${id}`); },
      crucibleInstalls: () => JSON.parse(JSON.stringify(crucibleInstalls)),
      source: (kind: string, id: string, repo: string, version?: string, answeredMsAgo: number | null = 3_600_000) => {
        sources.set(`${kind}/${id}`, { spec: { provider: "github", repository: repo }, origin: "manifest" });
        if (version) published.set(repo.toLowerCase(), version);
        if (answeredMsAgo === null) lastAnswer.delete(`${kind}/${id}`); else lastAnswer.set(`${kind}/${id}`, Date.now() - answeredMsAgo);
      },
    };
  }

  return {
    updates_check: (a) => {
      const req = ((a.request ?? {}) as UpdatesRequest);
      calls.push(JSON.parse(JSON.stringify(req)));
      if (req.source) change(req.source);
      const now = Date.now();
      // a provider the request does not name answers from what is remembered
      const online = !req.offline && !unreachable && (!req.providers || req.providers.includes("github"));
      const library = (handlers.library_list({}) as LibraryEntry[]);
      const report: CheckReport = { format: 1, checkedAt: iso(now), offline: !!req.offline, mods: library.map((e) => status(e, online && (!req.mods || req.mods.includes(`${e.kind}/${e.id}`)), now)) };
      mockReport.last = report;
      emit("kiln://mod-updates", JSON.parse(JSON.stringify(report)));
      return report;
    },
    updates_crucible_install: (a) => {
      const req = a.request as CrucibleInstallRequest;
      crucibleInstalls.push(JSON.parse(JSON.stringify(req)));
      const o = offers.get(`${req.kind}/${req.id}`);
      if (!o || req.sha256 !== SHA) reject("not_found", "This pack no longer carries that version of the mod. Check for updates again.");
      const lib = (handlers.library_list({}) as LibraryEntry[]).find((e) => e.kind === req.kind && e.id === req.id);
      const from = { kind: req.kind, id: req.id, version: lib?.versions[0]?.version ?? "0.0.0", hash: lib?.versions[0]?.hash ?? "" };
      if (!deps) reject("unsupported", "No mock task runner.");
      return deps!.startTask("updates_crucible_install", `Installing ${req.id} from a Crucible pack`, ["Reading the pack", "Downloading", "Checking the mod"], () => {
        const ask = secondYes(o!);
        if (ask && !req.acceptAuthors)
          throw { code: "conflict", message: `${req.id} ${o!.version} from this pack needs your second yes (${ask.reason}). Install it only if you trust the pack.`,
            detail: ask } satisfies KilnError;
        const r = deps!.importPaths([`/mock/crucible/cache/${req.id}-${o!.version}.zip`]);
        const ref = [...r.imported, ...r.existing].find((x) => x.id === req.id) ?? { ...from, version: o!.version };
        return { from, libraryRef: ref, imported: r.imported.length > 0, downloaded: 48_213, authorsChanged: !!(o!.otherAuthors || o!.noAuthors) };
      }, 200);
    },
  };
}
