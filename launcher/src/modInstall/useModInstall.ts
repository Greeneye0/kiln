// What the mod list knows about updates for the profile on screen: one question to the backend (no request to any
// source), asked again when the check, the profile's versions or the choices change.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useMemo } from "react";
import type { GameInstall, ModKind } from "../api/commands";
import { useDistribution } from "../api/hooks";
import { useT } from "../i18n";
import { useModUpdates } from "../shell/modUpdates";
import type { useMods } from "../shell/useMods";
import type { MenuItem } from "../ui";
import * as api from "./api";
import { keyOf, type Blocked, type ChoiceName, type Offer, type Ready, type Rows, type Waiting } from "./api";
import { goBack, manage, openWindow, ROWS_KEY, useModInstallStore, type Target } from "./flows";

/** The mod of a row, as the list names it. */
export interface RowMod { kind: ModKind | null; id: string; entry: { version: string } | null }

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
  /** The choice for this mod; a mod the player never chose for is on "Ask me". */
  choice: (mod: RowMod) => ChoiceName;
  pack: (mod: RowMod) => Rows["packs"][number] | undefined;
  back: (mod: RowMod) => Rows["goBack"][number] | undefined;
  waiting: (mod: RowMod) => Waiting | undefined;
  /** The mod has a place to update from. */
  hasSource: (mod: RowMod) => boolean;
  sourceMoved: (mod: RowMod) => boolean;
  menu: (mod: RowMod) => MenuItem[];
}

const rowKey = (m: RowMod) => (m.kind ? keyOf({ kind: m.kind, id: m.id }) : "");

export function useModInstall(game: GameInstall, mods: ReturnType<typeof useMods>): ModInstall | null {
  const t = useT();
  const qc = useQueryClient();
  const direct = useDistribution() === "direct";
  const updates = useModUpdates();
  const profile = mods.profile ? mods.profileId : null;
  const flush = mods.edit.flush;
  const versions = useMemo(() => mods.rows.map((r) => (r.entry ? `${r.key}@${r.entry.version}/${r.entry.hash}` : "")).join(" "), [mods.rows]);
  const on = direct && !!profile && !!updates.data;
  const q = useQuery({
    // when the report last arrived, not its `checkedAt`: that has whole seconds, and two checks can share one
    queryKey: [ROWS_KEY, game.id, profile, updates.dataUpdatedAt, versions],
    queryFn: () => api.rows(game.id, profile!),
    enabled: on,
    placeholderData: (previous, query) => (query?.queryKey[2] === profile ? previous : undefined),
    retry: false,
  });
  const busy = useModInstallStore((s) => s.busy);
  const data = q.data;
  const report = updates.data;

  return useMemo(() => {
    if (!on || !profile || !data) return null;
    const at: Target = { gameId: game.id, profile, flush };
    const by = <T extends { kind: string; id: string }>(list: readonly T[]) => new Map(list.map((x) => [keyOf(x), x]));
    const offers = by(data.offered);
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
      const offer = offers.get(key);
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
      if (offers.has(key)) items.push({ label: t("modInstall.whatsNew"), onSelect: () => openWindow({ kind: "update", at, mods: [key] }) });
      if (back) items.push({ label: t("modInstall.goBack", { version: back.version }), onSelect: () => void goBack(qc, at, back.history) });
      if (pack) {
        items.push(pack.managed
          ? { label: t("modInstall.letPack", { pack: pack.pack }), onSelect: () => void manage(qc, profile, { kind: m.kind!, id: m.id }, false) }
          : { label: t("modInstall.manageMyself"), onSelect: () => void manage(qc, profile, { kind: m.kind!, id: m.id }, true) });
      }
      return items;
    };
    return {
      at, data, state, choice, hasSource, sourceMoved, menu,
      offered: (m) => offers.has(rowKey(m)),
      pack: (m) => packs.get(rowKey(m)),
      back: (m) => backs.get(rowKey(m)),
      waiting: (m) => waits.get(rowKey(m)),
    };
  }, [on, profile, data, report, busy, game.id, flush, qc, t]);
}
