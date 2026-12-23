// The Combat page's Tally (KILNWARDEN ONLY, catalog.ts): per player since the last reset, the damage they dealt to
// creatures and to players, the damage they took, their kills of creatures and of players, and their deaths. Kiln.Admin
// counts them from kiln.combat's damage and death events (Ops.Tally.cs, observe only); the page reads combat_tally once
// and then follows the "tally" topic (pushed when something changed). Sort by a column's head; Reset starts counting again.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useNarrow } from "../../ui/useNarrow";
import { useAdminCall, useAdminQuery } from "../../api/admin";
import { formatLocale, useT } from "../../i18n";
import { dealt, killsPerDeath, tallyRows, tallyTotals, useTallyTopic } from "../api/stats-admin";
import type { TallyRow } from "../types";
import { Button, Card, EmptyState, NameId, Stat, Stats, Table, confirm, toastError, toastOk, whenS } from "../ui";

const fmtN = (n: number) => Number(n).toLocaleString(formatLocale() ?? "en-US");
const fmtKd = (r: TallyRow) => killsPerDeath(r).toLocaleString(formatLocale() ?? "en-US", { maximumFractionDigits: 1 });

export default function CombatTally() {
  const t = useT();
  const qc = useQueryClient();
  const narrow = useNarrow();
  const fetched = useAdminQuery<TallyRow[]>("combat_tally", {}, { staleTime: 10_000 });
  const topic = useTallyTopic();
  // after a reset the push that was there is the old table: it is dropped until the next push (the server sends one within 2 s)
  const [dropped, setDropped] = useState<typeof topic>(null);
  const live = topic && topic !== dropped ? topic : null;
  const rows = tallyRows(live, fetched.data);
  const since = live?.since ?? rows[0]?.since;
  const total = tallyTotals(rows);
  const reset = useAdminCall<TallyRow[]>("combat_tally", {
    onSuccess: (r) => {
      setDropped(topic);
      toastOk(t("kwDeck.tally.resetDone"));
      qc.setQueriesData({ predicate: (q) => q.queryKey[0] === "admin" && q.queryKey[2] === "combat_tally" }, r);
    },
    onError: (e) => toastError(e),
  });
  const askReset = async () => {
    if (!(await confirm({ title: t("kwDeck.tally.resetTitle"), body: <p>{t("kwDeck.tally.resetBody", { count: total.players })}</p>, ok: t("kwDeck.tally.reset"), danger: true }))) return;
    reset.mutate({ reset: true });
  };
  const num = (key: string, header: string, get: (r: TallyRow) => number, width = "96px") =>
    ({ key, header, width, align: "right" as const, sort: (a: TallyRow, b: TallyRow) => get(a) - get(b), render: (r: TallyRow) => <span className="k-mono">{fmtN(get(r))}</span> });
  return (
    <Card title={t("kwDeck.tally.title")} sub={since ? t("kwDeck.tally.since", { when: whenS(since) }) : t("kwDeck.tally.sub")}
      actions={<Button size="s" variant="danger" disabled={!rows.length} loading={reset.isPending} onClick={askReset}>{t("kwDeck.tally.reset")}</Button>}>
      <div className="k-stack">
        {rows.length ? (
          <Stats>
            <Stat k={t("kwDeck.tally.players")} v={fmtN(total.players)} />
            <Stat k={t("kwDeck.tally.dealtCreatures")} v={fmtN(total.dealtCreatures)} />
            <Stat k={t("kwDeck.tally.dealtPlayers")} v={fmtN(total.dealtPlayers)} />
            <Stat k={t("kwDeck.tally.kills")} v={fmtN(total.kills + total.playerKills)} s={total.playerKills ? t("kwDeck.tally.ofPlayers", { n: fmtN(total.playerKills) }) : undefined} />
            <Stat k={t("kwDeck.tally.deaths")} v={fmtN(total.deaths)} />
          </Stats>
        ) : null}
        {fetched.error && !rows.length ? <div className="k-error-text">{fetched.error.message}</div> : null}
        {/* made to fit a phone (the narrow column set): .ka-table-fit skips the admin pages' 560 px phone minimum */}
        <div className="ka-table-fit">
        <Table
          aria-label={t("kwDeck.tally.title")}
          rows={rows}
          rowKey={(r) => r.steamId}
          maxHeight={560}
          // the narrow set comes to 336 px with its gaps and padding (the player at least 90 px): a 360 px phone's table box
          columns={narrow ? [
            { key: "name", header: t("kwDeck.tally.colPlayer"), width: "minmax(90px, 1fr)", sort: (a, b) => a.name.localeCompare(b.name), render: (r) => <span className="k-ellipsis">{r.name || t("admin.players.unknown")}</span> },
            num("dealt", t("kwDeck.tally.colDealt"), dealt, "72px"),
            num("kills", t("kwDeck.tally.colKills"), (r) => r.kills + r.playerKills, "58px"),
            num("deaths", t("kwDeck.tally.colDeaths"), (r) => r.deaths, "64px"),
          ] : [
            { key: "name", header: t("kwDeck.tally.colPlayer"), width: "minmax(170px, 1fr)", sort: (a, b) => a.name.localeCompare(b.name), render: (r) => <NameId name={r.name || t("admin.players.unknown")} id={r.steamId} /> },
            num("dealt", t("kwDeck.tally.colDealt"), dealt, "84px"),
            num("dealtCreatures", t("kwDeck.tally.colDealtCreatures"), (r) => r.dealtCreatures, "104px"),
            num("dealtPlayers", t("kwDeck.tally.colDealtPlayers"), (r) => r.dealtPlayers, "92px"),
            num("taken", t("kwDeck.tally.colTaken"), (r) => r.taken, "78px"),
            num("kills", t("kwDeck.tally.colKills"), (r) => r.kills, "66px"),
            num("playerKills", t("kwDeck.tally.colPlayerKills"), (r) => r.playerKills, "104px"),
            num("deaths", t("kwDeck.tally.colDeaths"), (r) => r.deaths, "74px"),
            { key: "kd", header: t("kwDeck.tally.colKd"), width: "62px", align: "right", sort: (a, b) => killsPerDeath(a) - killsPerDeath(b), render: (r) => <span className="k-mono">{fmtKd(r)}</span> },
          ]}
          empty={<EmptyState title={t("kwDeck.tally.empty")} hint={t("kwDeck.tally.emptyHint")} />}
        />
        </div>
        <div className="k-hint">{t("kwDeck.tally.foot")}</div>
      </div>
    </Card>
  );
}
