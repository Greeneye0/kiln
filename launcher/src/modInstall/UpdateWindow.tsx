// The update window: What's new for one mod, Update all, the questions a mod needs answered, and how it ended. Both
// looks share it. It plans when it opens (nothing is written) and writes only at its Update button.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import * as commands from "../api/commands";
import { safeExternalUrl } from "../pages/mods/details";
import { useT } from "../i18n";
import { Badge, Button, Spinner, StepTrack, Toggle, errorText, fmtBytes, fmtDay, toast, useTasks } from "../ui";
import * as api from "./api";
import { keyOf, serverOf, type Ask, type Blocked, type Failed, type Group, type Outcome, type Plan } from "./api";
import { joinText, joinTitle } from "../pages/servers/serverModsModel";
import { BlockedActions } from "./BlockedActions";
import { Frame } from "./Frame";
import { cancelWaiting, cancelWork, closeWindow, goBack, notUpdated, openWindow, refresh, runPlan, sayResult, updateMany, updateNow, useModInstallStore,
  type Ended, type Win, type Work } from "./flows";
import { blockedSentence, failedSentence, isQuestion, planReasons, plainNotes, questionAbout, serverError } from "./words";

type UpdateWin = Extract<Win, { kind: "update" }>;

const openPage = (url: string) => {
  const safe = safeExternalUrl(url);
  if (safe) void commands.appOpenUrl(safe).catch((e) => toast.error(e));
};

/** A page of the mod's own source, opened in the browser. */
function PageLink({ url, children }: { url: string | null; children: ReactNode }) {
  if (!url || !safeExternalUrl(url)) return null;
  return <button type="button" className="k-link" onClick={() => openPage(url)}>{children}</button>;
}

/** Mods whose check found another place to update from: their sentence says so. */
export type SourceMoved = (b: Blocked) => boolean;

export function UpdateWindow({ win, seq, sourceMoved }: { win: UpdateWin; seq: number; sourceMoved: SourceMoved }) {
  const work = useModInstallStore((s) => s.work);
  if (win.result) return <ResultView win={win} seq={seq} result={win.result} sourceMoved={sourceMoved} />;
  if (work && !win.mods && work.at.profile === win.at.profile) return <WorkView work={work} />;
  return <PlanView win={win} sourceMoved={sourceMoved} />;
}

function PlanView({ win, sourceMoved }: { win: UpdateWin; sourceMoved: SourceMoved }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, mods } = win;
  const single = mods?.length === 1 ? mods[0] : null;
  // (what an update has to fit is the server then, not the player's game)
  const server = !!serverOf(at.profile);
  const [plan, setPlan] = useState<Plan | null>(win.plan ?? null);
  const [error, setError] = useState<string | null>(null);
  const [off, setOff] = useState<ReadonlySet<string>>(new Set());
  const pressed = useRef(false);

  const load = useCallback(async () => {
    setError(null);
    setPlan(null);
    try {
      // a profile that could not be saved is said by the list
      if (!(await at.flush())) { closeWindow(); return; }
      setPlan(await api.plan(at.gameId, at.profile, mods, []));
    } catch (e) {
      setError(errorText(serverError(t, e)));
    }
  }, [at, mods, t]);
  useEffect(() => { if (!win.plan) void load(); }, [win, load]);

  const chosen = plan?.groups.filter((g) => !off.has(g.id)) ?? [];
  const count = chosen.reduce((n, g) => n + g.mods.length, 0);
  const names = plan?.groups.flatMap((g) => g.mods).find((m) => keyOf(m) === single)?.name
    ?? plan?.blocked.find((b) => keyOf(b) === single)?.name;
  const title = !mods ? t("modInstall.window.titleAll") : names ? t("modInstall.window.titleOne", { name: names }) : t("modInstall.window.title");

  const update = () => {
    if (!plan || pressed.current) return;
    pressed.current = true;
    const groups = chosen.map((g) => g.id);
    if (mods) {
      // the window goes, the rows say what happens, and a message says how it ended
      closeWindow();
      void updateNow(qc, at, plan, groups);
    } else void updateMany(qc, at, plan, groups);
  };

  // a mod that is current, stays or was gone back from is not news here; asked about on its own, it says why
  const blocked = (plan?.blocked ?? []).filter((b) => (single ? keyOf(b) === single || !["not-newer"].includes(b.why) : !["not-newer", "stays", "undone"].includes(b.why)));
  // one line for all of a kind that needs the same: many mods of a modpack, or a check that reached nobody
  const many = (["not-checked", "pinned"] as const).map((why) => blocked.filter((b) => !single && b.why === why && !sourceMoved(b))).filter((l) => l.length > 1);
  const each = blocked.filter((b) => !many.some((l) => l.includes(b)));
  const again = () => openWindow({ kind: "update", at, mods });
  const unknown = plan?.groups.filter((g) => g.mods.some((m) => m.fit === "unknown")) ?? [];
  const unknownMods = unknown.reduce((n, g) => n + g.mods.filter((m) => m.fit === "unknown").length, 0);
  const footer = (
    <>
      <Button variant="ghost" onClick={closeWindow}>{plan && plan.groups.length ? t("common.cancel") : t("common.close")}</Button>
      {error && <Button data-deck-autofocus="" onClick={() => void load()}>{t("modInstall.tryAgain")}</Button>}
      {plan && plan.groups.length > 0 && (
        <Button variant="primary" data-testid="update-go" disabled={!count} onClick={update}>
          {single ? t("modInstall.updateButton") : t("modInstall.updateCount", { count })}
        </Button>
      )}
    </>
  );

  // (the Deck: the buttons are a long way down a long list, so X is Update all's Update too)
  const onX = !single && count ? [{ button: "x" as const, label: t("modInstall.updateCount", { count }), run: update }] : undefined;

  return (
    <Frame onClose={closeWindow} title={title} width={600} footer={footer} backLabel={plan?.groups.length ? t("common.cancel") : undefined} actions={onX}>
      <div className="k-mi" data-testid="update-window">
        {error && <p className="k-mi-bad" role="alert">{error}</p>}
        {!plan && !error && <p className="k-mi-wait" role="status"><Spinner /> {t("modInstall.window.planning")}</p>}
        {plan && (
          <>
            {plan.running && plan.groups.length > 0 && <p className="k-mi-note">{t("modInstall.ask.running")}</p>}
            {plan.live === "staged" && plan.groups.length > 0 && <p className="k-mi-note">{t("modInstall.server.planStaged")}</p>}
            {plan.serverBound && plan.groups.length > 0 && <p className="k-mi-note warn">{t("modInstall.ask.serverProfile")}</p>}
            {plan.keepsNone && plan.groups.length > 0 && <p className="k-mi-note warn">{t("modInstall.ask.keepsNone")}</p>}
            {!mods && unknownMods > 1 && (
              <p className="k-mi-note warn" data-testid="update-unknown">
                {t(server ? "modInstall.server.unknown" : "modInstall.window.unknown", { count: unknownMods })}{plan.keepsNone ? "" : ` ${t("modInstall.window.unknownBack")}`}{" "}
                <button type="button" className="k-link" disabled={unknown.every((g) => off.has(g.id))}
                  onClick={() => setOff((s) => new Set([...s, ...unknown.map((g) => g.id)]))}>{t("modInstall.window.leaveOut")}</button>
              </p>
            )}
            {!plan.groups.length && !blocked.length && <p>{t("modInstall.window.nothing")}</p>}
            {plan.groups.length > 0 && (
              <ul className="k-mi-list">
                {plan.groups.map((g) => (
                  <PlanGroup key={g.id} group={g} choose={!single} server={server} keepsNone={plan.keepsNone} on={!off.has(g.id)}
                    onChange={(on) => setOff((s) => { const n = new Set(s); if (on) n.delete(g.id); else n.add(g.id); return n; })} />
                ))}
              </ul>
            )}
            {blocked.length > 0 && (
              <section className="k-mi-blocked">
                {plan.groups.length > 0 && <h3 className="k-mi-head">{t("modInstall.window.notUpdating")}</h3>}
                <ul className="k-mi-list">
                  {each.map((b) => <BlockedItem key={keyOf(b)} at={at} blocked={b} moved={sourceMoved(b)} onChecked={again} />)}
                  {many.map((l) => (
                    <li key={l[0].why} className="k-mi-item" data-testid="update-blocked">
                      <p>{t(l[0].why === "pinned" ? "modInstall.window.pinnedMany" : "modInstall.window.notCheckedMany", { count: l.length })}</p>
                      <p className="k-hint k-mi-names" tabIndex={0}>{l.map((b) => b.name).join(", ")}</p>
                      {l[0].why === "not-checked" && <BlockedActions at={at} blocked={l[0]} all={l} onChecked={again} />}
                    </li>
                  ))}
                </ul>
              </section>
            )}
          </>
        )}
      </div>
    </Frame>
  );
}

/** Why a mod is not updated, with the one thing that can be done about it. */
function BlockedItem({ at, blocked: b, moved, onChecked }: { at: UpdateWin["at"]; blocked: Blocked; moved: boolean; onChecked?: () => void }) {
  const t = useT();
  return (
    <li className="k-mi-item" data-testid="update-blocked">
      <p>{blockedSentence(t, b, moved)}</p>
      {b.why === "needs-newer-kiln" && b.kiln === null && <p className="k-hint">{t("modInstall.noKilnYet")}</p>}
      {b.why === "unavailable" && <p className="k-hint">{b.message}</p>}
      <BlockedActions at={at} blocked={b} moved={moved} onChecked={onChecked} />
    </li>
  );
}

/** Update all while it works. Escape and "Keep going in the background" close the window alone; Cancel stops the rest. */
function WorkView({ work }: { work: Work }) {
  const t = useT();
  const task = useTasks((s) => (work.task ? s.tasks[work.task] : undefined));
  const percent = task?.progress === null || task?.progress === undefined ? undefined : Math.round(task.progress * 100);
  return (
    <Frame onClose={closeWindow} title={t("modInstall.window.titleAll")} width={600} footer={
      <>
        <Button variant="ghost" onClick={closeWindow}>{t("modInstall.window.background")}</Button>
        <Button data-testid="update-cancel" aria-disabled={work.canceling || undefined} onClick={cancelWork}>{t("common.cancel")}</Button>
      </>
    }>
      <div className="k-mi" data-testid="update-window">
        <p className="k-mi-wait" role="status"><Spinner /> {t(work.canceling ? "modInstall.window.canceling" : "modInstall.window.working")}</p>
        <StepTrack step={Math.min(2, Math.floor((task?.progress ?? 0) * 3))} label={t("modInstall.window.working")} indeterminate percent={percent} />
      </div>
    </Frame>
  );
}

/** What the author wrote about a version, as plain text: open for one mod, folded away in a list of several. */
function Notes({ notes, version, open }: { notes: string; version: string; open: boolean }) {
  const t = useT();
  const title = t("modInstall.window.notes", { version });
  const text = <div className="k-mi-notes" dir="auto" tabIndex={0} role="region" aria-label={title} data-testid="update-notes">{plainNotes(notes)}</div>;
  return open ? <div className="k-mi-notes-in">{text}</div> : <details className="k-mi-notes-in"><summary className="k-link" data-deck-focus="">{title}</summary>{text}</details>;
}

function PlanGroup({ group, choose, server, keepsNone, on, onChange }: { group: Group; choose: boolean; server: boolean; keepsNone: boolean; on: boolean; onChange: (on: boolean) => void }) {
  const t = useT();
  const names = group.mods.map((m) => m.name).join(", ");
  return (
    <li className={"k-mi-item" + (choose ? " choose" : "") + (on ? "" : " off")} data-testid="update-group">
      {choose && <Toggle checked={on} onChange={onChange} aria-label={t("modInstall.window.include", { name: names })} />}
      <div className="k-mi-mods">
        {group.mods.map((m) => (
          <div key={keyOf(m)} className="k-mi-mod">
            <p className="k-mi-line">
              <strong><bdi>{m.name}</bdi></strong>
              <code className="k-mono"><bdi>{m.from.version === m.version ? t("modInstall.newUploadOf", { version: m.version }) : `${m.from.version} → ${m.version}`}</bdi></code>
              {m.fit === "compatible" && <Badge tone="ok">{t("modInstall.window.fits")}</Badge>}
            </p>
            <p className="k-hint">
              {[m.size ? t("modInstall.window.size", { size: fmtBytes(m.size) }) : "",
                m.published ? t("modInstall.window.published", { date: fmtDay(m.published) }) : "",
                m.source.provider === "crucible" && m.source.packName ? t("modInstall.window.fromPack", { pack: m.source.packName }) : ""].filter(Boolean).join(" · ")}
            </p>
            {planReasons(t, m, server).map((r) => <p key={r} className="k-mi-note warn">{r}</p>)}
            {!choose && m.fit === "unknown" && !keepsNone && <p className="k-mi-note">{t("modInstall.ask.canGoBack", { from: m.from.version })}</p>}
            {m.notes && <Notes notes={m.notes} version={m.version} open={!choose} />}
            <PageLink url={m.pageUrl}>{t("modInstall.window.changes")}</PageLink>
          </div>
        ))}
        {group.mods.length > 1 && <p className="k-mi-note">{t("modInstall.ask.together")}</p>}
      </div>
    </li>
  );
}

type Is<S extends Outcome["state"]> = Extract<Outcome, { state: S }>;
const of = <S extends Outcome["state"]>(result: Ended, state: S) => result.outcomes.filter((o): o is Is<S> => o.state === state);
const without = (result: Ended, gone: Outcome): Ended => ({ ...result, outcomes: result.outcomes.filter((o) => o !== gone) });

/** How it ended: what went in, what waits, what needs a yes, and what did not go in with what can be done about it. One
 *  thing at a time: while one is tried again the other buttons wait. */
function ResultView({ win, seq, result, sourceMoved }: { win: UpdateWin; seq: number; result: Ended; sourceMoved: SourceMoved }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, plan } = win;
  const server = !!serverOf(at.profile);
  const [busy, setBusy] = useState<string | null>(null);
  const close = useRef<HTMLButtonElement>(null);
  /** What the player said yes to in this window, and what they were told about each mod before. */
  const agreed = useRef(new Set<string>());
  const told = useRef(new Set<string>());
  const updated = of(result, "updated"), waiting = of(result, "waiting"), failed = of(result, "failed");
  const patch = useModInstallStore((s) => s.patch);

  // the pressed button is gone with what it was for: the keyboard goes on in this window
  useEffect(() => {
    if (busy === null && document.activeElement === document.body) close.current?.focus();
  }, [busy, result]);

  const alone = async (what: string, run: () => Promise<void>) => {
    if (busy !== null) return;
    setBusy(what);
    try {
      await run();
    } catch (e) {
      toast.error(serverError(t, e), t("modInstall.failedTitle"));
    } finally {
      setBusy(null);
    }
  };

  /** Plans a failed group again (with the player's yes to the mod it asked about) and puts its new end in place of the
   *  old one. Something the player has not been told yet is said first, in a window of its own. */
  const again = (f: Is<"failed">, yes: string | null) => alone(f.group, async () => {
    if (yes) agreed.current.add(yes);
    if (!(await at.flush())) return;
    const fresh = await api.plan(at.gameId, at.profile, f.mods, [...agreed.current]);
    for (const m of plan?.groups.flatMap((g) => g.mods) ?? []) for (const r of planReasons(t, m, server)) told.current.add(r);
    if (fresh.groups.flatMap((g) => g.mods).some((m) => planReasons(t, m, server).some((r) => !told.current.has(r)))) {
      openWindow({ kind: "update", at, mods: f.mods, plan: fresh });
      return;
    }
    const mine = fresh.blocked.filter((b) => f.mods.includes(keyOf(b)) && b.why !== "not-newer");
    if (!fresh.groups.length) {
      patch(seq, (was) => ({ ...without(was, f), blocked: [...(was.blocked ?? []).filter((b) => !mine.some((x) => keyOf(x) === keyOf(b))), ...mine] }));
      return;
    }
    const next = await runPlan(qc, at, fresh, null);
    if (next === "canceled" || next === "failed") return;
    const shown = patch(seq, (was) => ({ ...without(was, f), outcomes: [...without(was, f).outcomes, ...next.outcomes], asks: [...was.asks, ...next.asks] }));
    if (!shown) sayResult(qc, at, next, fresh.keepsNone, fresh);
  });

  const answer = (ask: Ask, yes: boolean) => {
    const rest = (was: Ended): Ended => ({ ...was, asks: was.asks.filter((r) => r !== ask) });
    if (!yes) { patch(seq, rest); return; }
    void alone(ask.group, async () => {
      const outcome = await api.switchReady(at.gameId, ask);
      await refresh(qc, at.profile).catch(() => {});
      if (!patch(seq, (was) => ({ ...rest(was), outcomes: [...was.outcomes, outcome] }))) sayResult(qc, at, { outcomes: [outcome], asks: [], live: result.live }, !!plan?.keepsNone, plan);
    });
  };

  const nameOfMods = (r: Ask) => ({
    name: r.mods.filter((m) => !r.brings.includes(keyOf(m))).map((m) => m.name).join(", "),
    others: r.mods.filter((m) => r.brings.includes(keyOf(m))).map((m) => `${m.name} ${m.to.version}`).join(", "),
  });
  const pageOf = (f: Failed) => plan?.groups.flatMap((g) => g.mods).find((m) => f.mods.includes(keyOf(m)) && m.pageUrl)?.pageUrl ?? null;
  const done = updated.reduce((n, o) => n + o.mods.length, 0);
  // (a running server: it is in place and goes live at the next restart)
  const staged = result.live === "staged";
  const waits = (what: string) => busy !== null && busy !== what;

  return (
    <Frame onClose={closeWindow} title={t("modInstall.window.titleResult")} width={600}
      footer={<Button ref={close} variant="primary" onClick={closeWindow}>{t("common.done")}</Button>}>
      <div className="k-mi" data-testid="update-result">
        {done > 0 && (
          <section data-testid="result-updated">
            <h3 className="k-mi-head ok">{staged ? t("modInstall.server.live") : t("modInstall.result.done", { count: done })}</h3>
            <ul className="k-mi-list">
              {updated.map((o) => (
                <li key={o.group} className="k-mi-item row">
                  <div>
                    <p>{o.mods.map((m) => `${m.name} ${m.to.version}`).join(", ")}</p>
                    {[...o.notes, ...o.notActivated].map((n) => <p key={n} className="k-hint">{n}</p>)}
                  </div>
                  {o.history > 0 && !plan?.keepsNone && (
                    <Button size="s" loading={busy === `undo ${o.history}`} disabled={busy !== null} onClick={() => void alone(`undo ${o.history}`, async () => {
                      if (await goBack(qc, at, o.history)) patch(seq, (was) => without(was, o));
                    })}>{staged ? t("modInstall.server.takeBack") : t("common.undo")}</Button>
                  )}
                </li>
              ))}
            </ul>
          </section>
        )}
        {waiting.map((o) => (
          <section key={o.group} className="k-mi-item row" data-testid="result-waiting">
            <div>
              <p className="k-mi-head">{t("modInstall.waiting")}</p>
              <p className="k-hint">{o.mods.map((m) => `${m.name} ${m.to.version}`).join(", ")}</p>
            </div>
            <Button size="s" loading={busy === o.group} disabled={busy !== null} onClick={() => void alone(o.group, async () => {
              await cancelWaiting(qc, o.profile, o.group);
              patch(seq, (was) => without(was, o));
            })}>{t("common.cancel")}</Button>
          </section>
        ))}
        {result.asks.map((r) => (
          <section key={r.group} className="k-mi-item" data-testid="result-ask">
            {r.brings.length > 0 && <p>{t("modInstall.ask.brings", nameOfMods(r))}</p>}
            {r.joins?.map((j) => (
              <div key={j.id}>
                <p className="k-mi-head">{joinTitle(t, j.name, j.world)}</p>
                <p>{joinText(j.what, j.whatIn)}</p>
              </div>
            ))}
            <div className="k-mi-actions">
              <Button size="s" variant="secondary" data-deck-autofocus="" loading={busy === r.group} disabled={waits(r.group)} onClick={() => answer(r, true)}>{t(r.brings.length ? "modInstall.result.addAndUpdate" : "modInstall.result.updateAnyway")}</Button>
              <Button size="s" variant="ghost" disabled={busy !== null} onClick={() => answer(r, false)}>{t("modInstall.result.notNow")}</Button>
            </div>
          </section>
        ))}
        {failed.length > 0 && (
          <section data-testid="result-failed">
            <h3 className="k-mi-head bad">{t("modInstall.result.failed", { count: notUpdated(result.outcomes) })}</h3>
            <ul className="k-mi-list">
              {failed.map((f) => {
                const said = failedSentence(t, f);
                const asks = isQuestion(f);
                const retry = !asks && ["network", "hash_mismatch", "io", "permission", "internal", "conflict", "busy", "canceled"].includes(f.error.code);
                return (
                  <li key={f.group} className="k-mi-item">
                    <p><strong><bdi>{f.names.join(", ")}</bdi></strong></p>
                    <p>{said.text}</p>
                    {said.detail && <p className="k-hint">{said.detail}</p>}
                    <div className="k-mi-actions">
                      {retry && <Button size="s" data-deck-autofocus="" loading={busy === f.group} disabled={waits(f.group)} onClick={() => void again(f, null)}>{t("modInstall.tryAgain")}</Button>}
                      {asks && <Button size="s" loading={busy === f.group} disabled={waits(f.group)} onClick={() => void again(f, questionAbout(f))}>{t("modInstall.result.updateAnyway")}</Button>}
                      {f.api && f.kiln && (
                        <BlockedActions at={at} blocked={{ kind: "kiln", id: f.group, name: f.names.join(", "), version: null, why: "needs-newer-kiln", message: "", api: f.api, pageUrl: null, kiln: f.kiln }} />
                      )}
                      {f.error.code === "hash_mismatch" && <PageLink url={pageOf(f)}>{t("modInstall.openPage")}</PageLink>}
                    </div>
                  </li>
                );
              })}
            </ul>
          </section>
        )}
        {!!result.blocked?.length && (
          <section className="k-mi-blocked">
            <h3 className="k-mi-head">{t("modInstall.window.notUpdating")}</h3>
            <ul className="k-mi-list">
              {result.blocked.map((b) => <BlockedItem key={keyOf(b)} at={at} blocked={b} moved={sourceMoved(b)} onChecked={() => openWindow({ kind: "update", at, mods: [keyOf(b)] })} />)}
            </ul>
          </section>
        )}
        {!done && !waiting.length && !failed.length && !result.asks.length && !result.blocked?.length && <p>{t("modInstall.window.nothing")}</p>}
      </div>
    </Frame>
  );
}
