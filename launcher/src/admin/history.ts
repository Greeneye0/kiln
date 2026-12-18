// What the admin pages remember per server, on the launcher's side
// (kiln-players.json, deaths.json, graves.json, waypoints.json, enemy-types.json): Kiln.Admin keeps only the last 50
// deaths in memory and has no waypoints. Kept in localStorage per server id, fed by every `state` push of every server
// the launcher is connected to (onAdminState), so it records while any admin page is open.
import { create } from "zustand";
import type { AdminCombatDeath, AdminPos, AdminState } from "../api/admin";
import { onAdminState } from "../api/admin";
import type { ServerId } from "../api/shared";
import { t } from "../i18n";

export interface SeenPlayer {
  steamId: string;
  name: string;
  /** unix seconds */
  firstSeen: number;
  lastSeen: number;
}
export interface DeathRecord extends AdminCombatDeath {
  /** key: entity + time */
  key: string;
}
export interface Grave {
  key: string;
  entity: number;
  name: string | null;
  pos: AdminPos;
  /** unix seconds */
  at: number;
}
export interface Waypoint {
  name: string;
  pos: AdminPos;
  at: number;
}

export interface ServerHistory {
  players: Record<string, SeenPlayer>;
  deaths: DeathRecord[];
  graves: Grave[];
  waypoints: Waypoint[];
  /** enemy template guid -> the admin's label for it */
  enemyLabels: Record<string, string>;
  /** The map's Graves layer is off for this server (the map's Live tab, "Show graves on the map"). */
  gravesHidden?: boolean;
  /** "Clear graves" (unix seconds): the graves recorded up to then are gone from the map and the lists (shownGraves).
   *  They stay in `graves` (still the last 200), so the server's last 50 deaths, which every push sends again, are known
   *  and never come back as new graves; a death after the clear shows. Waypoints and the rest stay. */
  gravesClearedAt?: number;
  /** The clear came before any push from the server in this session: the deaths the next push lists (the server's last
   *  50) happened before the clear, so they are recorded as cleared. */
  gravesClearPending?: boolean;
}

const empty = (): ServerHistory => ({ players: {}, deaths: [], graves: [], waypoints: [], enemyLabels: {} });
const KEY = (id: ServerId) => `kiln.admin.history.v1.${id}`;

function load(id: ServerId): ServerHistory {
  try {
    const raw = localStorage.getItem(KEY(id));
    return raw ? { ...empty(), ...(JSON.parse(raw) as Partial<ServerHistory>) } : empty();
  } catch {
    return empty();
  }
}

const timers = new Map<ServerId, ReturnType<typeof setTimeout>>();
function persist(id: ServerId, h: ServerHistory) {
  clearTimeout(timers.get(id));
  timers.set(id, setTimeout(() => {
    try {
      localStorage.setItem(KEY(id), JSON.stringify(h));
    } catch {
      /* quota: keep it in memory */
    }
  }, 400));
}

export const useHistoryStore = create<{ by: Record<ServerId, ServerHistory> }>(() => ({ by: {} }));

export function historyOf(id: ServerId): ServerHistory {
  const s = useHistoryStore.getState().by[id];
  if (s) return s;
  const h = load(id);
  useHistoryStore.setState((st) => ({ by: { ...st.by, [id]: h } }));
  return h;
}

function update(id: ServerId, f: (h: ServerHistory) => ServerHistory | null) {
  const cur = historyOf(id);
  const next = f(cur);
  if (!next || next === cur) return;
  useHistoryStore.setState((st) => ({ by: { ...st.by, [id]: next } }));
  persist(id, next);
}

/** The history of one server (re-renders on change). */
export function useHistory(id: ServerId): ServerHistory {
  historyOf(id);
  return useHistoryStore((s) => s.by[id] ?? empty());
}

// ---------------------------------------------------------------- recording

const lastSig = new Map<ServerId, string>();

export function record(id: ServerId, st: AdminState) {
  update(id, (h) => {
    const now = Date.now() / 1000;
    let changed = false;
    const players = { ...h.players };
    for (const p of st.players ?? []) {
      const sid = String(p.steamId ?? "");
      if (!/^\d{17}$/.test(sid) || !p.name) continue;
      const k = players[sid];
      if (!k || k.name !== p.name || now - k.lastSeen > 300) {
        players[sid] = { steamId: sid, name: p.name, firstSeen: k?.firstSeen ?? now, lastSeen: now };
        changed = true;
      }
    }
    let deaths = h.deaths;
    const cd = st.combatDeaths ?? [];
    const sig = cd.length ? `${cd.length}|${JSON.stringify(cd[cd.length - 1])}` : "";
    if (sig && lastSig.get(id) !== sig) {
      lastSig.set(id, sig);
      const known = new Set(h.deaths.map((d) => d.key));
      const names = new Map((st.players ?? []).map((p) => [p.entity, p.name]));
      const add: DeathRecord[] = [];
      for (const d of cd) {
        const key = `${d.entity}|${d.time}`;
        if (known.has(key)) continue;
        known.add(key);
        let killerName = d.killerName;
        let killerKind = d.killerKind;
        if (!killerName && names.has(d.killer)) {
          killerName = names.get(d.killer);
          killerKind = "player";
        }
        add.push({ ...d, key, victimName: d.victimName ?? names.get(d.entity), killerName, killerKind: killerKind ?? (d.killer ? undefined : "none") });
      }
      if (add.length) {
        deaths = [...h.deaths, ...add].slice(-300);
        changed = true;
      }
    }
    // graves from the health-polling deaths (older Kiln.Admin without kiln.combat): clock is server seconds. After a
    // "Clear graves" made before this push (gravesClearPending), the deaths it lists are as old as the clear; any other
    // grave recorded after a clear counts as after it (in the clear's own millisecond, or with the clock set back)
    const pending = h.gravesClearPending === true;
    const cleared = clearedAt(h);
    const at = cleared === null ? now : pending ? cleared : Math.max(now, cleared + 0.001);
    let graves = h.graves;
    for (const d of st.deaths ?? []) {
      const key = `${d.entity}|${Math.round(d.clock * 10)}`;
      if (graves.some((g) => g.key === key) || !d.pos) continue;
      const name = (st.players ?? []).find((p) => p.entity === d.entity)?.name ?? null;
      graves = [...graves, { key, entity: d.entity, name, pos: d.pos, at }].slice(-200);
      changed = true;
    }
    if (pending) return { ...h, players, deaths, graves, gravesClearPending: undefined };
    return changed ? { ...h, players, deaths, graves } : null;
  });
}

let wired = false;
/** Starts recording every server's pushes (AdminProvider calls this). */
export function startHistory() {
  if (wired) return;
  wired = true;
  onAdminState(record);
}

// ---------------------------------------------------------------- edits (validated)

export function saveWaypoint(id: ServerId, name: string, pos: AdminPos): string | null {
  const n = name.trim();
  if (n.length < 1 || n.length > 40) return t("admin.history.waypointName");
  if (![pos.x, pos.y, pos.z].every((v) => typeof v === "number" && Number.isFinite(v))) return t("admin.history.waypointNoPos");
  update(id, (h) => ({ ...h, waypoints: [...h.waypoints.filter((w) => w.name.toLowerCase() !== n.toLowerCase()), { name: n, pos: { x: pos.x, y: pos.y, z: pos.z }, at: Date.now() / 1000 }] }));
  return null;
}

export function deleteWaypoint(id: ServerId, name: string) {
  update(id, (h) => ({ ...h, waypoints: h.waypoints.filter((w) => w.name !== name) }));
}

// ---------------------------------------------------------------- graves (the map's Graves layer)

/** When the graves were last cleared (unix seconds), or null. */
function clearedAt(h: ServerHistory): number | null {
  const c = h.gravesClearedAt;
  return typeof c === "number" && Number.isFinite(c) ? c : null;
}

/** The graves the map and the pages show: the ones recorded after the last "Clear graves" (all of them before one). */
export function shownGraves(h: ServerHistory): Grave[] {
  const c = clearedAt(h);
  return c === null ? h.graves : h.graves.filter((g) => g.at > c);
}

/** Whether the map draws this server's graves (its Graves layer; on until switched off). */
export const gravesShown = (h: ServerHistory) => h.gravesHidden !== true;

/** The map's Graves layer on or off for this server, remembered with its history. */
export function setGravesShown(id: ServerId, on: boolean) {
  update(id, (h) => (gravesShown(h) === on ? null : { ...h, gravesHidden: on ? undefined : true }));
}

/** "Clear graves": every grave recorded so far leaves the map and the lists for good (it cannot be undone); waypoints,
 *  the death list and the rest stay, and a death after this shows. `live`: this session has had a push from the server
 *  (so the deaths it lists are recorded); without one, the deaths of the next push count as cleared too. */
export function clearGraves(id: ServerId, live: boolean) {
  update(id, (h) => {
    // now, or later than every grave recorded so far, whatever the clock did (a grave is stamped after an earlier clear)
    const at = h.graves.reduce((m, g) => (Number.isFinite(g.at) && g.at > m ? g.at : m), Math.max(Date.now() / 1000, clearedAt(h) ?? 0));
    return { ...h, gravesClearedAt: at, gravesClearPending: live ? undefined : true };
  });
}

export function labelEnemy(id: ServerId, guid: string, label: string) {
  update(id, (h) => ({ ...h, enemyLabels: { ...h.enemyLabels, [guid]: label.slice(0, 60) } }));
}

/** Players known by SteamID: seen online while the launcher watched, plus the permission file's notes. */
export function knownPlayers(h: ServerHistory, extra: Record<string, { name?: string | null }> = {}): SeenPlayer[] {
  const out = new Map(Object.entries(h.players));
  for (const [sid, p] of Object.entries(extra)) if (!out.has(sid) && /^\d{17}$/.test(sid)) out.set(sid, { steamId: sid, name: p.name ?? "", firstSeen: 0, lastSeen: 0 });
  return [...out.values()].sort((a, b) => b.lastSeen - a.lastSeen || a.name.localeCompare(b.name));
}
