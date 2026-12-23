// /admin/bases (KILNWARDEN ONLY: owner 2026-11-29; never listed by the Kiln Launcher, see api/protect-admin.ts):
// every base with its Flame Altars, owner (a team or players), founder and protection; locked single objects (chests,
// doors, any prop) and chest labels. Kiln.Admin's bases_*, objects_* and chest_label ops. A base is protected only when
// an admin turns it on here (owner 2026-11-29). A base's row opens to each of its Flame Altars (0.2.0-dev.32.1,
// AlphaNovaLight): name, level, position, abandoned and "Show on the map", from altars_list joined by entity
// (map/altars.ts baseAltarLines).
import { ChevronRight, Flame, MapPin } from "lucide-react";
import { useRef, useState, type CSSProperties } from "react";
import { useNavigate } from "react-router-dom";
import { useAdminCall, useAdminQuery, useHasOp, type AdminPos } from "../../api/admin";
import { t as tr, useT } from "../../i18n";
import { CoordInputs, NeedsOp, coordText, parseCoords, playerName, steamIdError, usePlayers, withAdmin, type CoordText } from "../common";
import { useHostOp } from "../catalog";
import { OfflineNote } from "../ConnectionBar";
import { ALTARS_KILN, baseAltarLines, type AltarsResult, type BaseAltarLine } from "../map/altars";
import { Badge, Banner, Button, Card, EmptyState, Field, NumberInput, Page, PageHeader, Table, TextInput, Toggle, confirm, cx, fmtAgo, fmtPos, toastError, toastOk, useContentWidths } from "../ui";
import { useMapFocus } from "../zones";
import { Tile } from "../pick/icons";
import { Name, prettyDebugName } from "../pick/names";
import { PlayerHere, TeamPicker } from "../pick/OptionPicker";
import { SteamIdPicker } from "../pick/PlayerPicker";
import { limitWords } from "../limits";
import { pickSpot, useSpotPick } from "../pick/spot";
import {
  BASE_DEFAULT_KINDS, BASE_KINDS, LIMITS, OBJECT_DEFAULT_DENY, OBJECT_DENY, nameOf, objectProblem, parseSlots, slotsText,
  type Base, type BaseProtect, type Kind, type LockedObject, type ObjectDeny, type ObjectProtectArgs, type Problem, type Team,
} from "../api/protect-admin";

const kindLabel = (k: Kind) => tr(`admin.bases.kind.${k === "other" ? "misc" : k}`);
const denyLabel = (d: ObjectDeny) => tr(`admin.bases.deny.${d}`);

function problemText(p: Problem): string | null {
  if (!p) return null;
  switch (p.field) {
    case "deny": return tr("admin.bases.pickDeny");
    case "owners": return tr("admin.bases.teamOrPlayers");
    case "players": return tr("admin.common.steamIdFormat");
    case "slots": return tr("admin.bases.slotsRule");
    case "label": return tr("admin.bases.labelRule", { max: p.max ?? LIMITS.labelMax });
    default: return p.field;
  }
}

/** Who a base or a lock belongs to, in one line. */
function ownerText(team: string | null, players: string[], teams: Team[], names: Map<string, string>): string {
  if (team) return tr("admin.bases.teamOwner", { name: teams.find((x) => x.id === team)?.name ?? team });
  if (players.length) return players.map((p) => nameOf(p, teams, names)).join(", ");
  return tr("admin.bases.noOwner");
}

/** What a locked object is called where it has no label of its own: a readable guess from its template's name (a
 *  template GUID is never a name). */
const objectLabel = (o: LockedObject) => (o.templateName ? { name: prettyDebugName(o.templateName), guess: true } : { name: tr("admin.bases.object"), guess: false });

function useNames() {
  const players = usePlayers();
  const names = new Map<string, string>();
  for (const p of players) if (p.steamId) names.set(p.steamId, playerName(p));
  return names;
}

function BasesPage() {
  const t = useT();
  const bases = useAdminQuery<Base[]>("bases_list", {}, { refetchInterval: 10_000 });
  const teams = useAdminQuery<Team[]>("teams_list", {}, { staleTime: 10_000 });
  const objects = useAdminQuery<LockedObject[]>("objects_list", {}, { refetchInterval: 10_000, enabled: useHostOp("objects_list") });
  // a moderator's session lists bases_list and objects_list only: the page is then read-only (Kilnwarden's KapPolicy)
  const canSet = useHostOp("bases_set");
  const canLock = useHostOp("objects_protect");
  const [editing, setEditing] = useState<Base | null>(null);
  const [locking, setLocking] = useState<LockedObject | "new" | null>(null);
  const list = bases.data ?? [];
  const tl = teams.data ?? [];
  return (
    <Page>
      <PageHeader title={t("admin.bases.title")} sub={t("admin.bases.sub", { n: list.filter((b) => b.present).length, on: list.filter((b) => b.protect.on).length })} />
      <OfflineNote />
      <NeedsOp ops={["bases_list"]} what={t("admin.bases.title")}>
        {!canSet && !canLock ? <p className="k-hint">{t("kwDeck.readOnly")}</p> : null}
        <div className="ka-split">
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            <BaseList bases={list} teams={tl} error={bases.error?.message} onEdit={setEditing} />
            {objects.data ? <ObjectList objects={objects.data} teams={tl} onEdit={setLocking} /> : null}
          </div>
          <div className="k-stack" style={{ gap: 22, minWidth: 0 }}>
            {editing && canSet ? <BaseForm key={editing.key} base={editing} teams={tl} onDone={() => setEditing(null)} /> : null}
            {locking && canLock ? <LockObjectCard key={locking === "new" ? "new" : locking.id} lock={locking === "new" ? null : locking} teams={tl} onDone={() => setLocking(null)} /> : null}
            <ChestLabelCard />
            <p className="k-hint">{t("admin.bases.footHint")}</p>
          </div>
        </div>
      </NeedsOp>
    </Page>
  );
}

/** The bases: a list of its own, not the design system's table, whose rows are one line each (a base's row opens to
 *  its Flame Altars). The same roles as a table's, so a base is still "the row named after it". */
function BaseList({ bases, teams, error, onEdit }: { bases: Base[]; teams: Team[]; error?: string; onEdit: (b: Base) => void }) {
  const t = useT();
  const names = useNames();
  const nav = useNavigate();
  const focus = useMapFocus((s) => s.set);
  const canSet = useHostOp("bases_set");
  // each altar's level, position and state come from altars_list, the map's own list (in the launcher too: no
  // Kilnwarden-only op). A role the host does not open it to, or a Kiln older than ALTARS_KILN, has none: the lines are
  // then what bases_list says of each altar, and a hint says what is missing
  const listed = useHasOp("altars_list");
  const altars = useAdminQuery<AltarsResult>("altars_list", {}, { enabled: listed, refetchInterval: 15_000 });
  const [open, setOpen] = useState<Record<string, boolean>>({});
  const [sort, setSort] = useState<0 | 1 | -1>(0);
  const rows = sort ? [...bases].sort((a, b) => (a.name ?? "").localeCompare(b.name ?? "") * sort) : bases;
  // the Edit column is as wide as its button in this language (admin.css --act)
  const box = useRef<HTMLDivElement>(null);
  const act = useContentWidths(box).act;
  const show = (l: BaseAltarLine) => {
    if (!l.pos) return;
    focus({ x: l.pos.x, z: l.pos.z, zoom: 6, ...(l.entity != null ? { altar: l.entity } : {}) });
    nav("../map");
  };
  return (
    <Card title={t("admin.bases.listTitle")} sub={t("admin.bases.listSub")}>
      {error ? <div className="k-error-text">{error}</div> : null}
      <div ref={box} className={cx("ka-bases", canSet && "can-edit")} style={act ? ({ "--act": `${act}px` } as CSSProperties) : undefined} role="table" aria-label={t("admin.bases.listTitle")}>
        <div className="ka-bases-head" role="row">
          <div role="columnheader" aria-sort={sort === 1 ? "ascending" : sort === -1 ? "descending" : undefined}>
            <button type="button" title={t("admin.bases.sortByName")} onClick={() => setSort(sort === 0 ? 1 : sort === 1 ? -1 : 0)}>{t("admin.bases.name")}{sort ? <i className="k-dia" aria-hidden /> : null}</button>
          </div>
          <div role="columnheader">{t("admin.bases.where")}</div>
          <div role="columnheader">{t("admin.bases.owner")}</div>
          <div role="columnheader">{t("admin.bases.founder")}</div>
          <div role="columnheader">{t("admin.bases.protection")}</div>
          {canSet ? <div role="columnheader" /> : null}
        </div>
        {rows.length === 0 ? <div className="ka-bases-empty"><EmptyState title={t("admin.bases.noneTitle")} hint={t("admin.bases.noneHint")} /></div> : (
          <div className="ka-bases-body">
            {rows.map((b) => (
              <BaseRow key={b.key} base={b} lines={baseAltarLines(b, listed ? altars.data : null)} listed={listed && !altars.error} open={!!open[b.key]} onToggle={() => setOpen((o) => ({ ...o, [b.key]: !o[b.key] }))}
                owner={ownerText(b.team, b.players, teams, names)} founder={b.founder ? nameOf(b.founder, teams, names) : null} onEdit={canSet ? () => onEdit(b) : undefined} onShow={show} />
            ))}
          </div>
        )}
      </div>
    </Card>
  );
}

/** A base: its row, and under it (opened by the altars button) each of its Flame Altars. */
function BaseRow({ base: b, lines, listed, open, onToggle, owner, founder, onEdit, onShow }: {
  base: Base; lines: BaseAltarLine[]; listed: boolean; open: boolean; onToggle: () => void; owner: string; founder: string | null; onEdit?: () => void; onShow: (l: BaseAltarLine) => void;
}) {
  const t = useT();
  const name = b.name || t("admin.bases.unnamed");
  const fold = `base-altars-${b.key}`;
  return (
    <div className={cx("ka-base", open && "open")} role="rowgroup">
      <div className="ka-base-row" role="row">
        <div role="cell" className="ka-base-name">
          <b>{name}</b>
          {lines.length ? (
            <button type="button" className="ka-base-expand" aria-expanded={open} aria-controls={fold} data-testid={`base-expand-${b.key}`} onClick={onToggle}>
              <ChevronRight className="ka-base-chev" aria-hidden /><Flame className="ka-base-flame" aria-hidden />{t("admin.bases.altarsCount", { count: lines.length })}
            </button>
          ) : <span className="k-hint">{t("admin.bases.altarsCount", { count: 0 })}</span>}
          {b.present ? null : <Badge tone="warn">{t("admin.bases.gone")}</Badge>}
        </div>
        <div role="cell" className="ka-base-where k-mono">{b.min && b.max ? fmtPos({ x: (b.min.x + b.max.x) / 2, y: (b.min.y + b.max.y) / 2, z: (b.min.z + b.max.z) / 2 }) : "-"}</div>
        <div role="cell" className="ka-base-owner" data-label={t("admin.bases.owner")}>{owner}</div>
        <div role="cell" className="ka-base-founder" data-label={t("admin.bases.founder")}>{founder ?? <span className="k-muted">{t("admin.bases.unknown")}</span>}</div>
        <div role="cell" className="ka-base-prot">{b.protect.on ? <Badge tone={b.zone?.active === false ? "warn" : "ok"}>{t("admin.bases.protected")}</Badge> : <Badge>{t("admin.bases.open")}</Badge>}</div>
        {onEdit ? <div role="cell" className="ka-base-act" data-fit="act"><div className="k-fit"><Button size="s" variant="ghost" onClick={onEdit}>{t("admin.bases.edit")}</Button></div></div> : null}
      </div>
      {lines.length ? (
        // closed, the lines are in the page but not shown nor reachable (admin.css .ka-fold): the row opens and shuts smoothly
        <div className={cx("ka-fold", open && "open")}>
          <div>
            <div id={fold} className="ka-base-altars" role="group" aria-label={t("admin.bases.altarsOf", { name })} aria-hidden={!open || undefined} data-testid={fold}>
              {lines.map((l, i) => (
                <div key={l.id || i} className={cx("ka-base-altar", l.abandoned && "off")} style={{ transitionDelay: open ? `${60 + i * 45}ms` : "0ms" }}>
                  <Flame className="ka-base-altar-icon" aria-hidden />
                  <b className={l.named ? undefined : "plain"}>{l.name}</b>
                  {l.level != null ? <span className="ka-level">{t("admin.bases.altarLevel", { level: l.level })}</span> : null}
                  {l.abandoned ? <Badge tone="warn">{t("admin.map.altarAbandoned")}</Badge> : null}
                  {l.pos ? <span className="ka-base-altar-pos k-mono">{t("admin.map.posXZH", { x: Math.round(l.pos.x), z: Math.round(l.pos.z), h: Math.round(l.pos.y) })}</span> : null}
                  {l.pos ? <Button size="s" variant="ghost" className="ka-base-altar-show" tabIndex={open ? undefined : -1} data-testid={l.entity != null ? `base-altar-${l.entity}-show` : undefined} onClick={() => onShow(l)}><MapPin aria-hidden />{t("admin.zones.showOnMap")}</Button> : null}
                </div>
              ))}
              {!listed && lines.some((l) => !l.pos) ? <p className="k-hint ka-base-altars-hint" data-testid="base-altars-hint">{t("admin.bases.altarsNoList", { version: ALTARS_KILN })}</p> : null}
            </div>
          </div>
        </div>
      ) : null}
    </div>
  );
}

function BaseForm({ base, teams, onDone }: { base: Base; teams: Team[]; onDone: () => void }) {
  const t = useT();
  const names = useNames();
  const [team, setTeam] = useState<string | null>(base.team);
  const [players, setPlayers] = useState<string[]>(base.players);
  const [founder, setFounder] = useState(base.founder ?? "");
  const [p, setP] = useState<BaseProtect>(() => (base.protect.on ? base.protect : { ...base.protect, kinds: base.protect.kinds.length ? base.protect.kinds : [...BASE_DEFAULT_KINDS] }));
  const save = useAdminCall<Base[]>("bases_set", { invalidates: ["bases_list", "zones_list"], onSuccess: () => { toastOk(t("admin.bases.saved", { name: base.name || base.key })); onDone(); }, onError: (e) => toastError(e) });
  const up = (o: Partial<BaseProtect>) => setP((x) => ({ ...x, ...o }));
  const submit = async () => {
    if (founder && steamIdError(founder, true)) return toastError({ message: steamIdError(founder, true) });
    if (p.on && !team && !players.length && !(await confirm({ title: t("admin.bases.noOwnerTitle"), body: <p>{p.allowAdmins ? t("admin.bases.noOwnerAdmins") : t("admin.bases.noOwnerBody")}</p>, ok: t("admin.bases.protectAnyway") }))) return;
    save.mutate({ altar: base.key, team, players: team ? [] : players, protect: p, ...(founder !== (base.founder ?? "") ? { founder } : {}) } as unknown as Record<string, never>);
  };
  return (
    <Card title={t("admin.bases.editTitle", { name: base.name || t("admin.bases.unnamed") })} sub={t("admin.bases.formSub")}>
      <div className="k-stack">
        <Field label={t("admin.bases.ownerTeam")}>
          <TeamPicker aria-label={t("admin.bases.ownerTeam")} teams={teams} value={team} onChange={setTeam} none={t("admin.bases.noTeam")} />
        </Field>
        {!team ? (
          <Field label={t("admin.bases.ownerPlayers")}>
            <div className="k-stack" style={{ gap: 4 }}>
              {players.map((s) => <div key={s} className="ka-inline"><span>{nameOf(s, teams, names)} <span className="k-hint k-mono">{s}</span></span><Button size="s" variant="ghost" onClick={() => setPlayers(players.filter((x) => x !== s))}>{t("common.remove")}</Button></div>)}
              <SteamIdPicker aria-label={t("admin.bases.addPlayer")} placeholder={t("admin.pick.player.add")} value="" exclude={players}
                onChange={(sid) => {
                  if (!sid) return;
                  const err = steamIdError(sid, true);
                  if (err) return toastError({ message: err });
                  if (!players.includes(sid)) setPlayers([...players, sid]);
                }} />
            </div>
          </Field>
        ) : null}
        <Field label={t("admin.bases.founder")} hint={t("admin.bases.founderHint")}><SteamIdPicker aria-label={t("admin.bases.founder")} value={founder} onChange={setFounder} /></Field>
        <Toggle label={t("admin.bases.protectOn")} checked={p.on} onChange={(on) => up({ on })} />
        {p.on ? (
          <>
            <Toggle label={t("admin.bases.buildMembers")} checked={p.build} onChange={(build) => up({ build })} />
            <Field label={t("admin.bases.private")} hint={t("admin.bases.privateHint")}>
              <div className="ka-flags">
                {BASE_KINDS.map((k) => (
                  <label key={k}><input type="checkbox" checked={p.kinds.includes(k)} onChange={(e) => up({ kinds: e.target.checked ? [...p.kinds, k] : p.kinds.filter((x) => x !== k) })} /> {kindLabel(k)}</label>
                ))}
              </div>
            </Field>
            <Toggle label={t("admin.bases.transfer")} checked={p.transfer} onChange={(transfer) => up({ transfer })} />
            <Toggle label={t("admin.bases.altarActions")} checked={p.altar} onChange={(altar) => up({ altar })} />
            <Toggle label={t("admin.bases.adminsToo")} checked={p.allowAdmins} onChange={(allowAdmins) => up({ allowAdmins })} />
            <p className="k-hint">{t("admin.bases.stockHint")}</p>
            <p className="k-hint">{t("admin.bases.buildFreeHint")}</p>
          </>
        ) : <p className="k-hint">{t("admin.bases.offHint")}</p>}
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{t("common.save")}</Button>
          <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button>
        </div>
      </div>
    </Card>
  );
}

function ObjectList({ objects, teams, onEdit }: { objects: LockedObject[]; teams: Team[]; onEdit: (o: LockedObject | "new") => void }) {
  const t = useT();
  const names = useNames();
  const canLock = useHostOp("objects_protect");
  const canUnlock = useHostOp("objects_remove");
  const remove = useAdminCall<LockedObject[]>("objects_remove", { invalidates: ["objects_list"], onSuccess: () => toastOk(t("admin.bases.unlocked")), onError: (e) => toastError(e) });
  return (
    <Card title={t("admin.bases.locksTitle")} sub={limitWords(LIMITS.objects, (max) => t("admin.bases.locksSub", { n: objects.length, max }), () => t("admin.bases.locksCount", { count: objects.length }))} actions={canLock ? <Button size="s" disabled={objects.length >= LIMITS.objects} onClick={() => onEdit("new")}>{t("admin.bases.lockNew")}</Button> : null}>
      <Table aria-label={t("admin.bases.locksTitle")} rows={objects} rowKey={(o) => o.id} maxHeight={420} scrollX
        empty={<EmptyState title={t("admin.bases.noLocks")} hint={t("admin.bases.noLocksHint")} />}
        columns={[
          { key: "n", header: t("admin.bases.object"), width: "minmax(160px, 1fr)", render: (o) => <span><b>{o.label || <Name label={objectLabel(o)} />}</b> {o.label ? <span className="k-hint"><Name label={objectLabel(o)} /></span> : null}</span> },
          { key: "p", header: t("admin.bases.where"), width: "150px", render: (o) => <span className="k-mono">{fmtPos(o.pos)}</span> },
          { key: "o", header: t("admin.bases.owner"), width: "minmax(90px, 1fr)", render: (o) => ownerText(o.team, o.players, teams, names) },
          { key: "d", header: t("admin.bases.refuses"), width: "minmax(90px, 1fr)", render: (o) => <span className="k-muted" style={{ fontSize: 15 }}>{o.deny.map(denyLabel).join(", ")}{o.slots ? ` (${t("admin.bases.slotsShort", { list: slotsText(o.slots) })})` : ""}</span> },
          { key: "s", header: t("admin.bases.state"), width: "130px", render: (o) => (o.entity != null ? <Badge tone="ok">{t("admin.bases.locked")}</Badge> : <Badge tone="warn" title={o.missingSince ? fmtAgo(o.missingSince) : undefined}>{t("admin.bases.missing")}</Badge>) },
          ...(canLock || canUnlock ? [{
            key: "x", header: "", width: "content", render: (o: LockedObject) => (
              <span className="ka-row-actions">
                {canLock ? <Button size="s" variant="ghost" onClick={() => onEdit(o)}>{t("admin.bases.edit")}</Button> : null}
                {canUnlock ? <Button size="s" variant="ghost" onClick={async () => {
                  if (await confirm({ title: t("admin.bases.unlockTitle", { name: o.label || objectLabel(o).name }), body: <p>{t("admin.bases.unlockBody")}</p>, ok: t("admin.bases.unlock") })) remove.mutate({ id: o.id });
                }}>{t("admin.bases.unlock")}</Button> : null}
              </span>
            ),
          }] : []),
        ]} />
    </Card>
  );
}

/** Lock a chest or any prop. Kilnwarden's host may mount this on the world chests view and the map with an entity filled in. */
export function LockObjectCard({ lock, teams, entity, onDone }: { lock: LockedObject | null; teams: Team[]; entity?: number; onDone?: () => void }) {
  const t = useT();
  const [byEntity, setByEntity] = useState(lock ? lock.entity != null : true);
  const [ent, setEnt] = useState<number | null>(lock?.entity ?? entity ?? null);
  const [tmpl, setTmpl] = useState(lock?.template ?? "");
  // an existing lock's spot exactly as it is kept (the object is found by it)
  const [pos, setPos] = useState<CoordText>(lock ? { x: String(lock.pos.x), y: String(lock.pos.y), z: String(lock.pos.z) } : coordText(null));
  const [deny, setDeny] = useState<ObjectDeny[]>(lock?.deny ?? [...OBJECT_DEFAULT_DENY]);
  const [team, setTeam] = useState<string | null>(lock?.team ?? null);
  const [players, setPlayers] = useState<string[]>(lock?.players ?? []);
  const names = useNames();
  const [slots, setSlots] = useState(slotsText(lock?.slots));
  const [label, setLabel] = useState(lock?.label ?? "");
  const [admins, setAdmins] = useState(lock?.allowAdmins ?? true);
  const can = useHostOp("objects_protect");
  // the one op that lists objects by where they stand (Kiln.Quests' chests): where the session has it, a chest is
  // picked from the ones near a player or a spot on the map; where not, the entity id is typed, and the form says why
  const hasNearby = useHasOp("world_chests");
  const save = useAdminCall<LockedObject[]>("objects_protect", { invalidates: ["objects_list"], onSuccess: () => { toastOk(t("admin.bases.lockSaved")); onDone?.(); }, onError: (e) => toastError(e) });
  if (!can) return null;
  const submit = () => {
    const sl = parseSlots(slots);
    if (sl === undefined) return toastError({ message: problemText({ field: "slots" }) });
    const ps = players;
    let where: ObjectProtectArgs;
    if (byEntity) {
      if (ent == null) return toastError({ message: t("admin.bases.needEntity") });
      where = { entity: ent };
    } else {
      const c = parseCoords(pos).pos;
      if (!c || !/^[0-9a-f-]{36}$/i.test(tmpl.trim())) return toastError({ message: t("admin.bases.needTemplate") });
      where = { template: tmpl.trim(), x: c.x, y: c.y, z: c.z };
    }
    const a: ObjectProtectArgs = { ...where, id: lock?.id, deny, team: team ?? undefined, players: team ? undefined : ps, slots: sl ?? undefined, label: label.trim(), allowAdmins: admins };
    const p = objectProblem(a);
    if (p) return toastError({ message: problemText(p) });
    save.mutate(a as unknown as Record<string, never>);
  };
  return (
    <Card title={lock ? t("admin.bases.lockEditTitle", { name: lock.label || objectLabel(lock).name }) : t("admin.bases.lockNewTitle")} sub={t("admin.bases.lockSub")}>
      <div className="k-stack">
        <Toggle label={t("admin.bases.byEntity")} checked={byEntity} onChange={setByEntity} />
        {byEntity
          ? (
            <>
              <Field label={t("admin.bases.entity")} hint={hasNearby ? t("admin.bases.entityHint") : t("admin.bases.entityWhy")}><NumberInput aria-label={t("admin.bases.entity")} value={ent} integer min={1} max={4294967295} onCommit={(v) => setEnt(Number.isFinite(v) ? v : null)} style={{ width: 120 }} /></Field>
              {hasNearby && !lock ? <NearbyChests picked={ent} onPick={setEnt} /> : null}
            </>
          )
          : (
            <div className="ka-inline">
              <Field label={t("admin.bases.template")}><TextInput value={tmpl} onChange={(e) => setTmpl(e.target.value)} mono style={{ width: 300 }} /></Field>
              <Field label={t("admin.bases.position")}><CoordInputs value={pos} onChange={setPos} what={t("admin.bases.position")} /></Field>
            </div>
          )}
        <Field label={t("admin.bases.refuses")}>
          <div className="ka-flags">
            {OBJECT_DENY.map((d) => <label key={d}><input type="checkbox" checked={deny.includes(d)} onChange={(e) => setDeny(e.target.checked ? [...deny, d] : deny.filter((x) => x !== d))} /> {denyLabel(d)}</label>)}
          </div>
        </Field>
        <Field label={t("admin.bases.ownerTeam")}>
          <TeamPicker aria-label={t("admin.bases.ownerTeam")} teams={teams} value={team} onChange={setTeam} none={t("admin.bases.noTeam")} />
        </Field>
        {!team ? (
          <Field label={t("admin.bases.ownerPlayers")}>
            <div className="k-stack" style={{ gap: 4 }}>
              {players.map((s) => <div key={s} className="ka-inline"><span>{nameOf(s, teams, names)} <span className="k-hint k-mono">{s}</span></span><Button size="s" variant="ghost" onClick={() => setPlayers(players.filter((x) => x !== s))}>{t("common.remove")}</Button></div>)}
              <SteamIdPicker aria-label={t("admin.bases.addPlayer")} placeholder={t("admin.pick.player.add")} value="" exclude={players}
                onChange={(sid) => {
                  if (!sid) return;
                  const err = steamIdError(sid, true);
                  if (err) return toastError({ message: err });
                  if (!players.includes(sid)) setPlayers([...players, sid]);
                }} />
            </div>
          </Field>
        ) : null}
        <Field label={t("admin.bases.slots")} hint={t("admin.bases.slotsHint")}><TextInput value={slots} placeholder={t("admin.bases.allSlots")} onChange={(e) => setSlots(e.target.value)} mono /></Field>
        <Field label={t("admin.bases.label")} hint={t("admin.bases.labelHint")}><TextInput value={label} maxLength={LIMITS.labelMax} onChange={(e) => setLabel(e.target.value)} /></Field>
        <Toggle label={t("admin.bases.adminsToo")} checked={admins} onChange={setAdmins} />
        <div className="ka-inline">
          <Button loading={save.isPending} onClick={submit}>{lock ? t("common.save") : t("admin.bases.lock")}</Button>
          {onDone ? <Button variant="ghost" onClick={onDone}>{t("common.cancel")}</Button> : null}
        </div>
      </div>
    </Card>
  );
}

interface NearChest { lootId: string; template: string; position: AdminPos; loaded: boolean; entity: number | null; opened?: boolean; looted?: boolean }

/** The chests near a player or a spot on the map (world_chests: at most 64 m around), each a row: one click takes its
 *  entity. A chest nobody is near is not loaded and has no entity now: listed, but not to pick. */
function NearbyChests({ picked, onPick }: { picked: number | null; onPick: (entity: number) => void }) {
  const t = useT();
  const players = usePlayers();
  const canMap = useSpotPick((s) => s.hosted > 0);
  const [near, setNear] = useState<AdminPos | null>(null);
  const q = useAdminQuery<{ chests: NearChest[] }>("world_chests", near ? { x: near.x, y: near.y, z: near.z, radius: 64 } : {}, { enabled: !!near, staleTime: 5_000 });
  const fromMap = async () => {
    const p = await pickSpot(t("admin.pick.spot.titleFor", { what: t("admin.bases.nearTitle") }));
    if (p) setNear({ x: p.x, y: p.y ?? 0, z: p.z });
  };
  const far = (c: NearChest) => (near ? Math.round(Math.hypot(c.position.x - near.x, c.position.z - near.z)) : 0);
  const chests = q.data?.chests ?? [];
  return (
    <div className="ka-nearby" role="group" aria-label={t("admin.bases.nearTitle")}>
      <span className="k-label">{t("admin.bases.nearTitle")}</span>
      <div className="ka-inline">
        <PlayerHere players={players} label={(name) => t("admin.bases.nearPlayer", { name })} onPick={(p) => (p.pos ? setNear(p.pos) : toastError({ message: t("admin.zones.noPlayerPos") }))} />
        {canMap ? <Button size="s" className="ka-mapbtn" onClick={() => void fromMap()}><MapPin aria-hidden />{t("admin.pick.spot.button")}</Button> : null}
      </div>
      {!near ? <span className="k-hint">{players.length || canMap ? t("admin.bases.nearHint") : t("admin.bases.nearNobody")}</span>
        : q.error ? <span className="k-error-text">{q.error.message}</span>
          : !q.data ? <span className="k-hint">{t("admin.bases.nearLooking")}</span>
            : !chests.length ? <span className="k-hint">{t("admin.bases.nearNone")}</span>
              : (
                <div className="ka-nearby-list">
                  {chests.map((c) => {
                    // what the chest is inside the game: never drawn (owner 2026-11-29), only the row's hover title,
                    // which is also its accessible description
                    const ref = [c.template, c.entity != null ? `#${c.entity}` : c.lootId].filter(Boolean).join(" · ");
                    return (
                      <button key={c.lootId} type="button" className={"ka-pick-row" + (c.entity != null && c.entity === picked ? " sel cur" : "")} disabled={c.entity == null} aria-pressed={c.entity != null && c.entity === picked}
                        title={c.entity == null ? `${t("admin.bases.nearNotLoadedTip")}\n${ref}` : ref} onClick={() => { if (c.entity != null) onPick(c.entity); }}>
                        <span className="ka-pick-icon"><Tile size={34} kind="loot" /></span>
                        <span className="ka-pick-text">
                          <span className="ka-pick-name"><Name label={{ name: prettyDebugName(c.template) || t("admin.bases.nearChest"), guess: !!c.template }} /></span>
                          <span className="ka-pick-meta">
                            <span className="k-badge k-tone-idle">{t("admin.zones.metres", { n: far(c) })}</span>
                            {c.entity == null ? <span className="k-badge k-tone-warn">{t("admin.bases.nearNotLoaded")}</span> : c.looted ? <span className="k-badge k-tone-idle">{t("admin.bases.nearLooted")}</span> : c.opened ? <span className="k-badge k-tone-idle">{t("admin.bases.nearOpened")}</span> : null}
                          </span>
                        </span>
                      </button>
                    );
                  })}
                </div>
              )}
    </div>
  );
}

/** Rename a chest through the game's own rename (shown in the game's Rename screen; "" clears). */
export function ChestLabelCard({ entity }: { entity?: number }) {
  const t = useT();
  const has = useHostOp("chest_label");
  const [ent, setEnt] = useState<number | null>(entity ?? null);
  const [label, setLabel] = useState("");
  const save = useAdminCall<{ entity: number; label: string }>("chest_label", { invalidates: ["world_chests", "bases_list"], onSuccess: (r) => toastOk(r.label ? t("admin.bases.labelled", { label: r.label }) : t("admin.bases.labelCleared")), onError: (e) => toastError(e) });
  if (!has) return null;
  return (
    <Card title={t("admin.bases.chestLabelTitle")} sub={t("admin.bases.chestLabelSub")}>
      <div className="ka-inline">
        <NumberInput aria-label={t("admin.bases.entity")} value={ent} integer min={1} max={4294967295} onCommit={(v) => setEnt(Number.isFinite(v) ? v : null)} style={{ width: 110 }} />
        <TextInput aria-label={t("admin.bases.label")} value={label} maxLength={LIMITS.chestLabelMax} placeholder={t("admin.bases.labelClears")} onChange={(e) => setLabel(e.target.value)} />
        <Button size="s" loading={save.isPending} onClick={() => (ent == null ? toastError({ message: t("admin.bases.needEntity") }) : save.mutate({ entity: ent, label }))}>{t("admin.bases.rename")}</Button>
      </div>
    </Card>
  );
}

export function BasesUnavailable({ reason }: { reason: string }) {
  const t = useT();
  return <Banner tone="warn" title={t("admin.bases.unavailable")}>{reason}</Banner>;
}

export default withAdmin(BasesPage);
