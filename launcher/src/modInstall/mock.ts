// Mock answers for the mod_updates_* commands (browser mock mode; ../api/mock.ts registers them). Offers come from the
// mock update check (../api/mockUpdates.ts: new-items has 1.1.0 on GitHub, night-sky's answer is stale); an update puts
// the version into the mock Library and the profile, so the list, the history and Undo behave like the app's.
// A test sets a case before the page loads: `window.__kilnInstallSeed = { mods: { "kiln/x": {...} }, ... }`, or later
// through `__kilnInstallMock`: `.set(key, patch)`, `.running(on)` (off: what waited goes in, as after a game closes),
// `.calls()` (every command so far), `.note(sentence)`, `.slow(ms)` (how long each step of an update takes).
import type { KilnError, LibraryEntry, LibraryRef, ModKind, Profile } from "../api/commands";
import { mockReport } from "../api/mockUpdates";
import { compareVersions } from "../api/updates";
import type { Ask, Blocked, Change, Choices, DataState, Fit, HistoryEntry, Outcome, Plan, PlanMod, Ready, ReadyMod, Rows, Rule, Why } from "./api";
import { serverMock } from "./mockServer";

type Handler = (args: Record<string, unknown>) => unknown;
type Emit = (name: string, payload: unknown) => void;

export interface InstallMockMod {
  /** A newer version although the mock check has none. */
  offer?: string;
  name?: string;
  why?: Why;
  api?: string;
  kiln?: "game" | "launcher" | null;
  fit?: Fit;
  sharedWithServer?: boolean;
  dataTooBig?: boolean;
  /** Keys that update in one group with this one. */
  together?: string[];
  /** Ids the new version brings that the plan does not show. */
  brings?: string[];
  /** The download fails with this (`failTimes` times; every time without it). A question (`detail.reason`) fails until
   *  this very mod has a yes. */
  fail?: KilnError;
  failTimes?: number;
  /** Something to know once it is in (a game it could not be switched on in), and after Undo. */
  note?: string;
  undoNote?: string;
  data?: DataState;
  dataAlso?: string[];
  pack?: string;
  managed?: boolean;
  /** Why an automatic update waits. */
  waits?: Rule[];
  pageUrl?: string | null;
  /** What its author wrote about the new version. */
  notes?: string;
}

export interface InstallMockSeed {
  mods?: Record<string, InstallMockMod>;
  automatic?: boolean;
  /** Servers whose own switch is on. */
  servers?: string[];
  choices?: Choices["mods"];
  running?: boolean;
  serverBound?: boolean;
  keepsNone?: boolean;
  notes?: string[];
  /** What waited and went in while no window was open yet. */
  applied?: Outcome[];
}

export interface InstallMockDeps {
  startTask: (kind: string, title: string, steps: readonly string[], finish: () => unknown, stepMs?: number) => string;
  addDownload: (kind: ModKind, id: string, version: string) => string;
  /** A rented server's mods, as its host has them. */
  rentedMods: (server: string) => Record<string, unknown>[] | null;
}

const clone = <T>(x: T): T => JSON.parse(JSON.stringify(x)) as T;

export function installMockHandlers(handlers: Record<string, Handler>, emit: Emit, deps: InstallMockDeps): Record<string, Handler> {
  const seed: InstallMockSeed = (typeof window !== "undefined" && (window as unknown as { __kilnInstallSeed?: InstallMockSeed }).__kilnInstallSeed) || {};
  const mods = new Map<string, InstallMockMod>(Object.entries(seed.mods ?? {}));
  const choices: Choices = { automatic: !!seed.automatic, sharedToo: false, servers: [...(seed.servers ?? [])], mods: { ...(seed.choices ?? {}) } };
  const entries: (HistoryEntry & { created: string; auto: boolean; told: boolean })[] = [];
  let queued: Ready[] = [];
  let running = !!seed.running;
  let notes = [...(seed.notes ?? [])];
  let applied: Outcome[] = [...(seed.applied ?? [])];
  let stepMs = 120;
  const calls: { command: string; args: unknown }[] = [];
  const reject = (code: KilnError["code"], message: string): never => { throw { code, message } satisfies KilnError; };

  const profileOf = (id: string) => handlers.profile_get({ profileId: id }) as Profile;
  const library = () => handlers.library_list({}) as LibraryEntry[];
  const nameOf = (kind: ModKind, id: string) => mods.get(`${kind}/${id}`)?.name ?? library().find((e) => e.kind === kind && e.id === id)?.name ?? id;
  const inProfile = (p: Profile) => (Object.entries(p.mods) as [ModKind, Profile["mods"]["kiln"]][])
    .flatMap(([kind, list]) => (list ?? []).map((m) => ({ kind, ...m, key: `${kind}/${m.id}` })));
  type InProfile = ReturnType<typeof inProfile>[number];

  /** What a mod of the profile may do: an offer (its new version), a reason why not, or nothing. */
  const verdict = (m: InProfile): { version: string; pageUrl: string | null } | Blocked | null => {
    const over = mods.get(m.key) ?? {};
    const status = mockReport.last?.mods.find((s) => s.libraryRef.kind === m.kind && s.libraryRef.id === m.id);
    const name = nameOf(m.kind, m.id);
    const pageUrl = over.pageUrl !== undefined ? over.pageUrl : status?.pageUrl ?? (over.offer ? `https://github.com/example-org/${m.id}/releases` : null);
    const no = (why: Why, version: string | null): Blocked => ({ kind: m.kind, id: m.id, name, version, why,
      message: `${name} can't take ${version ?? "a new version"} (${why}).`, api: over.api ?? null, pageUrl, ...(why === "needs-newer-kiln" ? { kiln: over.kiln ?? null } : {}) });
    // as the engine: never a version below the one the profile has (the same number: a file uploaded again)
    const found = status && !status.stale && (status.state === "new-upload" || (status.state === "available" && !!status.candidateVersion && compareVersions(status.candidateVersion, m.version) === 1))
      ? status.candidateVersion : null;
    // a server's copy may be older than the Library's newest, which the check calls current: the engine offers that one
    const kept = (m as { onServer?: boolean }).onServer && status?.state === "current" && compareVersions(status.libraryRef.version, m.version) === 1
      ? status.libraryRef.version : null;
    const version = over.offer ?? found ?? kept;
    if (!version) {
      if (over.why) return no(over.why, null);
      return status?.source && (status.state === "unknown" || status.stale) ? no("not-checked", null) : null;
    }
    if (version === m.version && status?.state !== "new-upload") return null;
    if (choices.mods[m.key] === "stay") return no("stays", version);
    if (entries.some((e) => e.undone && e.changes.some((c) => `${c.kind}/${c.id}` === m.key && c.to.version === version))) return no("undone", version);
    if (over.pack && !over.managed) return no("pinned", version);
    if (over.why) return no(over.why, version);
    return { version, pageUrl };
  };
  const isOffer = (v: ReturnType<typeof verdict>): v is { version: string; pageUrl: string | null } => !!v && !("why" in v);

  const rows = (profile: string): Rows => {
    const p = profileOf(profile);
    const out: Rows = { offered: [], blocked: [], packs: [], goBack: [], queued: queued.filter((r) => r.profile === profile), waiting: [], choices: clone(choices),
      trouble: null, updates: 0, news: [] };
    for (const m of inProfile(p)) {
      const v = verdict(m);
      const from = { kind: m.kind, id: m.id, version: m.version, hash: m.hash };
      if (isOffer(v)) out.offered.push({ kind: m.kind, id: m.id, name: nameOf(m.kind, m.id), from, ...v });
      else if (v) out.blocked.push(v);
      const over = mods.get(m.key);
      if (over?.pack) out.packs.push({ kind: m.kind, id: m.id, pack: over.pack, managed: !!over.managed });
      const back = [...entries].reverse().find((e) => !e.undone && e.profile === profile && e.changes.some((c) => `${c.kind}/${c.id}` === m.key && c.to.version === m.version));
      const change = back?.changes.find((c) => `${c.kind}/${c.id}` === m.key);
      if (back && change) out.goBack.push({ kind: m.kind, id: m.id, history: back.id, version: change.from.version, hash: change.from.hash });
      if (choices.mods[m.key] === "automatic" && over?.waits && isOffer(v))
        out.waiting.push({ profile, kind: m.kind, id: m.id, name: nameOf(m.kind, m.id), version: v.version, rules: over.waits, blocked: null, with: null });
    }
    const mine = entries.filter((e) => e.profile === profile);
    out.updates = mine.length;
    out.news = clone(mine.filter((e) => e.auto && !e.told));
    return out;
  };

  const plan = (profile: string, keys: string[] | null, confirmed: string[]): Plan => planOf(profile, inProfile(profileOf(profile)), keys, confirmed);
  /** The same over any mods: a profile's, or a server's (./mockServer.ts). */
  const planOf = (profile: string, all: InProfile[], keys: string[] | null, confirmed: string[]): Plan => {
    const wanted = keys ? new Set(keys.flatMap((k) => [k, ...(mods.get(k)?.together ?? [])])) : null;
    const out: Plan = { profile, groups: [], blocked: [], running: running ? "mock" : null, serverBound: !!seed.serverBound, keepsNone: !!seed.keepsNone, downloadBytes: 0 };
    const grouped = new Set<string>();
    for (const m of all) {
      if (wanted && !wanted.has(m.key)) continue;
      const v = verdict(m);
      if (!isOffer(v)) { if (v) out.blocked.push(v); continue; }
      if (grouped.has(m.key)) continue;
      const together = [m, ...all.filter((x) => mods.get(m.key)?.together?.includes(x.key))];
      const planned: PlanMod[] = together.flatMap((x) => {
        const to = verdict(x);
        if (!isOffer(to)) return [];
        grouped.add(x.key);
        const over = mods.get(x.key) ?? {};
        const size = 148_000 + x.id.length * 2_100;
        out.downloadBytes += size;
        return [{ kind: x.kind, id: x.id, name: nameOf(x.kind, x.id), from: { kind: x.kind, id: x.id, version: x.version, hash: x.hash }, version: to.version,
          source: { provider: "github" }, fit: over.fit ?? "compatible", side: "both", sharedWithServer: !!over.sharedWithServer,
          published: "2026-12-18T14:00:00Z", size, dataTooBig: !!over.dataTooBig, confirmed: confirmed.includes(x.key), pageUrl: to.pageUrl, notes: over.notes ?? null }];
      });
      out.groups.push({ id: m.key, mods: planned });
    }
    return out;
  };

  /** Puts a downloaded group into the profile and writes it down. */
  const put = (ready: Ready, auto = false): Outcome => {
    const p = profileOf(ready.profile);
    const next = clone(p);
    const changes: HistoryEntry["changes"] = [];
    const added: LibraryRef[] = [];
    for (const m of ready.mods) {
      const hash = deps.addDownload(m.kind, m.id, m.to.version);
      const list = (next.mods[m.kind] ??= []);
      const at = list.findIndex((x) => x.id === m.id);
      const entry = { id: m.id, version: m.to.version, hash, enabled: at >= 0 ? list[at].enabled || m.switchOn : true };
      m.to = { ...m.to, hash: entry.hash };
      if (at >= 0) list[at] = entry; else list.push(entry);
      if (m.from) changes.push({ kind: m.kind, id: m.id, from: m.from, to: m.to }); else added.push(m.to);
    }
    handlers.profile_save({ profile: next });
    const history = entries.length + 1;
    const notActivated = ready.mods.flatMap((m) => mods.get(`${m.kind}/${m.id}`)?.note ?? []);
    entries.unshift({ id: history, at: new Date().toISOString(), profile: ready.profile, created: p.created, names: ready.mods.filter((m) => m.from).map((m) => m.name),
      changes, added, undone: false, notes: [...ready.notes, ...notActivated], auto, told: false });
    return { state: "updated", profile: ready.profile, group: ready.group, mods: clone(ready.mods), notes: ready.notes, notActivated, history };
  };

  const update = (p: Plan, groups: string[] | null) => {
    const outcomes: Outcome[] = [];
    const asks: Ask[] = [];
    for (const g of p.groups.filter((x) => !groups || groups.includes(x.id))) {
      const fails = (m: PlanMod) => {
        const o = mods.get(`${m.kind}/${m.id}`);
        return !!o?.fail && o.failTimes !== 0 && !((o.fail.detail as { reason?: string } | undefined)?.reason && m.confirmed);
      };
      const asked = g.mods.find(fails);
      const bad = asked && mods.get(`${asked.kind}/${asked.id}`);
      if (asked && bad) {
        if (bad.failTimes !== undefined) bad.failTimes -= 1;
        const detail = bad.fail!.detail as { reason?: string } | undefined;
        const error = detail?.reason ? { ...bad.fail!, detail: { ...detail, mod: `${asked.kind}/${asked.id}`, name: asked.name } } : bad.fail!;
        outcomes.push({ state: "failed", group: g.id, names: g.mods.map((m) => m.name), mods: g.mods.map((m) => `${m.kind}/${m.id}`), error, api: null });
        continue;
      }
      const ready: Ready = { profile: p.profile, created: profileOf(p.profile).created, group: g.id, notes: [],
        mods: g.mods.map((m): ReadyMod => ({ kind: m.kind, id: m.id, name: m.name, from: m.from, to: { ...m.from, version: m.version }, switchOn: false })) };
      const brings = g.mods.flatMap((m) => mods.get(`${m.kind}/${m.id}`)?.brings ?? []);
      for (const id of brings)
        ready.mods.push({ kind: "kiln", id, name: nameOf("kiln", id), from: null, to: { kind: "kiln", id, version: "1.0.0", hash: `mock:${id}` }, switchOn: false });
      if (brings.length) asks.push({ ...ready, brings: brings.map((id) => `kiln/${id}`) });
      else if (running) { queued.push(ready); outcomes.push({ state: "waiting", ...clone(ready) }); }
      else outcomes.push(put(ready));
    }
    return { outcomes, asks };
  };

  const setRunning = (on: boolean) => {
    running = on;
    if (on || !queued.length) return;
    const waiting = queued;
    queued = [];
    applied.push(...waiting.map((r) => put(r)));
    emit("kiln://mod-updates-news", null);
  };

  const server = serverMock({ handlers, choices, verdict: (m) => verdict(m), nameOf, planOf, startTask: deps.startTask, rentedMods: deps.rentedMods, addDownload: deps.addDownload });

  if (typeof window !== "undefined") {
    (window as unknown as { __kilnInstallMock?: unknown }).__kilnInstallMock = {
      set: (key: string, patch: InstallMockMod) => mods.set(key, { ...mods.get(key), ...patch }),
      running: setRunning,
      note: (s: string) => notes.push(s),
      slow: (ms: number) => { stepMs = ms; },
      calls: () => clone(calls),
      server: server.controls,
    };
  }

  const answers: Record<string, Handler> = {
    mod_updates_rows: (a) => rows(a.profile as string),
    mod_updates_plan: (a) => plan(a.profile as string, (a.mods as string[] | null) ?? null, (a.confirmed as string[]) ?? []),
    mod_updates_update: (a) => {
      const p = a.plan as Plan;
      return deps.startTask("mod_updates_update", "Updating mods", ["Downloading", "Checking the download", "Switching"], () => update(p, (a.groups as string[] | null) ?? null), stepMs);
    },
    mod_updates_switch: (a) => {
      const ready = a.ready as Ready;
      if (running) { queued.push(ready); return { state: "waiting", ...clone(ready) }; }
      return put(ready);
    },
    mod_updates_apply_queued: () => { if (running) return []; const waiting = queued; queued = []; return waiting.map((r) => put(r)); },
    mod_updates_cancel: (a) => {
      const before = queued.length;
      queued = queued.filter((r) => !(r.profile === a.profile && r.group === a.group));
      return queued.length < before;
    },
    mod_updates_history: (a) => clone(entries.filter((e) => e.profile === a.profile)),
    mod_updates_undo_preview: (a) => {
      const e = entries.find((x) => x.id === a.history) ?? reject("not_found", "This update is not in the list any more.");
      return { possible: !e.undone, whyNot: e.undone ? "This update was already undone." : null,
        leaves: e.added.map((r) => nameOf(r.kind, r.id)),
        mods: e.changes.map((c) => {
          const over = mods.get(`${c.kind}/${c.id}`) ?? {};
          return { kind: c.kind, id: c.id, name: nameOf(c.kind, c.id), from: c.from.version, to: c.to.version, settings: true, data: over.data ?? "none", dataAlso: over.dataAlso ?? [] };
        }) };
    },
    mod_updates_undo: (a) => {
      const e = entries.find((x) => x.id === a.history) ?? reject("not_found", "This update is not in the list any more.");
      if (running) reject("game_running", "Close the game to go back.");
      const next = clone(profileOf(e.profile));
      for (const c of e.changes) {
        const list = next.mods[c.kind] ?? [];
        const at = list.findIndex((x) => x.id === c.id);
        if (at >= 0) list[at] = { ...list[at], version: c.from.version, hash: c.from.hash };
      }
      for (const r of e.added) next.mods[r.kind] = (next.mods[r.kind] ?? []).filter((x) => x.id !== r.id);
      handlers.profile_save({ profile: next });
      e.undone = true;
      return { profile: e.profile, history: e.id, notes: [], notActivated: e.changes.flatMap((c) => mods.get(`${c.kind}/${c.id}`)?.undoNote ?? []), mods: e.changes.map((c) => ({ kind: c.kind, id: c.id, name: nameOf(c.kind, c.id), version: c.from.version })) };
    },
    mod_updates_settings: () => ({ choices: clone(choices), trouble: null }),
    mod_updates_set: (a) => {
      const c = a.change as Change;
      if (c.what === "mod") {
        if (c.choice === "ask") delete choices.mods[`${c.kind}/${c.id}`];
        else choices.mods[`${c.kind}/${c.id}`] = c.choice;
      } else if (c.what === "automatic") choices.automatic = c.on;
      else choices.sharedToo = c.on;
      return clone(choices);
    },
    mod_updates_told: (a) => { for (const e of entries) if ((a.ids as number[]).includes(e.id)) e.told = true; return null; },
    mod_updates_manage: (a) => {
      const key = `${a.kind as string}/${a.id as string}`;
      mods.set(key, { ...mods.get(key), managed: a.on as boolean });
      return null;
    },
    mod_updates_auto: (a) => deps.startTask("mod_updates_auto", "Updating mods by themselves", ["Looking", "Downloading", "Switching"], () => {
      const updated: Outcome[] = [];
      const profile = a.profile as string;
      if (profile && choices.automatic && !running)
        for (const g of plan(profile, null, []).groups.filter((x) => x.mods.every((m) => choices.mods[`${m.kind}/${m.id}`] === "automatic" && !mods.get(`${m.kind}/${m.id}`)?.waits))) {
          updated.push(put({ profile, created: profileOf(profile).created, group: g.id, notes: [],
            mods: g.mods.map((m) => ({ kind: m.kind, id: m.id, name: m.name, from: m.from, to: { ...m.from, version: m.version }, switchOn: false })) }, true));
        }
      return { updated, waiting: profile ? rows(profile).waiting : [], servers: server.automatic() };
    }, 120),
    mod_updates_news: () => { const news = { notes, applied }; notes = []; applied = []; return news; },
  };
  return Object.fromEntries(Object.entries({ ...answers, ...server.answers(answers) }).map(([command, f]) => [command, (args: Record<string, unknown>) => {
    calls.push({ command, args: clone(args) });
    return f(args);
  }]));
}
