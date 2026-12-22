// What the mod list knows about updates for the profile on screen: one question to the backend (no request to any
// source), asked again when the check, the profile's versions or the choices change.
import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useMemo } from "react";
import type { GameInstall, ModKind } from "../api/commands";
import { useDistribution } from "../api/hooks";
import { useT, type TFunction } from "../i18n";
import { useModUpdates } from "../shell/modUpdates";
import type { useMods } from "../shell/useMods";
import type { MenuItem } from "../ui";
import * as api from "./api";
import { keyOf, type Blocked, type ChoiceName, type Offer, type Ready, type Rows, type Rule, type Waiting } from "./api";
import { goBack, manage, openWindow, ROWS_KEY, useModInstallStore, type Target } from "./flows";

/** The mod of a row, as the list names it. */
export interface RowMod { kind: ModKind | null; id: string; entry: { version: string; hash: string } | null; failedLast?: boolean }

/** What one mod shows where its Update button goes. */
export type RowState =
  | { is: "busy"; what: "checking" | "updating" }
  | { is: "queued"; ready: Ready }
  | { is: "offer"; offer: Offer }
  | { is: "blocked"; blocked: Blocked }
  | null;

export interface ModInstall {
  at: Target;
  data: Rows;
  state: (mod: RowMod) => RowState;
  /** The mod has a newer version it can take (also while it is being updated). */
  offered: (mod: RowMod) => boolean;
  /** How many mods of the profile have one. */
  count: number;
  /** The choice for this mod; a mod the player never chose for is on "Ask me". */
  choice: (mod: RowMod) => ChoiceName;
  pack: (mod: RowMod) => Rows["packs"][number] | undefined;
  back: (mod: RowMod) => Rows["goBack"][number] | undefined;
  waiting: (mod: RowMod) => Waiting | undefined;
  /** Why no version of this mod ever installs itself, whatever the player chooses (null: some may). */
  neverAutomatic: (mod: RowMod) => Rule | null;
  /** The mod has a place to update from. */
  hasSource: (mod: RowMod) => boolean;
  sourceMoved: (mod: RowMod) => boolean;
  menu: (mod: RowMod) => MenuItem[];
}

const rowKey = (m: RowMod) => (m.kind ? keyOf({ kind: m.kind, id: m.id }) : "");

/** Before the first answer: nothing to say about any mod, so no row shows something that changes a moment later. */
const NOTHING: Rows = { offered: [], blocked: [], packs: [], goBack: [], queued: [], waiting: [], choices: { automatic: false, sharedToo: false, servers: [], mods: {} },
  trouble: null, updates: 0, news: [] };

/** Null: this build installs no updates, no check has answered, or Kiln could not work it out (the notices of the check
 *  stand in for it). */
export function useModInstall(game: GameInstall | null, mods: ReturnType<typeof useMods>): ModInstall | null {
  const t = useT();
  const qc = useQueryClient();
  const dist = useDistribution();
  const updates = useModUpdates();
  const profile = mods.profile ? mods.profileId : null;
  const flush = mods.edit.flush;
  const versions = useMemo(() => mods.rows.map((r) => (r.entry ? `${r.key}@${r.entry.version}/${r.entry.hash}` : "")).join(" "), [mods.rows]);
  // (which build this is comes a moment after the start: until then no mod says anything)
  const on = dist !== "nexus" && !!game && !!profile && !!updates.data;
  const q = useQuery({
    // when the report last arrived, not its `checkedAt`: that has whole seconds, and two checks can share one
    queryKey: [ROWS_KEY, game?.id, profile, updates.dataUpdatedAt, versions],
    queryFn: () => api.rows(game!.id, profile!),
    enabled: on && dist === "direct",
    placeholderData: (previous, query) => (query?.queryKey[2] === profile ? previous : undefined),
    // a check's answer is good for a day: a launcher left open must notice when that is over
    refetchInterval: 60 * 60_000,
    retry: false,
  });
  const busy = useModInstallStore((s) => s.busy);
  const data = q.data ?? (q.isPending ? NOTHING : undefined);
  const report = updates.data;

  return useMemo(
    () => (on && game && profile && data ? modInstallOf({ gameId: game.id, profile, flush }, data, report, busy, mods.rows, qc, t) : null),
    [on, profile, data, report, busy, mods.rows, game?.id, flush, qc, t]);
}

/** The view over one answer of the backend, for a profile's mods or a server's. `same`: an offer (worked out for
 *  `from`) is about the copy the row has now. */
export function modInstallOf(at: Target, data: Rows, report: ReturnType<typeof useModUpdates>["data"], busy: Record<string, "checking" | "updating">,
  rows: readonly RowMod[], qc: QueryClient, t: TFunction,
  same: (offer: Offer, entry: NonNullable<RowMod["entry"]>) => boolean = (o, e) => o.from.version === e.version && o.from.hash === e.hash): ModInstall {
  const { profile } = at;
  const by = <T extends { kind: string; id: string }>(list: readonly T[]) => new Map(list.map((x) => [keyOf(x), x]));
  const offers = by(data.offered);
  /** The offer for what the row has now: an answer from before an update is about the version before it. */
  const offerOf = (m: RowMod) => {
    const offer = offers.get(rowKey(m));
    return offer && m.entry && same(offer, m.entry) ? offer : undefined;
  };
  const blocked = by(data.blocked);
  const packs = by(data.packs);
  const backs = by(data.goBack);
  const waits = by(data.waiting);
  const queued = new Map(data.queued.flatMap((r) => r.mods.map((m) => [keyOf(m), r] as const)));
  const statuses = new Map((report?.mods ?? []).map((s) => [keyOf({ kind: s.libraryRef.kind, id: s.libraryRef.id }), s]));
  const state = (m: RowMod): RowState => {
    const key = rowKey(m);
    const doing = busy[`${profile}/${key}`];
    if (doing) return { is: "busy", what: doing };
    const ready = queued.get(key);
    if (ready) return { is: "queued", ready };
    const offer = offerOf(m);
    if (offer) return { is: "offer", offer };
    const no = blocked.get(key);
    return no ? { is: "blocked", blocked: no } : null;
  };
  const choice = (m: RowMod): ChoiceName => data.choices.mods[rowKey(m)] ?? "ask";
  const hasSource = (m: RowMod) => !!statuses.get(rowKey(m))?.source;
  const sourceMoved = (m: RowMod) => statuses.get(rowKey(m))?.reason === "source_conflict";
  const menu = (m: RowMod): MenuItem[] => {
    const key = rowKey(m);
    if (!m.kind || !m.entry) return [];
    const items: MenuItem[] = [];
    const back = backs.get(key);
    const pack = packs.get(key);
    if (offerOf(m)) items.push({ label: t("modInstall.whatsNew"), onSelect: () => openWindow({ kind: "update", at, mods: [key] }) });
    if (back) items.push({ label: t("modInstall.goBack", { version: back.version }), onSelect: () => void goBack(qc, at, back.history, true) });
    if (pack) {
      items.push(pack.managed
        ? { label: t("modInstall.letPack", { pack: pack.pack }), onSelect: () => void manage(qc, profile, { kind: m.kind!, id: m.id }, false) }
        : { label: t("modInstall.manageMyself"), onSelect: () => void manage(qc, profile, { kind: m.kind!, id: m.id }, true) });
    }
    return items;
  };
  const neverAutomatic = (m: RowMod): Rule | null => {
    const pack = packs.get(rowKey(m));
    const from = statuses.get(rowKey(m))?.source?.provider;
    return pack && !pack.managed ? "pack-brings" : from === "crucible" ? "pack-copy" : from === "nexus" ? "from-nexus" : null;
  };
  return {
    at, data, state, choice, hasSource, sourceMoved, menu, neverAutomatic,
    offered: (m) => !!offerOf(m),
    count: rows.filter((r) => offerOf(r)).length,
    pack: (m) => packs.get(rowKey(m)),
    back: (m) => backs.get(rowKey(m)),
    waiting: (m) => waits.get(rowKey(m)),
  };
}
