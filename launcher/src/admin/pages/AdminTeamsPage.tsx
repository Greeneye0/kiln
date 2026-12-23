// /admin/teams (KILNWARDEN ONLY: owner 2026-11-29; never listed by the Kiln Launcher, see api/protect-admin.ts):
// teams with colours, members and leaders, friendly fire per team, and the server's PvP: off (the default), everywhere
// or only in arena zones, safe zones always winning. Kiln.Admin's teams_*, pvp_get and pvp_set ops; players run their
// own teams with the /team chat commands when "players may make teams" is on.
import { useState } from "react";
import { useAdminCall, useAdminQuery } from "../../api/admin";
import { t as tr, useT } from "../../i18n";
import { NeedsOp, RowActionsSpace, playerName, steamIdError, usePlayers, withAdmin } from "../common";
import { useHostOp } from "../catalog";
import { OfflineNote } from "../ConnectionBar";
import { Choice, Swatches } from "../pick/controls";
import { SteamIdPicker } from "../pick/PlayerPicker";
import { limitWords } from "../limits";
import { Badge, Banner, Button, Card, EmptyState, Field, Page, PageHeader, Table, TextInput, Toggle, confirm, toastError, toastOk } from "../ui";
import { LIMITS, PVP_MODES, nameOf, teamColor, teamProblem, type PvpMode, type PvpState, type Problem, type Team, type TeamInput } from "../api/protect-admin";

function problemText(p: Problem): string | null {
  if (!p) return null;
  switch (p.field) {
    case "name": return tr("admin.teams.nameRule", { max: p.max ?? LIMITS.nameMax });
    case "color": return tr("admin.teams.colorRule");
    case "members": return p.max ? tr("admin.teams.membersMax", { max: p.max }) : tr("admin.common.steamIdFormat");
    case "leaders": return tr("admin.teams.leadersRule");
    default: return p.field;
  }
}

const modeLabel = (m: PvpMode) => tr(`admin.teams.mode.${m}`);

function TeamsPage() {
  const t = useT();
  const teams = useAdminQuery<Team[]>("teams_list", {}, { refetchInterval: 8000 });
  const pvp = useAdminQuery<PvpState>("pvp_get", {}, { refetchInterval: 4000 });
  const [editing, setEditing] = useState<Team | "new" | null>(null);
  // a moderator's session lists teams_list and pvp_get only: the page is then read-only (Kilnwarden's KapPolicy)
  const canSet = useHostOp("teams_set");
  const canPvp = useHostOp("pvp_set");
  const list = teams.data ?? [];
  return (
    <Page>
      <PageHeader title={t("admin.teams.title")} sub={limitWords(LIMITS.teams, (max) => t("admin.teams.sub", { n: list.length, max }), () => t("admin.teams.subCount", { count: list.length }))} />
      <OfflineNote />
      <NeedsOp ops={["teams_list", "pvp_get"]} what={t("admin.teams.title")}>
        {!canSet && !canPvp ? <p className="k-hint">{t("kwDeck.readOnly")}</p> : null}
        <div className="ka-split">
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            <TeamList teams={list} error={teams.error?.message} onEdit={setEditing} />
            <PvpPlayersCard state={pvp.data} teams={list} />
          </div>
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            {editing && canSet ? <TeamForm key={editing === "new" ? "new" : editing.id} team={editing === "new" ? null : editing} teams={list} onDone={() => setEditing(null)} /> : null}
            <PvpCard state={pvp.data} />
            <CommandsCard />
          </div>
        </div>
      </NeedsOp>
    </Page>
  );
}

function TeamList({ teams, error, onEdit }: { teams: Team[]; error?: string; onEdit: (t: Team | "new") => void }) {
  const t = useT();
  const canSet = useHostOp("teams_set");
  const canRemove = useHostOp("teams_remove");
  const remove = useAdminCall<Team[]>("teams_remove", { invalidates: ["teams_list", "pvp_get", "bases_list"], onSuccess: () => toastOk(t("admin.teams.removed")), onError: (e) => toastError(e) });
  return (
    <Card title={t("admin.teams.listTitle")} sub={t("admin.teams.listSub")} actions={canSet ? <Button size="s" disabled={teams.length >= LIMITS.teams} onClick={() => onEdit("new")}>{t("admin.teams.add")}</Button> : null}>
      {error ? <div className="k-error-text">{error}</div> : null}
      <Table aria-label={t("admin.teams.listTitle")} rows={teams} rowKey={(x) => x.id} maxHeight={480} scrollX
        empty={<EmptyState title={t("admin.teams.noneTitle")} hint={t("admin.teams.noneHint")} />}
        columns={[
          { key: "n", header: t("admin.teams.name"), width: "minmax(160px, 1fr)", render: (x) => <span><span className="ka-swatch" style={{ display: "inline-block", width: 12, height: 12, borderRadius: 3, backgroundColor: teamColor(x.color) ?? undefined, marginRight: 6 }} /><b>{x.name}</b>{x.createdBy ? <span className="k-hint"> {t("admin.teams.byPlayer", { name: nameOf(x.createdBy, teams) })}</span> : null}</span>, sort: (a, b) => a.name.localeCompare(b.name) },
          { key: "m", header: t("admin.teams.members"), width: "minmax(90px, 1fr)", render: (x) => <span style={{ fontSize: 15 }}>{x.members.map((m) => nameOf(m, [x]) + (x.leaders.includes(m) ? " ★" : "")).join(", ") || <span className="k-muted">{t("admin.teams.nobody")}</span>}</span> },
          { key: "o", header: t("admin.teams.online"), width: "80px", align: "right", render: (x) => `${x.online?.length ?? 0} / ${x.members.length}` },
          { key: "f", header: t("admin.teams.friendlyFire"), width: "110px", render: (x) => (x.friendlyFire ? <Badge tone="warn">{t("admin.teams.on")}</Badge> : <Badge>{t("admin.teams.off")}</Badge>) },
          ...(canSet || canRemove ? [{
            key: "x", header: <RowActionsSpace labels={[canSet && t("admin.teams.edit"), canRemove && t("common.remove")]} />, width: "max-content", render: (x: Team) => (
              <span className="ka-row-actions">
                {canSet ? <Button size="s" variant="ghost" onClick={() => onEdit(x)}>{t("admin.teams.edit")}</Button> : null}
                {canRemove ? <Button size="s" variant="ghost" onClick={async () => {
                  if (await confirm({ title: t("admin.teams.removeTitle", { name: x.name }), body: <p>{t("admin.teams.removeBody")}</p>, ok: t("common.remove"), danger: true })) remove.mutate({ id: x.id });
                }}>{t("common.remove")}</Button> : null}
              </span>
            ),
          }] : []),
        ]} />
    </Card>
  );
}

function TeamForm({ team, teams, onDone }: { team: Team | null; teams: Team[]; onDone: () => void }) {
  const t = useT();
  const players = usePlayers();
  const [f, setF] = useState<TeamInput>(() => team
    ? { id: team.id, name: team.name, color: team.color, friendlyFire: team.friendlyFire, members: [...team.members], leaders: [...team.leaders] }
    : { name: "", color: "#3e63dd", friendlyFire: false, members: [], leaders: [] });
  const names = new Map<string, string>();
  for (const p of players) if (p.steamId) names.set(p.steamId, playerName(p));
  const save = useAdminCall<Team[]>("teams_set", { invalidates: ["teams_list", "pvp_get", "bases_list", "objects_list"], onSuccess: () => { toastOk(t("admin.teams.saved", { name: f.name.trim() })); onDone(); }, onError: (e) => toastError(e) });
  const up = (p: Partial<TeamInput>) => setF((o) => ({ ...o, ...p }));
  const members = f.members ?? [];
  const leaders = f.leaders ?? [];
  const otherTeam = (sid: string) => teams.find((x) => x.id !== team?.id && x.members.includes(sid));
  const addMember = (sid: string) => {
    const err = steamIdError(sid, true);
    if (err) return toastError({ message: err });
    if (otherTeam(sid)) return toastError({ message: t("admin.teams.inOther", { name: nameOf(sid, teams, names), team: otherTeam(sid)!.name }) });
    if (!members.includes(sid)) up({ members: [...members, sid] });
  };
  const submit = () => {
    const input = { ...f, name: f.name.trim() };
    const p = teamProblem(input);
    if (p) return toastError({ message: problemText(p) });
    save.mutate(input as unknown as Record<string, never>);
  };
  return (
    <Card title={team ? t("admin.teams.editTitle", { name: team.name }) : t("admin.teams.newTitle")} sub={t("admin.teams.formSub")}>
      <div className="k-stack">
        <Field label={t("admin.teams.name")}><TextInput value={f.name} maxLength={LIMITS.nameMax} onChange={(e) => up({ name: e.target.value })} /></Field>
        <div className="ka-inline">
          <Field label={t("admin.teams.color")}><Swatches aria-label={t("admin.teams.color")} value={f.color ?? "#3e63dd"} onChange={(color) => up({ color })} /></Field>
          <Toggle label={t("admin.teams.friendlyFire")} checked={!!f.friendlyFire} onChange={(friendlyFire) => up({ friendlyFire })} />
        </div>
        <Field label={t("admin.teams.members")} hint={t("admin.teams.membersHint")}>
          <div className="k-stack" style={{ gap: 6 }}>
            {members.length ? members.map((m) => (
              <div key={m} className="ka-inline" style={{ gap: 8 }}>
                <span style={{ minWidth: 140 }}>{nameOf(m, teams, names)} <span className="k-hint k-mono">{m}</span></span>
                <Toggle label={t("admin.teams.leader")} checked={leaders.includes(m)} onChange={(on) => up({ leaders: on ? [...leaders, m] : leaders.filter((l) => l !== m) })} />
                <Button size="s" variant="ghost" onClick={() => up({ members: members.filter((x) => x !== m), leaders: leaders.filter((x) => x !== m) })}>{t("common.remove")}</Button>
              </div>
            )) : <span className="k-hint">{t("admin.teams.nobody")}</span>}
          </div>
        </Field>
        <SteamIdPicker aria-label={t("admin.teams.addById")} placeholder={t("admin.pick.player.add")} value="" exclude={members} disabled={members.length >= LIMITS.members}
          onChange={(sid) => { if (sid) addMember(sid); }} />
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{t("common.save")}</Button>
          <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button>
        </div>
      </div>
    </Card>
  );
}

function PvpCard({ state }: { state: PvpState | undefined }) {
  const t = useT();
  const canSet = useHostOp("pvp_set");
  const set = useAdminCall<PvpState>("pvp_set", { invalidates: ["pvp_get"], onSuccess: (r) => toastOk(t("admin.teams.pvpSaved", { mode: modeLabel(r.mode) })), onError: (e) => toastError(e) });
  if (!state) return null;
  return (
    <Card title={t("admin.teams.pvpTitle")} sub={t("admin.teams.pvpSub")}>
      <div className="k-stack">
        {!state.available ? <Banner tone="warn" title={t("admin.teams.pvpUnavailable")}>{state.reason ?? ""}</Banner> : state.reason ? <Banner tone="warn" title={t("admin.teams.pvpProblem")}>{state.reason}</Banner> : null}
        <Field label={t("admin.teams.mode.label")} hint={t(`admin.teams.modeHint.${state.mode}`)}>
          <Choice aria-label={t("admin.teams.mode.label")} value={state.mode} disabled={!canSet} onChange={async (v) => {
            const mode = v as PvpMode;
            if (mode === state.mode) return;
            if (mode !== "off" && !(await confirm({ title: t("admin.teams.pvpOnTitle", { mode: modeLabel(mode) }), body: <p>{t("admin.teams.pvpOnBody")}</p>, ok: t("admin.teams.turnOn") }))) return;
            set.mutate({ mode });
          }} options={PVP_MODES.map((m) => ({ value: m, label: modeLabel(m) }))} />
        </Field>
        <Toggle label={t("admin.teams.playersMayCreate")} checked={state.playersMayCreateTeams} disabled={!canSet} onChange={(playersMayCreateTeams) => set.mutate({ playersMayCreateTeams })} />
        <p className="k-hint">{t("admin.teams.pvpHint")}</p>
        {state.status ? <p className="k-hint">{t("admin.teams.pvpStatus", { pairs: state.hostilePairs, hits: state.status.hitsMade })}</p> : null}
      </div>
    </Card>
  );
}

function PvpPlayersCard({ state, teams }: { state: PvpState | undefined; teams: Team[] }) {
  const t = useT();
  if (!state || state.mode === "off") return null;
  return (
    <Card title={t("admin.teams.nowTitle")} sub={t("admin.teams.nowSub")}>
      <Table aria-label={t("admin.teams.nowTitle")} rows={state.players} rowKey={(p) => String(p.entity)} maxHeight={320}
        empty={<EmptyState title={t("admin.teams.nowNone")} />}
        columns={[
          { key: "n", header: t("admin.teams.player"), render: (p) => <b>{p.name}</b>, sort: (a, b) => a.name.localeCompare(b.name) },
          { key: "t", header: t("admin.teams.team"), render: (p) => (p.team ? teams.find((x) => x.id === p.team)?.name ?? p.team : <span className="k-muted">{t("admin.teams.solo")}</span>) },
          { key: "w", header: t("admin.teams.where"), width: "120px", render: (p) => (p.where === "safe" ? <Badge tone="ok">{t("admin.teams.whereSafe")}</Badge> : p.where === "arena" ? <Badge tone="warn">{t("admin.teams.whereArena")}</Badge> : <Badge>{t("admin.teams.whereOpen")}</Badge>) },
          { key: "g", header: t("admin.teams.canHit"), width: "120px", render: (p) => (p.group ? <Badge tone="err">{t("admin.teams.yes")}</Badge> : <Badge>{t("admin.teams.no")}</Badge>) },
        ]} />
    </Card>
  );
}

function CommandsCard() {
  const t = useT();
  const rows: [string, string][] = [
    ["/team", t("admin.teams.cmd.show")],
    ["/team create <name>", t("admin.teams.cmd.create")],
    ["/team invite <player>", t("admin.teams.cmd.invite")],
    ["/team join <team>", t("admin.teams.cmd.join")],
    ["/team decline <team>", t("admin.teams.cmd.decline")],
    ["/team leave", t("admin.teams.cmd.leave")],
    ["/team remove <player>", t("admin.teams.cmd.remove")],
    ["/team lead <player>", t("admin.teams.cmd.lead")],
    ["/team list", t("admin.teams.cmd.list")],
  ];
  return (
    <Card title={t("admin.teams.cmdTitle")} sub={t("admin.teams.cmdSub", { minutes: LIMITS.inviteMinutes })}>
      <table className="ka-kv"><tbody>{rows.map(([c, d]) => <tr key={c}><td className="k-mono" style={{ paddingRight: 12, whiteSpace: "nowrap" }}>{c}</td><td>{d}</td></tr>)}</tbody></table>
    </Card>
  );
}

export default withAdmin(TeamsPage);
