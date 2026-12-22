// The update window: What's new for one mod, Update all, the questions a mod needs answered, and how it ended. Both
// looks share it. It plans when it opens (nothing is written) and writes only at its Update button.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import * as commands from "../api/commands";
import { safeExternalUrl } from "../pages/mods/details";
import { useT } from "../i18n";
import { Badge, Button, Modal, Spinner, Toggle, errorText, fmtBytes, fmtDay, toast } from "../ui";
import * as api from "./api";
import { keyOf, type Blocked, type Failed, type Group, type Outcome, type Plan, type Ready, type UpdateResult } from "./api";
import { BlockedActions } from "./BlockedActions";
import { cancelWaiting, closeWindow, goBack, openWindow, refresh, runPlan, sayResult, useModInstallStore, type Win } from "./flows";
import { blockedSentence, failedSentence, isQuestion, planReasons } from "./words";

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

export function UpdateWindow({ win, sourceMoved }: { win: UpdateWin; sourceMoved: SourceMoved }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, mods } = win;
  const single = mods?.length === 1 ? mods[0] : null;
  const [plan, setPlan] = useState<Plan | null>(win.plan ?? null);
  const [error, setError] = useState<string | null>(null);
  const [working, setWorking] = useState(false);
  const [off, setOff] = useState<ReadonlySet<string>>(new Set());
  const busy = useRef(false);

  const load = useCallback(async () => {
    setError(null);
    setPlan(null);
    try {
      await at.flush();
      setPlan(await api.plan(at.gameId, at.profile, mods, []));
    } catch (e) {
      setError(errorText(e));
    }
  }, [at, mods]);
  useEffect(() => { if (!win.plan && !win.result) void load(); }, [win, load]);

  if (win.result) return <ResultView win={win} result={win.result} />;

  const chosen = plan?.groups.filter((g) => !off.has(g.id)) ?? [];
  const count = chosen.reduce((n, g) => n + g.mods.length, 0);
  const names = plan?.groups.flatMap((g) => g.mods).find((m) => keyOf(m) === single)?.name
    ?? plan?.blocked.find((b) => keyOf(b) === single)?.name;
  const title = !mods ? t("modInstall.window.titleAll") : names ? t("modInstall.window.titleOne", { name: names }) : t("modInstall.window.title");

  const update = async () => {
    if (!plan || busy.current) return;
    busy.current = true;
    setWorking(true);
    try {
      // one mod: the window goes, its row says what happens, and a message says how it ended
      if (single) closeWindow();
      const result = await runPlan(qc, at, plan, chosen.map((g) => g.id));
      if (!result) { if (!single) setWorking(false); return; }
      // Update all names what went in and what did not; one mod only when something is left to say
      if (single) sayResult(qc, at, result, plan.keepsNone, plan);
      else openWindow({ kind: "update", at, mods, plan, result });
    } finally {
      busy.current = false;
    }
  };

  // a mod that is current, stays or was gone back from is not news here; asked about on its own, it says why
  const blocked = (plan?.blocked ?? []).filter((b) => (single ? keyOf(b) === single || !["not-newer"].includes(b.why) : !["not-newer", "stays", "undone"].includes(b.why)));
  const footer = (
    <>
      <Button variant="ghost" onClick={closeWindow}>{plan && plan.groups.length ? t("common.cancel") : t("common.close")}</Button>
      {error && <Button onClick={() => void load()}>{t("modInstall.tryAgain")}</Button>}
      {plan && plan.groups.length > 0 && (
        <Button variant="primary" data-testid="update-go" disabled={!count || working} loading={working} onClick={() => void update()}>
          {single ? t("modInstall.updateButton") : t("modInstall.updateCount", { count })}
        </Button>
      )}
    </>
  );

  return (
    <Modal open onClose={closeWindow} title={title} width={600} footer={footer}>
      <div className="k-mi" data-testid="update-window">
        {error && <p className="k-mi-bad" role="alert">{error}</p>}
        {!plan && !error && <p className="k-mi-wait"><Spinner /> {t("modInstall.window.planning")}</p>}
        {working && <p className="k-mi-wait" role="status"><Spinner /> {t("modInstall.window.working")}</p>}
        {plan && !working && (
          <>
            {plan.running && plan.groups.length > 0 && <p className="k-mi-note">{t("modInstall.ask.running")}</p>}
            {plan.serverBound && plan.groups.length > 0 && <p className="k-mi-note warn">{t("modInstall.ask.serverProfile")}</p>}
            {plan.keepsNone && plan.groups.length > 0 && <p className="k-mi-note warn">{t("modInstall.ask.keepsNone")}</p>}
            {!plan.groups.length && !blocked.length && <p>{t("modInstall.window.nothing")}</p>}
            {plan.groups.length > 0 && (
              <ul className="k-mi-list">
                {plan.groups.map((g) => (
                  <PlanGroup key={g.id} group={g} choose={!single} on={!off.has(g.id)}
                    onChange={(on) => setOff((s) => { const n = new Set(s); if (on) n.delete(g.id); else n.add(g.id); return n; })} />
                ))}
              </ul>
            )}
            {blocked.length > 0 && (
              <section className="k-mi-blocked">
                {plan.groups.length > 0 && <h3 className="k-mi-head">{t("modInstall.window.notUpdating")}</h3>}
                <ul className="k-mi-list">
                  {blocked.map((b) => (
                    <li key={keyOf(b)} className="k-mi-item" data-testid="update-blocked">
                      <p>{blockedSentence(t, b, sourceMoved(b))}</p>
                      {b.why === "needs-newer-kiln" && b.kiln === null && <p className="k-hint">{t("modInstall.noKilnYet")}</p>}
                      {b.why === "unavailable" && <p className="k-hint">{b.message}</p>}
                      <BlockedActions at={at} blocked={b} onChecked={() => openWindow({ kind: "update", at, mods })} />
                    </li>
                  ))}
                </ul>
              </section>
            )}
          </>
        )}
      </div>
    </Modal>
  );
}

function PlanGroup({ group, choose, on, onChange }: { group: Group; choose: boolean; on: boolean; onChange: (on: boolean) => void }) {
  const t = useT();
  const names = group.mods.map((m) => m.name).join(", ");
  return (
    <li className={"k-mi-item" + (choose ? " choose" : "") + (on ? "" : " off")} data-testid="update-group">
      {choose && <Toggle checked={on} onChange={onChange} aria-label={t("modInstall.window.include", { name: names })} />}
      <div className="k-mi-mods">
        {group.mods.map((m) => (
          <div key={keyOf(m)} className="k-mi-mod">
            <p className="k-mi-line">
              <strong>{m.name}</strong>
              <code className="k-mono">{m.from.version === m.version ? t("modInstall.newUploadOf", { version: m.version }) : `${m.from.version} → ${m.version}`}</code>
              {m.fit === "compatible" && <Badge tone="ok">{t("modInstall.window.fits")}</Badge>}
            </p>
            <p className="k-hint">
              {[m.size ? t("modInstall.window.size", { size: fmtBytes(m.size) }) : "",
                m.published ? t("modInstall.window.published", { date: fmtDay(m.published) }) : "",
                m.source.provider === "crucible" && m.source.packName ? t("modInstall.window.fromPack", { pack: m.source.packName }) : ""].filter(Boolean).join(" · ")}
            </p>
            {planReasons(t, m).map((r) => <p key={r} className="k-mi-note warn">{r}</p>)}
            <PageLink url={m.pageUrl}>{t("modInstall.window.changes")}</PageLink>
          </div>
        ))}
        {group.mods.length > 1 && <p className="k-mi-note">{t("modInstall.ask.together")}</p>}
      </div>
    </li>
  );
}

/** How it ended: what went in, what waits, what needs a yes, and what did not go in with what can be done about it. */
function ResultView({ win, result }: { win: UpdateWin; result: UpdateResult }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, plan } = win;
  const [busy, setBusy] = useState<string | null>(null);
  const live = useModInstallStore((s) => s.win);
  const updated = result.outcomes.filter((o): o is Extract<Outcome, { state: "updated" }> => o.state === "updated");
  const waiting = result.outcomes.filter((o): o is Extract<Outcome, { state: "waiting" }> => o.state === "waiting");
  const failed = result.outcomes.filter((o): o is Extract<Outcome, { state: "failed" }> => o.state === "failed");
  const show = (next: UpdateResult) => { if (live?.kind === "update") openWindow({ ...win, result: next }); };

  /** Plans a failed group again (with the player's yes when `confirm`) and puts its new end in place of the old one. */
  const again = async (f: Failed, confirm: boolean) => {
    const group = plan?.groups.find((g) => g.id === f.group);
    const keys = group ? group.mods.map(keyOf) : [f.group];
    setBusy(f.group);
    try {
      await at.flush();
      const fresh = await api.plan(at.gameId, at.profile, keys, confirm ? keys : []);
      // what keeps it from being updated now is said by the window itself
      if (!fresh.groups.length) { openWindow({ kind: "update", at, mods: keys, plan: fresh }); return; }
      const next = await runPlan(qc, at, fresh, null);
      if (!next) return;
      openWindow({ ...win, plan: { ...fresh, groups: [...(plan?.groups.filter((g) => !fresh.groups.some((x) => x.id === g.id)) ?? []), ...fresh.groups] },
        result: { outcomes: [...result.outcomes.filter((o) => o !== f && !(o.state === "failed" && o.group === f.group)), ...next.outcomes], asks: [...result.asks, ...next.asks] } });
    } catch (e) {
      toast.error(e, t("modInstall.failedTitle"));
    } finally {
      setBusy(null);
    }
  };

  const answer = async (ready: Ready, yes: boolean) => {
    const rest = result.asks.filter((r) => r !== ready);
    if (!yes) { show({ ...result, asks: rest }); return; }
    setBusy(ready.group);
    try {
      const outcome = await api.switchReady(at.gameId, ready);
      await refresh(qc, at.profile);
      show({ outcomes: [...result.outcomes, outcome], asks: rest });
    } catch (e) {
      toast.error(e, t("modInstall.failedTitle"));
    } finally {
      setBusy(null);
    }
  };

  const nameOfMods = (r: Ready) => {
    const planned = new Set(plan?.groups.find((g) => g.id === r.group)?.mods.map(keyOf) ?? [r.group]);
    return { name: r.mods.filter((m) => planned.has(keyOf(m))).map((m) => m.name).join(", "), others: r.mods.filter((m) => !planned.has(keyOf(m))).map((m) => `${m.name} ${m.to.version}`).join(", ") };
  };
  const done = updated.reduce((n, o) => n + o.mods.length, 0);

  return (
    <Modal open onClose={closeWindow} title={t("modInstall.window.titleResult")} width={600}
      footer={<Button variant="primary" onClick={closeWindow}>{t("common.done")}</Button>}>
      <div className="k-mi" data-testid="update-result">
        {done > 0 && (
          <section data-testid="result-updated">
            <h3 className="k-mi-head ok">{t("modInstall.result.done", { count: done })}</h3>
            <ul className="k-mi-list">
              {updated.map((o) => (
                <li key={o.group} className="k-mi-item row">
                  <div>
                    <p>{o.mods.map((m) => `${m.name} ${m.to.version}`).join(", ")}</p>
                    {[...o.notes, ...o.notActivated].map((n) => <p key={n} className="k-hint">{n}</p>)}
                  </div>
                  {o.history > 0 && !plan?.keepsNone && (
                    <Button size="s" onClick={() => void goBack(qc, at, o.history)}>{t("common.undo")}</Button>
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
            <Button size="s" onClick={() => void cancelWaiting(qc, o.profile, o.group).then(() => show({ ...result, outcomes: result.outcomes.filter((x) => x !== o) }))}>{t("common.cancel")}</Button>
          </section>
        ))}
        {result.asks.map((r) => (
          <section key={r.group} className="k-mi-item" data-testid="result-ask">
            <p>{t("modInstall.ask.brings", nameOfMods(r))}</p>
            <div className="k-mi-actions">
              <Button size="s" variant="secondary" loading={busy === r.group} onClick={() => void answer(r, true)}>{t("modInstall.result.addAndUpdate")}</Button>
              <Button size="s" variant="ghost" disabled={busy === r.group} onClick={() => void answer(r, false)}>{t("modInstall.result.notNow")}</Button>
            </div>
          </section>
        ))}
        {failed.length > 0 && (
          <section data-testid="result-failed">
            <h3 className="k-mi-head bad">{t("modInstall.result.failed", { count: failed.length })}</h3>
            <ul className="k-mi-list">
              {failed.map((f) => {
                const said = failedSentence(t, f);
                const page = plan?.groups.find((g) => g.id === f.group)?.mods.find((m) => m.pageUrl)?.pageUrl ?? null;
                const retry = ["network", "io", "permission", "internal", "conflict", "busy"].includes(f.error.code) && !isQuestion(f);
                return (
                  <li key={f.group} className="k-mi-item">
                    <p><strong>{f.names.join(", ")}</strong></p>
                    <p>{said.text}</p>
                    {said.detail && <p className="k-hint">{said.detail}</p>}
                    <div className="k-mi-actions">
                      {retry && <Button size="s" loading={busy === f.group} onClick={() => void again(f, false)}>{t("modInstall.tryAgain")}</Button>}
                      {isQuestion(f) && <Button size="s" loading={busy === f.group} onClick={() => void again(f, true)}>{t("modInstall.result.updateAnyway")}</Button>}
                      {f.api && f.kiln && (
                        <BlockedActions at={at} blocked={{ kind: "kiln", id: f.group, name: f.names.join(", "), version: null, why: "needs-newer-kiln", message: "", api: f.api, pageUrl: null, kiln: f.kiln }} />
                      )}
                      {f.error.code === "hash_mismatch" && <PageLink url={page}>{t("modInstall.openPage")}</PageLink>}
                    </div>
                  </li>
                );
              })}
            </ul>
          </section>
        )}
        {!done && !waiting.length && !failed.length && !result.asks.length && <p>{t("modInstall.window.nothing")}</p>}
      </div>
    </Modal>
  );
}
