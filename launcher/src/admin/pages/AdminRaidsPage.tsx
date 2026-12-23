// /admin/raids (KILNWARDEN ONLY: owner 2026-11-29; never listed by the Kiln Launcher, see api/creatures-admin.ts):
// enemy group templates, raids (a group sent at one of the zones or a place, now or on a schedule) and the raids
// running now. Kiln.Admin's groups_*, raids_*, raid_launch and raid_stop ops; live runs from the "raids" topic (else
// the list is polled).
import { useState } from "react";
import { useAdminCall, useAdminQuery, useHasOp } from "../../api/admin";
import { useT } from "../../i18n";
import { NeedsOp, RowActionsSpace, withAdmin } from "../common";
import { useHostOp } from "../catalog";
import { OfflineNote } from "../ConnectionBar";
import { Choice, Stepper } from "../pick/controls";
import { X } from "lucide-react";
import { Badge, Button, Card, EmptyState, Field, IconButton, Page, PageHeader, Select, Table, TextInput, Toggle, confirm, dur, toast, toastError, toastOk, useNow } from "../ui";
import { LIMITS, groupProblem, raidProblem, useAdminTopic, type Group, type GroupLine, type Raid, type RaidInput, type RaidRun, type RaidsList, type RaidsTopic } from "../api/creatures-admin";
import { useCreatureLabel } from "../pick/CreaturePicker";
import { Name } from "../pick/names";
import { limitWords } from "../limits";
import { FactorInputs, WhatInput, problemText, usePlaces } from "./AdminSpawnersPage";

interface ZoneRow { name: string }

function RaidsPage() {
  const t = useT();
  const groups = useAdminQuery<Group[]>("groups_list", {}, { staleTime: 10_000 });
  const raids = useAdminQuery<RaidsList>("raids_list", {}, { refetchInterval: 5_000 });
  const live = useAdminTopic<RaidsTopic>("raids");
  const active = live?.active ?? raids.data?.active ?? [];
  const [editGroup, setEditGroup] = useState<Group | "new" | null>(null);
  const [editRaid, setEditRaid] = useState<Raid | "new" | null>(null);
  // a moderator's session lists groups_list and raids_list only: the page is then read-only (Kilnwarden's KapPolicy)
  const canRaid = useHostOp("raids_set");
  const canGroup = useHostOp("groups_set");
  const canLaunch = useHostOp("raid_launch");
  return (
    <Page>
      <PageHeader title={t("admin.raids.title")} sub={t("admin.raids.sub", { groups: groups.data?.length ?? 0, raids: raids.data?.raids.length ?? 0, running: active.length })} />
      <OfflineNote />
      <NeedsOp ops={["groups_list", "raids_list"]} what={t("admin.raids.what_")}>
        {!canRaid && !canGroup && !canLaunch ? <p className="k-hint">{t("kwDeck.readOnly")}</p> : null}
        <div className="ka-split">
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            <ActiveCard active={active} recent={raids.data?.recent ?? []} />
            <RaidList raids={raids.data?.raids ?? []} groups={groups.data ?? []} onEdit={setEditRaid} />
            <GroupList groups={groups.data ?? []} onEdit={setEditGroup} />
          </div>
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            {editRaid && canRaid ? <RaidForm key={editRaid === "new" ? "new" : editRaid.id} raid={editRaid === "new" ? null : editRaid} groups={groups.data ?? []} onDone={() => setEditRaid(null)} /> : null}
            {editGroup && canGroup ? <GroupForm key={editGroup === "new" ? "new" : editGroup.name} group={editGroup === "new" ? null : editGroup} onDone={() => setEditGroup(null)} /> : null}
            <p className="k-hint">{t("admin.raids.footHint", { minutes: LIMITS.raidMinutes })}</p>
          </div>
        </div>
      </NeedsOp>
    </Page>
  );
}

/** Zone and place names for a raid's target (zones_list is there when Kiln.Gameplay is). */
function useTargets() {
  const hasZones = useHasOp("zones_list");
  const zones = useAdminQuery<ZoneRow[]>("zones_list", {}, { enabled: hasZones, staleTime: 15_000 });
  const places = usePlaces();
  return { zones: (zones.data ?? []).map((z) => z.name), places: (places.data ?? []).map((p) => p.name) };
}

function TargetSelect({ zone, place, onChange }: { zone: string | null; place: string | null; onChange: (v: { zone: string | null; place: string | null }) => void }) {
  const t = useT();
  const { zones, places } = useTargets();
  const value = zone ? `z:${zone}` : place ? `p:${place}` : "";
  const options = [
    { value: "", label: zones.length || places.length ? t("admin.raids.pickTarget") : t("admin.raids.noTargets") },
    ...zones.map((z) => ({ value: `z:${z}`, label: t("admin.raids.zoneOption", { name: z }) })),
    ...places.map((p) => ({ value: `p:${p}`, label: t("admin.spawners.atPlace", { name: p }) })),
  ];
  return <Select aria-label={t("admin.raids.target")} value={value} options={options}
    onChange={(v) => onChange(v.startsWith("z:") ? { zone: v.slice(2), place: null } : v.startsWith("p:") ? { zone: null, place: v.slice(2) } : { zone: null, place: null })} />;
}

function phaseBadge(r: RaidRun, t: ReturnType<typeof useT>) {
  switch (r.phase) {
    case "warning": return <Badge tone="ember">{t("admin.raids.phaseWarning")}</Badge>;
    case "spawning": return <Badge tone="info">{t("admin.raids.phaseSpawning")}</Badge>;
    case "fighting": return <Badge tone="err">{t("admin.raids.phaseFighting")}</Badge>;
    default: return <Badge>{r.endReason ?? t("admin.raids.phaseOver")}</Badge>;
  }
}

function ActiveCard({ active, recent }: { active: RaidRun[]; recent: RaidRun[] }) {
  const t = useT();
  const now = useNow(1000);
  const canStop = useHostOp("raid_stop");
  const stop = useAdminCall<RaidsList>("raid_stop", { invalidates: ["raids_list"], onSuccess: () => toastOk(t("admin.raids.stopped")), onError: (e) => toastError(e) });
  const rows = [...active, ...recent.slice(0, 5)];
  return (
    <Card title={t("admin.raids.activeTitle")} sub={t("admin.raids.activeSub", { n: active.length })}
      actions={active.length && canStop ? <Button size="s" variant="ghost" onClick={async () => {
        if (await confirm({ title: t("admin.raids.stopAllTitle"), body: <p>{t("admin.raids.stopBody")}</p>, ok: t("admin.raids.stop") })) stop.mutate({});
      }}>{t("admin.raids.stopAll")}</Button> : null}>
      <Table aria-label={t("admin.raids.activeTitle")} rows={rows} rowKey={(r) => r.run} maxHeight={300} scrollX
        empty={<EmptyState title={t("admin.raids.noneRunning")} hint={t("admin.raids.noneRunningHint")} />}
        columns={[
          { key: "n", header: t("admin.raids.name"), width: "minmax(160px, 1fr)", render: (r) => <span><b>{r.name}</b> <span className="k-hint">{r.target}</span></span> },
          { key: "p", header: t("admin.players.colState"), width: "120px", render: (r) => phaseBadge(r, t) },
          { key: "a", header: t("admin.spawners.alive"), width: "110px", align: "right", render: (r) => t("admin.raids.aliveOf", { alive: r.alive, total: r.total, killed: r.killed }) },
          {
            key: "w", header: t("admin.raids.when"), width: "130px", render: (r) =>
              r.phase === "over" ? "-" : r.phase === "warning" ? t("admin.spawners.inDur", { dur: dur((r.startsAt - now) / 1000) }) : t("admin.raids.endsIn", { dur: dur((r.endsAt - now) / 1000) }),
          },
          { key: "e", header: "", width: "100px", render: (r) => (r.error ? <Badge tone="err">{r.error}</Badge> : null) },
          ...(canStop ? [{
            key: "x", header: <RowActionsSpace labels={[t("admin.raids.stop")]} />, width: "max-content", render: (r: RaidRun) => (r.phase !== "over"
              ? <span className="ka-row-actions"><Button size="s" variant="ghost" onClick={() => stop.mutate({ id: r.run })}>{t("admin.raids.stop")}</Button></span>
              : <RowActionsSpace labels={[t("admin.raids.stop")]} />),
          }] : []),
        ]} />
    </Card>
  );
}

function RaidList({ raids, groups, onEdit }: { raids: Raid[]; groups: Group[]; onEdit: (r: Raid | "new") => void }) {
  const t = useT();
  const now = useNow(5000);
  const canSet = useHostOp("raids_set");
  const canRemove = useHostOp("raids_remove");
  const canLaunch = useHostOp("raid_launch");
  const launch = useAdminCall<RaidRun>("raid_launch", { invalidates: ["raids_list"], onSuccess: (r) => toastOk(t("admin.raids.launched", { name: r.name, n: r.total })), onError: (e) => toastError(e) });
  const remove = useAdminCall<RaidsList>("raids_remove", { invalidates: ["raids_list", "groups_list", "places_list"], onError: (e) => toastError(e) });
  return (
    <Card title={t("admin.raids.raidsTitle")} sub={t("admin.raids.raidsSub")} actions={canSet ? <Button size="s" disabled={!groups.length || raids.length >= LIMITS.raids} onClick={() => onEdit("new")}>{t("admin.raids.addRaid")}</Button> : null}>
      <Table aria-label={t("admin.raids.raidsTitle")} rows={raids} rowKey={(r) => r.id} maxHeight={360} scrollX
        empty={<EmptyState title={t("admin.raids.noRaids")} hint={groups.length ? t("admin.raids.noRaidsHint") : t("admin.raids.groupsFirst")} />}
        columns={[
          { key: "n", header: t("admin.raids.name"), width: "minmax(160px, 1fr)", render: (r) => <span><b>{r.name}</b> <span className="k-hint">{r.group} → {r.zone ?? r.place}</span></span>, sort: (a, b) => a.name.localeCompare(b.name) },
          {
            key: "s", header: t("admin.raids.schedule"), width: "190px", render: (r) =>
              !r.enabled ? <Badge>{t("admin.map.off")}</Badge>
                : r.everyMinutes == null ? <span className="k-hint">{t("admin.raids.byHand")}</span>
                  : r.waiting ? <Badge tone="info">{t("admin.raids.waiting")}</Badge>
                    : <span>{t("admin.raids.everyN", { dur: dur(r.everyMinutes * 60) })} · {r.nextAt ? t("admin.spawners.inDur", { dur: dur((r.nextAt - now) / 1000) }) : "-"}</span>,
          },
          ...(canLaunch || canSet || canRemove ? [{
            key: "x", header: <RowActionsSpace edged={canLaunch && t("admin.raids.launch")} labels={[canSet && t("admin.spawners.edit"), canRemove && t("common.remove")]} />, width: "max-content", align: "right" as const, render: (r: Raid) => (
              <span className="ka-row-actions">
                {canLaunch ? <Button size="s" disabled={!!r.running} loading={launch.isPending} onClick={async () => {
                  if (await confirm({ title: t("admin.raids.launchTitle", { name: r.name }), body: <p>{t("admin.raids.launchBody", { warn: r.warnSeconds })}</p>, ok: t("admin.raids.launch") })) launch.mutate({ id: r.id });
                }}>{t("admin.raids.launch")}</Button> : null}
                {canSet ? <Button size="s" variant="ghost" onClick={() => onEdit(r)}>{t("admin.spawners.edit")}</Button> : null}
                {canRemove ? <Button size="s" variant="ghost" onClick={async () => {
                  if (await confirm({ title: t("admin.raids.removeRaidTitle", { name: r.name }), body: <p>{t("admin.raids.removeRaidBody")}</p>, ok: t("common.remove") })) remove.mutate({ id: r.id });
                }}>{t("common.remove")}</Button> : null}
              </span>
            ),
          }] : []),
        ]} />
    </Card>
  );
}

function RaidForm({ raid, groups, onDone }: { raid: Raid | null; groups: Group[]; onDone: () => void }) {
  const t = useT();
  const [f, setF] = useState<RaidInput>(() => raid
    ? { id: raid.id, name: raid.name, group: raid.group, zone: raid.zone, place: raid.place, everyMinutes: raid.everyMinutes, onlyWhenOccupied: raid.onlyWhenOccupied, warnSeconds: raid.warnSeconds, enabled: raid.enabled }
    : { name: "", group: groups[0]?.name ?? "", zone: null, place: null, everyMinutes: null, onlyWhenOccupied: true, warnSeconds: LIMITS.warnSeconds.default, enabled: true });
  const up = (p: Partial<RaidInput>) => setF((o) => ({ ...o, ...p }));
  // a raid on a calm zone is kept, with the server's warning (its creatures leave the players inside alone): the saved
  // notice then says so and stays until it is closed
  const save = useAdminCall<RaidsList>("raids_set", { invalidates: ["raids_list"], onSuccess: (r) => {
    if (r.warning) toast.info(t("admin.raids.saved", { name: f.name }), r.warning, { ms: 0 });
    else toastOk(t("admin.raids.saved", { name: f.name }));
    onDone();
  }, onError: (e) => toastError(e) });
  const submit = () => {
    const p = raidProblem(f);
    if (p) return toastError({ message: problemText(p) });
    save.mutate(Object.fromEntries(Object.entries(f).filter(([, v]) => v != null)) as Record<string, never>);
  };
  return (
    <Card title={raid ? t("admin.raids.editRaidTitle", { name: raid.name }) : t("admin.raids.newRaidTitle")} sub={t("admin.raids.raidFormSub")}>
      <div className="k-stack">
        <Field label={t("admin.raids.name")}><TextInput value={f.name} maxLength={LIMITS.nameMax} onChange={(e) => up({ name: e.target.value })} /></Field>
        <div className="ka-inline">
          <Field label={t("admin.raids.group")}><Select value={f.group} onChange={(group) => up({ group })} options={groups.map((g) => ({ value: g.name, label: t("admin.raids.groupOption", { name: g.name, n: g.size ?? 0 }) }))} /></Field>
          <Field label={t("admin.raids.target")}><TargetSelect zone={f.zone ?? null} place={f.place ?? null} onChange={up} /></Field>
        </div>
        <Toggle label={t("admin.raids.scheduled")} checked={f.everyMinutes != null} onChange={(on) => up({ everyMinutes: on ? 60 : null })} />
        {f.everyMinutes != null ? (
          <div className="ka-inline">
            <Field label={t("admin.raids.every")} hint={limitWords(LIMITS.everyMinutes.max, (max) => t("admin.raids.everyHint", { min: LIMITS.everyMinutes.min, max }), () => t("admin.raids.everyHintMin", { min: LIMITS.everyMinutes.min }))}>
              <Stepper label={t("admin.raids.every")} value={f.everyMinutes} integer min={LIMITS.everyMinutes.min} max={LIMITS.everyMinutes.max} step={15} unit={t("admin.pick.unit.minutes")} onCommit={(v) => up({ everyMinutes: v ?? 60 })} />
            </Field>
            <Toggle label={t("admin.raids.onlyOccupied")} hint={t("admin.raids.onlyOccupiedHint")} checked={f.onlyWhenOccupied} onChange={(onlyWhenOccupied) => up({ onlyWhenOccupied })} />
          </div>
        ) : null}
        <Field label={t("admin.raids.warnS")} hint={t("admin.raids.warnHint")}><Stepper label={t("admin.raids.warn")} value={f.warnSeconds} integer min={LIMITS.warnSeconds.min} max={LIMITS.warnSeconds.max} step={5} unit={t("admin.pick.unit.seconds")} onCommit={(warnSeconds) => up({ warnSeconds: warnSeconds ?? 0 })} /></Field>
        <Toggle label={t("admin.spawners.enabled")} checked={f.enabled} onChange={(enabled) => up({ enabled })} />
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{t("common.save")}</Button>
          <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button>
        </div>
      </div>
    </Card>
  );
}

function GroupList({ groups, onEdit }: { groups: Group[]; onEdit: (g: Group | "new") => void }) {
  const t = useT();
  const canSet = useHostOp("groups_set");
  const canRemove = useHostOp("groups_remove");
  const canLaunch = useHostOp("raid_launch");
  const creature = useCreatureLabel();
  const remove = useAdminCall<Group[]>("groups_remove", { invalidates: ["groups_list"], onError: (e) => toastError(e) });
  const launch = useAdminCall<RaidRun>("raid_launch", { invalidates: ["raids_list"], onSuccess: (r) => toastOk(t("admin.raids.launched", { name: r.name, n: r.total })), onError: (e) => toastError(e) });
  const [target, setTarget] = useState<{ zone: string | null; place: string | null }>({ zone: null, place: null });
  const now = (g: Group) => {
    if (!target.zone && !target.place) return toastError({ message: problemText({ field: "target" }) });
    launch.mutate({ group: g.name, ...(target.zone ? { zone: target.zone } : { place: target.place! }) });
  };
  return (
    <Card title={t("admin.raids.groupsTitle")} sub={limitWords(LIMITS.groups, (max) => t("admin.raids.groupsSub", { n: groups.length, max }), () => t("admin.raids.groupsCount", { count: groups.length }))} actions={canSet ? <Button size="s" disabled={groups.length >= LIMITS.groups} onClick={() => onEdit("new")}>{t("admin.raids.addGroup")}</Button> : null}>
      <div className="k-stack">
        {groups.length && canLaunch ? <div className="ka-inline"><span className="k-hint">{t("admin.raids.launchAt")}</span><TargetSelect {...target} onChange={setTarget} /></div> : null}
        <Table aria-label={t("admin.raids.groupsTitle")} rows={groups} rowKey={(g) => g.name} maxHeight={320} scrollX
          empty={<EmptyState title={t("admin.raids.noGroups")} hint={t("admin.raids.noGroupsHint")} />}
          columns={[
            { key: "n", header: t("admin.raids.name"), width: "minmax(160px, 1fr)", render: (g) => <b>{g.name}</b>, sort: (a, b) => a.name.localeCompare(b.name) },
            // each line by what players call the creature (a template name only in the tooltip)
            { key: "l", header: t("admin.raids.lines"), width: "minmax(90px, 1fr)", render: (g) => <span className="k-hint" title={g.lines.map((l) => `${l.count}× ${l.what}`).join(", ")}>{g.lines.map((l, i) => <span key={i}>{i ? ", " : ""}{l.count}× <Name label={creature(l.what)} />{l.level ? ` L${l.level}` : ""}</span>)}</span> },
            { key: "s", header: t("admin.spawners.count"), width: "70px", align: "right", render: (g) => g.size ?? 0 },
            ...(canLaunch || canSet || canRemove ? [{
              key: "x", header: <RowActionsSpace edged={canLaunch && t("admin.raids.launchNow")} labels={[canSet && t("admin.spawners.edit"), canRemove && t("common.remove")]} />, width: "max-content", align: "right" as const, render: (g: Group) => (
                <span className="ka-row-actions">
                  {canLaunch ? <Button size="s" loading={launch.isPending} onClick={() => now(g)}>{t("admin.raids.launchNow")}</Button> : null}
                  {canSet ? <Button size="s" variant="ghost" onClick={() => onEdit(g)}>{t("admin.spawners.edit")}</Button> : null}
                  {canRemove ? <Button size="s" variant="ghost" onClick={() => remove.mutate({ name: g.name })}>{t("common.remove")}</Button> : null}
                </span>
              ),
            }] : []),
          ]} />
      </div>
    </Card>
  );
}

const newLine = (): GroupLine => ({ what: "", count: 3, level: null, health: null, damage: null, loot: "game" });

function GroupForm({ group, onDone }: { group: Group | null; onDone: () => void }) {
  const t = useT();
  const [name, setName] = useState(group?.name ?? "");
  const [lines, setLines] = useState<GroupLine[]>(group?.lines.map((l) => ({ ...l })) ?? [newLine()]);
  const save = useAdminCall<Group[]>("groups_set", { invalidates: ["groups_list"], onSuccess: () => { toastOk(t("admin.raids.groupSaved", { name })); onDone(); }, onError: (e) => toastError(e) });
  const upLine = (i: number, p: Partial<GroupLine>) => setLines((ls) => ls.map((l, j) => (j === i ? { ...l, ...p } : l)));
  const submit = () => {
    const g: Group = { name: name.trim(), lines };
    const p = groupProblem(g);
    if (p) return toastError({ message: problemText(p) });
    save.mutate({ name: g.name, lines: lines.map((l) => Object.fromEntries(Object.entries(l).filter(([, v]) => v != null))) } as unknown as Record<string, never>);
  };
  const lootKind = (l: GroupLine) => (l.loot === "game" || l.loot === "none" ? l.loot : "labels");
  return (
    <Card title={group ? t("admin.raids.editGroupTitle", { name: group.name }) : t("admin.raids.newGroupTitle")} sub={limitWords(LIMITS.groupLines, (max) => t("admin.raids.groupFormSub", { max }), () => undefined)}>
      <div className="k-stack">
        <Field label={t("admin.raids.name")}><TextInput value={name} maxLength={LIMITS.nameMax} onChange={(e) => setName(e.target.value)} /></Field>
        {lines.map((l, i) => (
          // a line: its number and its remove button on the head; the creature the whole width; then its numbers
          <div key={i} className="ka-line" role="group" aria-label={t("admin.raids.lineN", { n: i + 1 })}>
            <div className="ka-line-head">
              <span className="k-label">{t("admin.raids.lineN", { n: i + 1 })}</span>
              <IconButton size="s" label={t("admin.raids.removeLine", { n: i + 1 })} icon={<X aria-hidden />} disabled={lines.length <= 1} onClick={() => setLines((ls) => ls.filter((_, j) => j !== i))} />
            </div>
            <Field label={t("admin.spawners.what")}><WhatInput value={l.what} onChange={(what) => upLine(i, { what })} onStrength={(v) => upLine(i, v)} /></Field>
            <Field label={t("admin.spawners.count")}><Stepper label={t("admin.spawners.count")} value={l.count} integer min={LIMITS.count.min} max={LIMITS.count.max} onCommit={(count) => upLine(i, { count: count ?? LIMITS.count.min })} /></Field>
            <FactorInputs level={l.level ?? null} health={l.health ?? null} damage={l.damage ?? null} onChange={(v) => upLine(i, v)} />
            <div className="ka-inline">
              <Field label={t("admin.raids.loot")}>
                <Choice aria-label={t("admin.raids.loot")} value={lootKind(l)} onChange={(k) => upLine(i, { loot: k === "labels" ? "" : k })}
                  options={[{ value: "game", label: t("admin.raids.lootGame") }, { value: "none", label: t("admin.raids.lootNone") }, { value: "labels", label: t("admin.raids.lootLabels") }]} />
              </Field>
              {lootKind(l) === "labels" ? <TextInput aria-label={t("admin.raids.lootLabels")} className="k-mono" placeholder="00000000-0000-0000-0000-000000000000" value={l.loot} onChange={(e) => upLine(i, { loot: e.target.value.trim() })} style={{ width: 300 }} /> : null}
            </div>
          </div>
        ))}
        <div><Button size="s" variant="ghost" disabled={lines.length >= LIMITS.groupLines} onClick={() => setLines((ls) => [...ls, newLine()])}>{t("admin.raids.addLine")}</Button></div>
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{t("common.save")}</Button>
          <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button>
        </div>
      </div>
    </Card>
  );
}

export default withAdmin(RaidsPage);
