import { useMutation, useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { useGame, useGameStatus, useLaunchState, usePoll } from "../api/hooks";
import { useLanguage, useT } from "../i18n";
import { Banner, Button, Card, EmptyState, Page, PageHeader, Skeleton, StatusPill, Toggle, WellInput, errorText } from "../ui";
import { readRegistryReport, registryReplayOpt, registryReplayOptIns, registryRollback, type RegistryRollback } from "./api";
import { parseRegistryReport, reportFreshness, type RegistryField, type RegistryRefusal, type RegistryReplayRow, type RegistryReport } from "./report";
import { CapabilityConflictsCard } from "./CapabilityConflictsCard";
import { capabilityConflicts } from "./capabilityConflicts";
import "./registry.css";

export default function RegistryConflictsPage() {
  const t = useT();
  const { game, loading, error } = useGame();
  const title = t("registry.title");
  if (loading) return <Page><PageHeader title={title} /><Skeleton /></Page>;
  if (error) return <Page><PageHeader title={title} /><EmptyState title={t("registry.gameUnavailable")} hint={errorText(error)} /></Page>;
  if (!game) return <Page><PageHeader title={title} /><EmptyState title={t("registry.noGame")} hint={t("registry.noGameHint")} /></Page>;
  return <RegistryFor key={game.id} gameId={game.id} />;
}

function RegistryFor({ gameId }: { gameId: string }) {
  const t = useT();
  const language = useLanguage();
  const status = useGameStatus(gameId);
  // launch_state pairs capabilities with the running game. Registry edits have their own, independent report.
  const launch = useLaunchState(gameId);
  // A failed refresh leaves the last success cached, including while React Query retries.
  const caps = launch.isSuccess && !launch.failureCount && !launch.data.stale ? launch.data.capabilities : null;
  // the parser's labels are in the current language: a language change parses again
  const query = useQuery({ queryKey: ["registry_report_read", gameId, language], retry: false, refetchInterval: usePoll(10_000), queryFn: async () => {
    const text = await readRegistryReport(gameId);
    return text === null ? null : parseRegistryReport(text);
  } });
  const [filter, setFilter] = useState("");
  // the raw-id view (owner 11-29): rows show their entries' ids instead of their names
  const [ids, setIds] = useState(false);
  const r = query.data;
  const stale = r ? reportFreshness(r.written, status.data) : null;
  // the search finds a row by its entry's name or its id, whichever the row shows
  const fields = r?.fields.filter(f => `${f.registry} ${f.id} ${f.name} ${f.field} ${f.winner} ${f.writers.map(w => w.owner).join(" ")}`.toLowerCase().includes(filter.toLowerCase())) ?? [];
  return <Page className="registry-conflicts">
    <PageHeader title={t("registry.title")} sub={t("registry.sub")}
      actions={<>
        <Toggle checked={ids} onChange={setIds} label={t("registry.showIds")} />
        <Button loading={query.isFetching} onClick={() => { void query.refetch(); void status.refetch(); void launch.refetch(); }}>{t("registry.refresh")}</Button>
      </>} />
    <CapabilityConflictsCard rows={capabilityConflicts(caps)} written={caps?.written} />
    {query.isLoading ? <Skeleton /> : query.error ? <EmptyState title={t("registry.unavailable")} hint={errorText(query.error)} />
      : !r ? <EmptyState title={t("registry.missing")} hint={t("registry.missingHint")} />
      : <>
        {stale && <Banner tone="warn" title={t("registry.stale")}>{t("registry.staleBody", { reason: stale })}</Banner>}
        <Card title={t("registry.snapshot")} sub={t("registry.snapshotSub", { time: new Date(r.written).toLocaleString(language), generation: r.generation, phase: r.phase })}>
          <p>{t("registry.baseOrigin", { origin: r.baseOrigin })}</p><p>{t("registry.archiveWriter", { writer: r.baseWriter })}</p>
          {r.journal && <p className="registry-journal" data-menu-copy={r.journal}>{r.journal}</p>}
          {!r.verified && <Banner tone="warn" title={t("registry.unverified")}>{t("registry.unverifiedBody")}</Banner>}
          <p className="registry-hint">{t("registry.certaintyHint")}</p>
        </Card>
        {r.replay.length > 0 && <RegistryReplayCard gameId={gameId} rows={r.replay} />}
        <RegistryPlanCard gameId={gameId} snapshot={`${r.written}#${r.generation}`} />
        {(r.omitted > 0 || r.writersOmitted > 0) && <Banner tone="warn" title={t("registry.partial")}>
          {r.omitted > 0 && `${t("registry.partialRows", { count: r.omitted })} `}
          {r.writersOmitted > 0 && `${t("registry.partialWriters", { count: r.writersOmitted })} `}
          {t("registry.partialBody")}</Banner>}
        {r.restart.total > 0 && <Card title={t("registry.restart")} sub={t("registry.restartSub")}>
          <Banner tone="warn" title={t("registry.restartCount", { count: r.restart.total })}>
            {r.restart.total > r.restart.rows.length ? t("registry.restartOmitted", { count: r.restart.total - r.restart.rows.length }) : t("registry.restartHint")}
          </Banner>
          <Rows rows={r.restart.rows} empty={t("registry.noRefused")} render={(x, i) => <article key={i} className="registry-line" data-testid="registry-restart-row">
            <strong>{x.owner}</strong>{x.field && <div className="k-mono"><RefusalPlace x={x} ids={ids} /></div>}<p>{x.reason}</p>
          </article>} />
        </Card>}
        {r.empty ? <EmptyState title={t("registry.empty")} hint={t("registry.emptyHint")} /> : <>
          <Card title={t("registry.refused")} sub={t("registry.refusedSub")}>
            <Rows rows={r.refused} empty={t("registry.noRefused")} render={(x, i) => <article key={i} className="registry-line">
              <strong>{x.owner}</strong> · {x.stage}{x.field && <div className="k-mono"><RefusalPlace x={x} ids={ids} /></div>}<p>{x.reason}</p>
            </article>} />
          </Card>
          <Card title={t("registry.conflicts")} sub={t("registry.conflictsSub")}>
            <Rows rows={r.conflicts} empty={t("registry.noConflicts")} render={(x, i) => <article key={i} className="registry-line">
              <div className="registry-line-head"><strong>{x.name && !ids ? <>{x.registry} · <EntryName id={x.id} name={x.name} /> · {x.place}</> : x.field}</strong>
                <StatusPill tone={x.certain ? "ok" : "warn"}>{x.certainty}</StatusPill></div>
              <p>{t("registry.conflictLine", { kind: x.kind, winner: x.winner, loser: x.loser })}</p><p>{x.text}</p>
              {x.rawMap && <p className="k-mono k-tone-warn">{t("registry.rawMapConflict", { key: x.rawMap })}</p>}
            </article>} />
          </Card>
          <Card title={t("registry.fields")} sub={t("registry.fieldsSub")}>
            <WellInput label={t("registry.filter")} value={filter} onChange={e => setFilter(e.target.value.slice(0, 256))} onClear={() => setFilter("")} />
            <Rows key={filter} rows={fields} empty={filter ? t("registry.noMatch") : t("registry.noFields")} render={x => <FieldChain key={x.key} field={x} ids={ids} />} />
          </Card>
          {r.entries.length > 0 && <Card title={t("registry.entries")}><Rows rows={r.entries} empty={t("registry.noEntries")} render={(x, i) => <article key={i} className="registry-line">
            <p>{x.kind} · {x.registry} · <EntryName id={x.id} name={ids ? "" : x.name} />{x.state && ` · ${x.state}`}</p>
            {(x.owner || x.source) && <p className="k-mono">{[x.owner, x.source].filter(Boolean).join(" · ")}</p>}
            {x.reason && <p>{x.reason}</p>}
          </article>} /></Card>}
        </>}
        <GateCards r={r} ids={ids} />
      </>}
  </Page>;
}

function Rows<T>({ rows, render, empty }: { rows: T[]; render: (row: T, index: number) => ReactNode; empty: string }) {
  const t = useT();
  const [page, setPage] = useState(0);
  const pages = Math.max(1, Math.ceil(rows.length / 25));
  const current = Math.min(page, pages - 1);
  if (!rows.length) return <EmptyState title={empty} />;
  return <>
    {rows.slice(current * 25, (current + 1) * 25).map((row, i) => render(row, current * 25 + i))}
    {pages > 1 && <div className="registry-paging"><Button size="s" disabled={current === 0} onClick={() => setPage(current - 1)}>{t("registry.previous")}</Button>
      <span>{t("registry.page", { page: current + 1, pages, count: rows.length })}</span>
      <Button size="s" disabled={current + 1 >= pages} onClick={() => setPage(current + 1)}>{t("registry.next")}</Button></div>}
  </>;
}

/** An entry as a row shows it (owner 11-29, 10:20 pm): its name, the id only on a hover; the id itself when the report gives
 * no name (an older Kiln) or the page shows ids. Never an id line under the name. */
function EntryName({ id, name }: { id: string; name: string }) {
  return name ? <span className="registry-name" data-menu-copy={id} title={id} data-testid="registry-name">{name}</span> : <span data-menu-copy={id}>{id}</span>;
}

/** A refused edit's place: registry, the entry's name and the field; as the report writes it without a name. */
function RefusalPlace({ x, ids }: { x: RegistryRefusal; ids: boolean }) {
  if (!x.name || ids) return <>{x.field}</>;
  return <>{x.registry && `${x.registry} · `}<EntryName id={x.id} name={x.name} />{x.place && ` · ${x.place}`}</>;
}

function FieldChain({ field: f, ids }: { field: RegistryField; ids: boolean }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  return <details className="registry-field" onToggle={e => setOpen(e.currentTarget.open)}>
    <summary><strong>{f.registry} · <EntryName id={f.id} name={ids ? "" : f.name} /> · {f.field}</strong><span>{t("registry.summary", { winner: f.winner, result: f.result })}{f.writersOmitted > 0 && ` · ${t("registry.summaryOmitted", { count: f.writersOmitted })}`}</span></summary>
    {open && <div className="registry-chain">
      <p>{t("registry.applies", { applies: f.applies, origin: f.baseOrigin })}</p><p className="k-mono">{t("registry.baseValue", { value: f.base })}</p>
      {f.mixed && <p className="k-tone-warn" data-testid="registry-mixed">{t("registry.mixedField")}</p>}
      {f.writersOmitted > 0 && <p className="k-tone-warn">{t("registry.writersOmitted", { count: f.writersOmitted })}</p>}
      <ol>{f.writers.map((w, i) => <li key={i}>
        <div className="registry-line-head"><strong>{w.owner}</strong><StatusPill tone={w.certain ? "ok" : "warn"}>{w.certainty}</StatusPill></div>
        <p>{w.kind}{w.stage && ` · ${w.stage}`} · {w.generation}</p>{w.stacked && <p className="k-mono" data-testid="registry-stacked">{w.stacked}</p>}{w.element && <p className="k-mono">{t("registry.element", { element: w.element })}</p>}{w.rawMap && <p className="k-mono k-tone-warn">{t("registry.rawMapWriter", { key: w.rawMap })}</p>}<p className="k-mono">{t("registry.operation", { operation: w.operation })}</p><p className="k-mono">{t("registry.after", { value: w.value })}</p>
      </li>)}</ol>
      {!f.writers.length && <p>{t("registry.noWriters")}</p>}
      {f.formulaInputs && <p className="k-mono">{t("registry.formula", { inputs: f.formulaInputs })}</p>}
      <p><strong>{t("registry.winner", { winner: f.winner })}</strong> · {t("registry.result")} <span className="k-mono">{f.result}</span></p>
    </div>}
  </details>;
}

/** The Gate's sections (DESIGN 7.3, since 0.2.0-dev.32 round 3), after the definitions: live values and removed mods' values,
 * events and actions, raw memory, other loaders, then the assets and the declared registries. */
function GateCards({ r, ids }: { r: RegistryReport; ids: boolean }) {
  const t = useT();
  const language = useLanguage();
  const g = r.gate;
  const lines = (rows: string[], testid?: string) => rows.map((x, i) => <p key={i} className="registry-hint" data-testid={testid}>{x}</p>);
  return <>
    {r.gateUnreadable && <Banner tone="warn" title={t("registry.gate.unreadable")} />}
    {g && <Card title={t("registry.gate.liveTitle")} sub={t("registry.gate.liveSub")} data-testid="registry-live">
      <p>{t("registry.gate.liveSummary", { holds: g.holds, mods: g.holdMods, once: g.once, time: g.read ? new Date(g.read).toLocaleString(language) : "-" })}</p>
      {!g.holdsEnabled && <Banner tone="warn" title={t("registry.gate.holdsOff")} />}
      {g.omitted > 0 && <p className="k-tone-warn" data-testid="registry-gate-omitted">{t("registry.partialRows", { count: g.omitted })}</p>}
      {g.worlds.map((w, i) => <p key={i} className="k-mono registry-hint">{w}</p>)}
      <Rows rows={g.live} empty={t("registry.gate.liveNone")} render={x => <article key={x.key} className="registry-line" data-testid="registry-live-row">
        <strong>{x.place}</strong><p className="registry-hint">{x.detail}</p>
        {x.writers.map((w, i) => <p key={i}><strong>{w.who}</strong> · {w.text}</p>)}
      </article>} />
      <h3>{t("registry.gate.removalsTitle")}</h3>
      <Rows rows={g.removals} empty={t("registry.gate.removalsNone")} render={(x, i) => <article key={i} className="registry-line" data-testid="registry-removal">
        <p>{x.text}</p>{x.detail && <p className="registry-hint">{x.detail}</p>}{x.who && <p className="registry-hint">{x.who}</p>}
      </article>} />
    </Card>}
    {g && <Card title={t("registry.gate.eventsTitle")} sub={t("registry.gate.eventsSub")} data-testid="registry-events">
      <Rows rows={g.events} empty={t("registry.gate.eventsNone")} render={(x, i) => <article key={i} className="registry-line">
        <strong>{x.title}</strong>{lines(x.writers)}
      </article>} />
    </Card>}
    {g && <Card title={t("registry.gate.rawTitle")} sub={t("registry.gate.rawSub")} data-testid="registry-raw">
      <Rows rows={g.raw} empty={t("registry.gate.rawNone")} render={(x, i) => <article key={i} className="registry-line">
        <p>{x.text}</p>{x.covered && <p className="registry-hint">{x.covered}</p>}{x.outcome && <p className="registry-hint">{x.outcome}</p>}
      </article>} />
    </Card>}
    {g && <Card title={t("registry.gate.loadersTitle")} sub={t("registry.gate.loadersSub")} data-testid="registry-loaders">
      <Rows rows={g.loaders} empty={t("registry.gate.loadersNone")} render={(x, i) => <article key={i} className="registry-line">
        <p>{x.text}</p>{x.ownCode && <p className="registry-hint">{t("registry.gate.ownCode")}</p>}{x.detail && <p className="registry-hint">{x.detail}</p>}
      </article>} />
    </Card>}
    {r.gameFunctions && (r.gameFunctions.conflicts.length > 0 || r.gameFunctions.functions.length > 0 || r.gameFunctions.hooked > 0) && <Card title={t("registry.gate.gameFunctionsTitle")} sub={t("registry.gate.gameFunctionsSub")} data-testid="registry-game-functions">
      <p>{t("registry.gate.gameFunctionsSummary", { registered: r.gameFunctions.registered, hooked: r.gameFunctions.hooked, subscribers: r.gameFunctions.subscribers, conflicts: r.gameFunctions.conflictsCount })}</p>
      {r.gameFunctions.omitted > 0 && <p className="k-tone-warn" data-testid="registry-game-functions-omitted">{t("registry.partialRows", { count: r.gameFunctions.omitted })}</p>}
      <Rows rows={r.gameFunctions.conflicts} empty={t("registry.gate.gameFunctionsNoConflicts")} render={(x, i) => <article key={i} className="registry-line" data-testid="registry-game-function-conflict">
        <div className="registry-line-head">
          <strong><EntryName id={x.id} name={ids ? "" : x.name} /></strong>
          <StatusPill tone="warn">{x.kind === "override" ? t("registry.gate.gameFunctionsKindOverride") : x.kind}</StatusPill>
        </div>
        <p>{t("registry.gate.gameFunctionsConflictLine", { winner: x.winner, losers: x.losers.join(", ") })}</p>
      </article>} />
    </Card>}
    {(r.assets.length > 0 || r.assetConflicts.length > 0) && <Card title={t("registry.gate.assetsTitle")} sub={t("registry.gate.assetsSub")} data-testid="registry-assets">
      {lines(r.assetConflicts)}
      <Rows rows={r.assets} empty={t("registry.gate.assetsNone")} render={(x, i) => <article key={i} className="registry-line">
        <p>{x.text}</p>{lines(x.layers)}
      </article>} />
    </Card>}
    {r.declared.length > 0 && <Card title={t("registry.gate.declaredTitle")} sub={t("registry.gate.declaredSub")} data-testid="registry-declared">
      <Rows rows={r.declared} empty={t("registry.gate.declaredTitle")} render={(x, i) => <article key={i} className="registry-line">
        <p>{x.text}</p>{x.refused.map((why, k) => <p key={k} className="k-tone-warn">{t("registry.gate.declaredRefused", { reason: why })}</p>)}
      </article>} />
    </Card>}
  </>;
}

const short = (hash: string | null | undefined) => (hash ?? "").slice(0, 12);
function planValue(v: unknown, none: string): string {
  if (v === null || v === undefined) return none;
  const text = typeof v === "string" ? v : JSON.stringify(v);
  return text.length > 200 ? `${text.slice(0, 200)}…` : text;
}

/** The registry stage's plans (kiln_manage::registry_plan) and a rollback to the previous (last good) one: the dry run's
 * changes are shown before anything is written; Clear removes a waiting request. Saves are never touched. `snapshot`: the
 * report's write time and generation, so a new report (a new start: its generation starts again at 1) reads the plans
 * again. */
function RegistryPlanCard({ gameId, snapshot }: { gameId: string; snapshot: string }) {
  const t = useT();
  const status = useQuery({ queryKey: ["registry_rollback", gameId, snapshot], retry: false,
    queryFn: () => registryRollback(gameId, { clear: false, dryRun: true }) });
  const [confirm, setConfirm] = useState<"rollback" | "clear" | null>(null);
  const [done, setDone] = useState<RegistryRollback | null>(null);
  const act = useMutation({
    mutationFn: (clear: boolean) => registryRollback(gameId, { clear, dryRun: false }),
    onSuccess: (answer) => { setDone(answer); setConfirm(null); void status.refetch(); },
  });
  const s = status.data;
  const rb = s?.rollback ?? null;
  return <Card title={t("registry.plan.title")} sub={t("registry.plan.sub")} data-testid="registry-plan"
    actions={<>
      <Button size="s" disabled={!s || !!s.blocked || act.isPending} onClick={() => { setDone(null); setConfirm("rollback"); }}>{t("registry.plan.rollback")}</Button>
      <Button size="s" disabled={!s?.pending || act.isPending} onClick={() => { setDone(null); setConfirm("clear"); }}>{t("registry.plan.clear")}</Button>
    </>}>
    {status.isLoading ? <Skeleton /> : status.error ? <Banner tone="warn" title={t("registry.plan.unavailable")}>{errorText(status.error)}</Banner> : s && <>
      <p>{t("registry.plan.current", { plan: short(s.plan) || t("registry.plan.none") })}</p>
      <p>{t("registry.plan.previous", { plan: short(s.previous) || t("registry.plan.none") })}</p>
      <p>{rb ? t("registry.plan.lastRollback", { state: String(rb.state ?? "?"), plan: short(typeof rb.plan === "string" ? rb.plan : ""),
        reason: typeof rb.reason === "string" ? rb.reason : "" }) : t("registry.plan.noLastRollback")}</p>
      <p>{s.pending ? t("registry.plan.pending", { plan: short(s.pending.plan), requested: s.pending.requested, by: s.pending.by }) : t("registry.plan.noPending")}</p>
      {s.blocked && <p className="registry-hint">{s.blocked}</p>}
    </>}
    {confirm === "rollback" && s && !s.blocked && <Banner tone="warn" title={t("registry.plan.dryRun", { plan: short(s.target?.hash), count: s.changes.length })}
      actions={<>
        <Button size="s" variant="primary" loading={act.isPending} onClick={() => act.mutate(false)}>{t("registry.plan.confirmRollback")}</Button>
        <Button size="s" onClick={() => setConfirm(null)}>{t("registry.plan.cancel")}</Button>
      </>}>
      <p>{t("registry.plan.targetMods", { mods: s.target?.mods.length ? s.target.mods.map(m => `${m.id} ${m.version}`).join(", ") : t("registry.plan.noMods") })}</p>
      {s.changesUnknown ? <p>{t("registry.plan.changesUnknown", { why: s.changesUnknown })}</p>
        : s.changes.length === 0 ? <p>{t("registry.plan.noChanges")}</p>
        : <ul className="registry-plan-changes">{s.changes.slice(0, 50).map(c => <li key={c.field} className="k-mono" data-testid="registry-plan-change">
            {t("registry.plan.change", { field: c.field, from: planValue(c.from, t("registry.plan.noEdit")), to: planValue(c.to, t("registry.plan.noEdit")) })}
          </li>)}</ul>}
      {s.changes.length > 50 && <p>{t("registry.plan.moreChanges", { count: s.changes.length - 50 })}</p>}
      <p>{t("registry.plan.runningKeeps")}</p>
      <p className="registry-hint">{t("registry.plan.refusedWhole")}</p>
    </Banner>}
    {confirm === "clear" && s?.pending && <Banner tone="info" title={t("registry.plan.clearTitle", { plan: short(s.pending.plan) })}
      actions={<>
        <Button size="s" variant="primary" loading={act.isPending} onClick={() => act.mutate(true)}>{t("registry.plan.confirmClear")}</Button>
        <Button size="s" onClick={() => setConfirm(null)}>{t("registry.plan.cancel")}</Button>
      </>}>{t("registry.plan.clearBody")}</Banner>}
    {act.error && <Banner tone="warn" title={t("registry.plan.failed")}>{errorText(act.error)}</Banner>}
    {done && <Banner tone="ok" title={done.cleared !== null ? (done.cleared ? t("registry.plan.cleared") : t("registry.plan.nothingToClear"))
      : t("registry.plan.requested", { plan: short(done.pending?.plan ?? done.target?.hash) })}>{t("registry.plan.savesUntouched")}</Banner>}
  </Card>;
}

/** Effect replay (owner decision D6, opt-in per package): what the last start did with each ShroudForge and EML package, and
 * a toggle per package that writes the opt-in file `kilnctl registry replay --opt-in|--opt-out` writes. Kiln records every
 * package's effect by default; an opted-in one is replayed from that record after a game update when its Lua no longer runs.
 * The toggle shows the file as it is now (the next start reads it), the rows what the last start read. */
function RegistryReplayCard({ gameId, rows }: { gameId: string; rows: RegistryReplayRow[] }) {
  const t = useT();
  const file = useQuery({ queryKey: ["registry_replay_opt_ins", gameId], retry: false, queryFn: () => registryReplayOptIns(gameId) });
  const [saved, setSaved] = useState(false);
  // the choice shows at once; the file's answer replaces it (an error puts the file's value back)
  const [chosen, setChosen] = useState<Record<string, boolean>>({});
  const opt = useMutation({
    mutationFn: ({ who, on }: { who: string; on: boolean }) => registryReplayOpt(gameId, who, on),
    onSuccess: () => { setSaved(true); void file.refetch(); },
    onError: (_e, { who }) => setChosen(c => { const { [who]: _, ...rest } = c; return rest; }),
  });
  return <Card title={t("registry.replay.title")} sub={t("registry.replay.sub")} data-testid="registry-replay-card">
    {file.error && <Banner tone="warn" title={t("registry.replay.unavailable")}>{errorText(file.error)}</Banner>}
    {opt.error && <Banner tone="warn" title={t("registry.replay.notSaved")}>{errorText(opt.error)}</Banner>}
    {saved && !opt.error && <p className="registry-hint" data-testid="registry-replay-saved">{t("registry.replay.saved")}</p>}
    <Rows rows={rows} empty={t("registry.replay.none")} render={(x, i) => <article key={i} className="registry-line">
      <p className="registry-journal" data-menu-copy={x.line} data-testid="registry-replay">{x.line}</p>
      {x.who && <Toggle checked={chosen[x.who] ?? (file.data ? file.data[x.who] === true : x.optIn)} disabled={!file.data || opt.isPending}
        onChange={on => { setSaved(false); setChosen(c => ({ ...c, [x.who]: on })); opt.mutate({ who: x.who, on }); }} label={t("registry.replay.toggle")}
        aria-label={t("registry.replay.toggleFor", { who: x.who })} />}
    </article>} />
  </Card>;
}
