// /admin/spawners (KILNWARDEN ONLY: owner 2026-11-29; never listed by the Kiln Launcher, see api/creatures-admin.ts):
// persistent spawners (a spot that keeps N creatures alive while a player is near), the places they and raids use,
// and "Summon now" with level, health and damage. Kiln.Admin's spawners_*, places_* and creature_spawn ops; the live
// status comes from the "spawners" topic (else the list is polled).
import { useState } from "react";
import { useAdminCall, useAdminQuery, useHasOp, type AdminPlayer } from "../../api/admin";
import { t as tr, useT } from "../../i18n";
import { CoordInputs, NeedsOp, RowActionsSpace, coordText, parseCoords, playerName, PlayerSelect, usePlayers, withAdmin, type CoordText } from "../common";
import { useHostOp } from "../catalog";
import { OfflineNote } from "../ConnectionBar";
import { Stepper } from "../pick/controls";
import { CreaturePicker, useCreatureLabel, type CreatureStrength } from "../pick/CreaturePicker";
import { Name } from "../pick/names";
import { isRealLimit } from "../limits";
import { Badge, Button, Card, EmptyState, Field, Page, PageHeader, Select, Table, TextInput, Toggle, confirm, dur, fmtPos, toastError, toastOk, useNow } from "../ui";
import {
  LIMITS, nameProblem, spawnerProblem, useAdminTopic, withLive,
  type CreatureSpawnResult, type Place, type Problem, type Spawner, type SpawnerInput, type SpawnersTopic,
} from "../api/creatures-admin";

/** A check's message in the current language. */
export function problemText(p: Problem): string | null {
  if (!p) return null;
  // a count with no Kiln-side limit (its max the Int32 or Float64 ceiling) reads "Count: 1 or more", not "1 to 2147483647"
  if (p.min != null && isRealLimit(p.max)) return tr("admin.spawners.outOfRange", { field: fieldLabel(p.field), min: p.min, max: p.max });
  if (p.field === "name" || p.field === "place" || p.field === "group") return tr("admin.spawners.nameRule", { field: fieldLabel(p.field), max: p.max ?? LIMITS.nameMax });
  if (p.above != null) return tr("admin.spawners.above", { field: fieldLabel(p.field), min: p.above });
  if (p.min != null) return tr("admin.spawners.atLeast", { field: fieldLabel(p.field), min: p.min });
  return tr("admin.spawners.fieldMissing", { field: fieldLabel(p.field) });
}

function fieldLabel(f: string): string {
  switch (f) {
    case "name": return tr("admin.spawners.name");
    case "what": return tr("admin.spawners.what");
    case "where": return tr("admin.spawners.where");
    case "place": return tr("admin.spawners.place");
    case "group": return tr("admin.raids.group");
    case "count": return tr("admin.spawners.count");
    case "level": return tr("admin.spawners.level");
    case "health": return tr("admin.spawners.health");
    case "damage": return tr("admin.spawners.damage");
    case "respawnSeconds": return tr("admin.spawners.respawn");
    case "radius": return tr("admin.spawners.radius");
    case "spread": return tr("admin.spawners.spread");
    case "lines": return tr("admin.raids.lines");
    case "loot": return tr("admin.raids.loot");
    case "target": return tr("admin.raids.target");
    case "everyMinutes": return tr("admin.raids.every");
    case "warnSeconds": return tr("admin.raids.warn");
    default: return f;
  }
}

// ---------------------------------------------------------------- shared pickers (the raids page uses them too)

/** The creature of a spawner, a summon or a group line: the shared picker over the server's catalog, stored by template
 *  name or variant id (pick/CreaturePicker.tsx; the plain text box where the server has no catalog). `onStrength`: the
 *  form's level, health and damage, which a host's creature browser (AdminHost.creatureBrowse) may set with the creature. */
export function WhatInput({ value, onChange, onStrength, id }: { value: string; onChange: (v: string) => void; onStrength?: (v: CreatureStrength) => void; id?: string }) {
  const t = useT();
  return <CreaturePicker id={id} aria-label={t("admin.spawners.what")} value={value} onChange={(what) => onChange(what)} onStrength={onStrength} />;
}

/** Where: a place, a player's position now, or typed coordinates. */
export function useWhereChoice(players: AdminPlayer[], places: Place[], opts: { players?: boolean } = {}) {
  const t = useT();
  const [mode, setMode] = useState<string>("");
  const [coords, setCoords] = useState<CoordText>(coordText(null));
  const first = opts.players !== false && players[0] ? `p:${players[0].entity}` : places[0] ? `pl:${places[0].name}` : "coords";
  const at = mode || first;
  const options = [
    ...(opts.players !== false ? players.map((p) => ({ value: `p:${p.entity}`, label: t("admin.items.atPlayer", { name: playerName(p) }) })) : []),
    ...places.map((p) => ({ value: `pl:${p.name}`, label: t("admin.spawners.atPlace", { name: p.name }) })),
    { value: "coords", label: t("admin.items.atCoords") },
  ];
  /** {place} or {x, y, z}; null (with a toast) when the coordinates are bad or the player is gone */
  const resolve = (): { place: string } | { x: number; y: number; z: number } | null => {
    if (at.startsWith("pl:")) return { place: at.slice(3) };
    if (at.startsWith("p:")) {
      const pos = players.find((p) => p.entity === Number(at.slice(2)))?.pos;
      if (!pos) {
        toastError({ message: t("admin.spawners.playerGone") });
        return null;
      }
      return { x: pos.x, y: pos.y, z: pos.z };
    }
    const r = parseCoords(coords);
    if (r.error || !r.pos) {
      toastError({ message: r.error ?? t("admin.common.enterXyz") });
      return null;
    }
    return r.pos;
  };
  const ui = (
    <>
      <Select aria-label={t("admin.spawners.where")} value={at} onChange={setMode} options={options} />
      {at === "coords" ? <CoordInputs value={coords} onChange={setCoords} /> : null}
    </>
  );
  return { ui, resolve, set: (s: { place?: string | null; x?: number; y?: number; z?: number }) => {
    if (s.place) setMode(`pl:${s.place}`);
    else {
      setMode("coords");
      setCoords(coordText(s.x != null && s.y != null && s.z != null ? { x: s.x, y: s.y, z: s.z } : null));
    }
  } };
}

/** Level, health and damage of what is spawned: steppers, each empty for the game's own value (a factor starts at 1).
 *  No ends of Kiln's (since 0.2.0-dev.32.17): a whole level from 1 (the game keeps a creature at its template's
 *  maximum), any factor above 0. */
export function FactorInputs({ level, health, damage, onChange }: { level: number | null; health: number | null; damage: number | null; onChange: (v: { level?: number | null; health?: number | null; damage?: number | null }) => void }) {
  const t = useT();
  const game = t("admin.spawners.gameValue");
  return (
    <div className="ka-inline" style={{ alignItems: "flex-start", gap: "8px 16px" }}>
      <Field label={t("admin.spawners.level")}><Stepper label={t("admin.spawners.level")} value={level} nullable placeholder={game} integer min={LIMITS.level.min} start={10} onCommit={(v) => onChange({ level: v })} /></Field>
      <Field label={t("admin.spawners.health")}><Stepper label={t("admin.spawners.health")} value={health} nullable placeholder={game} above={0} step={0.25} start={1} unit={t("admin.pick.unit.times")} onCommit={(v) => onChange({ health: v })} /></Field>
      <Field label={t("admin.spawners.damage")}><Stepper label={t("admin.spawners.damage")} value={damage} nullable placeholder={game} above={0} step={0.1} start={1} unit={t("admin.pick.unit.times")} onCommit={(v) => onChange({ damage: v })} /></Field>
    </div>
  );
}

export function usePlaces() {
  const has = useHostOp("places_list");
  return useAdminQuery<Place[]>("places_list", {}, { enabled: has, staleTime: 10_000 });
}

const when = (unixMs: number | null, now: number) => (unixMs == null ? "-" : unixMs <= now ? tr("admin.spawners.soon") : tr("admin.spawners.inDur", { dur: dur((unixMs - now) / 1000) }));

// ---------------------------------------------------------------- the page

function SpawnersPage() {
  const t = useT();
  const players = usePlayers();
  const places = usePlaces();
  const list = useAdminQuery<Spawner[]>("spawners_list", {}, { refetchInterval: 10_000 });
  const live = useAdminTopic<SpawnersTopic>("spawners");
  const rows = withLive(list.data, live);
  const [editing, setEditing] = useState<Spawner | "new" | null>(null);
  const alive = live?.alive ?? rows.reduce((n, s) => n + s.status.alive, 0);
  // a moderator's session lists spawners_list and places_list only: the page is then read-only (Kilnwarden's KapPolicy)
  const canSet = useHostOp("spawners_set");
  const canPlace = useHostOp("places_set");
  return (
    <Page>
      <PageHeader title={t("admin.spawners.title")} sub={list.data ? t("admin.spawners.sub", { n: rows.length, alive }) : t("admin.spawners.subNone")} />
      <OfflineNote />
      <NeedsOp ops={["spawners_list", "places_list"]} what={t("admin.spawners.what_")}>
        {!canSet && !canPlace ? <p className="k-hint">{t("kwDeck.readOnly")}</p> : null}
        <div className="ka-split">
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            <SpawnerList rows={rows} error={list.error?.message} onEdit={setEditing} />
            <PlacesCard players={players} places={places.data ?? []} />
          </div>
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            {editing && canSet ? <SpawnerForm key={editing === "new" ? "new" : editing.id} spawner={editing === "new" ? null : editing} players={players} places={places.data ?? []} onDone={() => setEditing(null)} /> : null}
            <SummonCard players={players} places={places.data ?? []} />
            <p className="k-hint">{t("admin.spawners.footHint")}</p>
          </div>
        </div>
      </NeedsOp>
    </Page>
  );
}

function SpawnerList({ rows, error, onEdit }: { rows: Spawner[]; error?: string; onEdit: (s: Spawner | "new") => void }) {
  const t = useT();
  const now = useNow(1000);
  const creature = useCreatureLabel();
  const canSet = useHostOp("spawners_set");
  const canReset = useHostOp("spawners_reset");
  const canRemove = useHostOp("spawners_remove");
  const set = useAdminCall<Spawner[]>("spawners_set", { invalidates: ["spawners_list"], onError: (e) => toastError(e) });
  const reset = useAdminCall<Spawner[]>("spawners_reset", { invalidates: ["spawners_list"], onSuccess: () => toastOk(t("admin.spawners.resetDone")), onError: (e) => toastError(e) });
  const remove = useAdminCall<Spawner[]>("spawners_remove", { invalidates: ["spawners_list", "places_list"], onSuccess: () => toastOk(t("admin.spawners.removed")), onError: (e) => toastError(e) });
  const toggle = (s: Spawner, on: boolean) => {
    const { pos: _p, status: _s, ...spec } = s;
    set.mutate({ ...spec, enabled: on } as unknown as Record<string, never>);
  };
  return (
    <Card title={t("admin.spawners.listTitle")} sub={t("admin.spawners.listSub")} actions={canSet ? <Button size="s" disabled={rows.length >= LIMITS.spawners} onClick={() => onEdit("new")}>{t("admin.spawners.add")}</Button> : null}>
      {error ? <div className="k-error-text">{error}</div> : null}
      <Table aria-label={t("admin.spawners.listTitle")} rows={rows} rowKey={(s) => s.id} maxHeight={460} scrollX
        empty={<EmptyState title={t("admin.spawners.noneTitle")} hint={t("admin.spawners.noneHint")} />}
        columns={[
          { key: "n", header: t("admin.spawners.name"), width: "minmax(160px, 1fr)", render: (s) => <span><b>{s.name}</b> <span className="k-hint" title={s.what}><Name label={creature(s.what)} /></span></span>, sort: (a, b) => a.name.localeCompare(b.name) },
          { key: "w", header: t("admin.spawners.where"), width: "150px", render: (s) => (s.place ? <Badge>{s.place}</Badge> : <span className="k-mono">{fmtPos(s.pos)}</span>) },
          { key: "a", header: t("admin.spawners.alive"), width: "90px", align: "right", render: (s) => `${s.status.alive} / ${s.count}` },
          {
            key: "s", header: t("admin.players.colState"), width: "150px", render: (s) =>
              s.status.error ? <Badge tone="err">{s.status.error}</Badge>
                : !s.enabled ? <Badge>{t("admin.map.off")}</Badge>
                  : s.status.active ? <Badge tone="ok">{t("admin.spawners.active")}</Badge>
                    : <Badge tone="info">{t("admin.spawners.asleep")}</Badge>,
          },
          { key: "r", header: t("admin.spawners.nextRespawn"), width: "110px", render: (s) => when(s.status.nextRespawnAt, now) },
          ...(canSet ? [{ key: "on", header: "", width: "60px", render: (s: Spawner) => <Toggle aria-label={t("admin.spawners.enabled")} checked={s.enabled} onChange={(on) => toggle(s, on)} /> }] : []),
          ...(canSet || canReset || canRemove ? [{
            key: "x", header: <RowActionsSpace labels={[canSet && t("admin.spawners.edit"), canReset && t("common.reset"), canRemove && t("common.remove")]} />, width: "max-content", render: (s: Spawner) => (
              <span className="ka-row-actions">
                {canSet ? <Button size="s" variant="ghost" onClick={() => onEdit(s)}>{t("admin.spawners.edit")}</Button> : null}
                {canReset ? <Button size="s" variant="ghost" onClick={() => reset.mutate({ id: s.id })}>{t("common.reset")}</Button> : null}
                {canRemove ? <Button size="s" variant="ghost" onClick={async () => {
                  if (await confirm({ title: t("admin.spawners.removeTitle", { name: s.name }), body: <p>{t("admin.spawners.removeBody")}</p>, ok: t("common.remove") })) remove.mutate({ id: s.id });
                }}>{t("common.remove")}</Button> : null}
              </span>
            ),
          }] : []),
        ]} />
    </Card>
  );
}

function SpawnerForm({ spawner, players, places, onDone }: { spawner: Spawner | null; players: AdminPlayer[]; places: Place[]; onDone: () => void }) {
  const t = useT();
  const [f, setF] = useState<SpawnerInput>(() => spawner
    ? { id: spawner.id, name: spawner.name, what: spawner.what, place: spawner.place, x: spawner.x, y: spawner.y, z: spawner.z, count: spawner.count, level: spawner.level, health: spawner.health, damage: spawner.damage, respawnSeconds: spawner.respawnSeconds, radius: spawner.radius, spread: spawner.spread, enabled: spawner.enabled }
    : { name: "", what: "", count: 3, respawnSeconds: LIMITS.respawnSeconds.default, radius: LIMITS.radius.default, spread: LIMITS.spread.default, enabled: true });
  const where = useWhereChoice(players, places);
  const [placed, setPlaced] = useState(false);
  if (spawner && !placed) {
    setPlaced(true);
    where.set(spawner);
  }
  const save = useAdminCall<Spawner[]>("spawners_set", { invalidates: ["spawners_list"], onSuccess: () => { toastOk(t("admin.spawners.saved", { name: f.name })); onDone(); }, onError: (e) => toastError(e) });
  const up = (p: Partial<SpawnerInput>) => setF((o) => ({ ...o, ...p }));
  const submit = () => {
    const w = where.resolve();
    if (!w) return;
    const input: SpawnerInput = { ...f, place: "place" in w ? w.place : null, ...("place" in w ? { x: undefined, y: undefined, z: undefined } : w) };
    const p = spawnerProblem(input);
    if (p) return toastError({ message: problemText(p) });
    save.mutate(input as unknown as Record<string, never>);
  };
  return (
    <Card title={spawner ? t("admin.spawners.editTitle", { name: spawner.name }) : t("admin.spawners.newTitle")} sub={t("admin.spawners.formSub")}>
      <div className="k-stack">
        <Field label={t("admin.spawners.name")}><TextInput value={f.name} maxLength={LIMITS.nameMax} onChange={(e) => up({ name: e.target.value })} /></Field>
        <Field label={t("admin.spawners.what")} hint={t("admin.spawners.whatHint")}><WhatInput value={f.what} onChange={(what) => up({ what })} onStrength={up} /></Field>
        <Field label={t("admin.spawners.where")} hint={t("admin.spawners.whereHint")}><div className="ka-inline">{where.ui}</div></Field>
        <div className="ka-inline" style={{ alignItems: "flex-start", gap: "8px 16px" }}>
          <Field label={t("admin.spawners.count")}><Stepper label={t("admin.spawners.count")} value={f.count} integer min={LIMITS.count.min} max={LIMITS.count.max} onCommit={(count) => up({ count: count ?? LIMITS.count.min })} /></Field>
          <Field label={t("admin.spawners.respawn")}><Stepper label={t("admin.spawners.respawn")} value={f.respawnSeconds} integer min={LIMITS.respawnSeconds.min} max={LIMITS.respawnSeconds.max} step={30} unit={t("admin.pick.unit.seconds")} onCommit={(v) => up({ respawnSeconds: v ?? LIMITS.respawnSeconds.default })} /></Field>
          <Field label={t("admin.spawners.spread")}><Stepper label={t("admin.spawners.spread")} value={f.spread ?? LIMITS.spread.default} min={LIMITS.spread.min} max={LIMITS.spread.max} unit={t("admin.pick.unit.metres")} onCommit={(v) => up({ spread: v ?? LIMITS.spread.default })} /></Field>
        </div>
        <Field label={t("admin.spawners.radiusM")}><Stepper label={t("admin.spawners.radius")} value={f.radius} min={LIMITS.radius.min} step={8} unit={t("admin.pick.unit.metres")} onCommit={(radius) => up({ radius: radius ?? 0 })} /></Field>
        <FactorInputs level={f.level ?? null} health={f.health ?? null} damage={f.damage ?? null} onChange={up} />
        <Toggle label={t("admin.spawners.enabled")} checked={f.enabled} onChange={(enabled) => up({ enabled })} />
        <p className="k-hint">{t("admin.spawners.rulesHint", { respawn: dur(f.respawnSeconds), radius: f.radius, keep: Math.round(f.radius * 1.25) })}</p>
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{t("common.save")}</Button>
          <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button>
        </div>
      </div>
    </Card>
  );
}

// ---------------------------------------------------------------- places (Kilnwarden's host may mount this card on the map page too)

export function PlacesCard({ players, places, at }: { players: AdminPlayer[]; places: Place[]; /** a map click to save */ at?: { x: number; y: number; z: number } | null }) {
  const t = useT();
  const [name, setName] = useState("");
  const [note, setNote] = useState("");
  const [who, setWho] = useState<number | null>(null);
  const where = useWhereChoice(players, [], {});
  const hasTp = useHasOp("teleport");
  const canSet = useHostOp("places_set");
  const canRemove = useHostOp("places_remove");
  const save = useAdminCall<Place[]>("places_set", { invalidates: ["places_list"], onSuccess: () => { toastOk(t("admin.spawners.placeSaved", { name })); setName(""); setNote(""); }, onError: (e) => toastError(e) });
  const remove = useAdminCall<Place[]>("places_remove", { invalidates: ["places_list"], onError: (e) => toastError(e) });
  const tp = useAdminCall("teleport", { onSuccess: () => toastOk(t("admin.spawners.teleported")), onError: (e) => toastError(e) });
  const add = () => {
    const p = nameProblem(name);
    if (p) return toastError({ message: problemText(p) });
    if (note.length > LIMITS.noteMax) return toastError({ message: t("admin.spawners.noteLong", { max: LIMITS.noteMax }) });
    const w = at ?? where.resolve();
    if (!w || "place" in w) return;
    save.mutate({ name: name.trim(), note: note.trim(), x: w.x, y: w.y, z: w.z });
  };
  return (
    <Card title={t("admin.spawners.placesTitle")} sub={t("admin.spawners.placesSub", { n: places.length, max: LIMITS.places })}>
      <div className="k-stack">
        {canSet ? <div className="ka-inline">
          <TextInput aria-label={t("admin.spawners.placeName")} placeholder={t("admin.spawners.placeName")} value={name} maxLength={LIMITS.nameMax} onChange={(e) => setName(e.target.value)} style={{ width: 160 }} />
          <TextInput aria-label={t("admin.spawners.note")} placeholder={t("admin.spawners.note")} value={note} maxLength={LIMITS.noteMax} onChange={(e) => setNote(e.target.value)} style={{ width: 180 }} />
          {at ? <span className="k-mono">{fmtPos(at)}</span> : where.ui}
          <Button size="s" loading={save.isPending} disabled={places.length >= LIMITS.places} onClick={add}>{t("admin.spawners.savePlace")}</Button>
        </div> : null}
        {hasTp && places.length ? (
          <div className="ka-inline"><span className="k-hint">{t("admin.spawners.teleportWho")}</span><PlayerSelect value={who} onChange={setWho} players={players} /></div>
        ) : null}
        <Table aria-label={t("admin.spawners.placesTitle")} rows={places} rowKey={(p) => p.name} maxHeight={300} scrollX
          empty={<EmptyState title={t("admin.spawners.noPlaces")} hint={t("admin.spawners.noPlacesHint")} />}
          columns={[
            { key: "n", header: t("admin.spawners.placeName"), width: "minmax(160px, 1fr)", render: (p) => <span><b>{p.name}</b> {p.note ? <span className="k-hint">{p.note}</span> : null}</span>, sort: (a, b) => a.name.localeCompare(b.name) },
            { key: "p", header: t("admin.spawners.position"), width: "150px", render: (p) => <span className="k-mono">{fmtPos(p.pos)}</span> },
            {
              key: "x", header: <RowActionsSpace labels={[hasTp && t("admin.spawners.teleport"), canRemove && t("common.remove")]} />, width: "max-content", render: (p) => (
                <span className="ka-row-actions">
                  {hasTp ? <Button size="s" variant="ghost" disabled={who == null} onClick={() => who != null && tp.mutate({ entity: who, ...p.pos })}>{t("admin.spawners.teleport")}</Button> : null}
                  {canRemove ? <Button size="s" variant="ghost" onClick={async () => {
                    if (await confirm({ title: t("admin.spawners.removePlaceTitle", { name: p.name }), body: <p>{t("admin.spawners.removePlaceBody")}</p>, ok: t("common.remove") })) remove.mutate({ name: p.name });
                  }}>{t("common.remove")}</Button> : null}
                </span>
              ),
            },
          ]} />
      </div>
    </Card>
  );
}

// ---------------------------------------------------------------- summon now

export function SummonCard({ players, places }: { players: AdminPlayer[]; places: Place[] }) {
  const t = useT();
  const [what, setWhat] = useState("");
  const [count, setCount] = useState(1);
  const [fx, setFx] = useState<{ level: number | null; health: number | null; damage: number | null }>({ level: null, health: null, damage: null });
  const where = useWhereChoice(players, places);
  const can = useHostOp("creature_spawn");
  const spawn = useAdminCall<CreatureSpawnResult>("creature_spawn", { onSuccess: (r) => toastOk(t("admin.creatures.spawned", { n: r.entities.length, list: r.entities.join(", ") })), onError: (e) => toastError(e) });
  if (!can) return null;
  const go = () => {
    if (!what.trim()) return toastError({ message: problemText({ field: "what" }) });
    if (count < LIMITS.summonCount.min || count > LIMITS.summonCount.max) return toastError({ message: problemText({ field: "count", ...LIMITS.summonCount }) });
    const w = where.resolve();
    if (!w) return;
    const extra = Object.fromEntries(Object.entries(fx).filter(([, v]) => v != null)) as Record<string, number>;
    spawn.mutate({ what: what.trim(), count, ...w, ...extra });
  };
  return (
    <Card title={t("admin.spawners.summonTitle")} sub={t("admin.spawners.summonSub")}>
      <div className="k-stack">
        <Field label={t("admin.spawners.what")}><WhatInput value={what} onChange={setWhat} onStrength={(v) => setFx((o) => ({ ...o, ...v }))} /></Field>
        <div className="ka-inline">
          <Field label={t("admin.spawners.count")}><Stepper label={t("admin.spawners.count")} value={count} integer min={LIMITS.summonCount.min} max={LIMITS.summonCount.max} onCommit={(v) => setCount(v ?? 1)} /></Field>
          <Field label={t("admin.spawners.where")}><div className="ka-inline">{where.ui}</div></Field>
        </div>
        <FactorInputs {...fx} onChange={(v) => setFx((o) => ({ ...o, ...v }))} />
        <p className="k-hint">{t("admin.spawners.summonHint")}</p>
        <div><Button loading={spawn.isPending} onClick={go}>{t("admin.spawners.summon")}</Button></div>
      </div>
    </Card>
  );
}

export default withAdmin(SpawnersPage);
