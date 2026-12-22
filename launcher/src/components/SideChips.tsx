// The side filter's chips (docs/kiln/launcher/app.md, "Filter"): where the mods run, as manifests say it (server, both,
// client), with how many each one holds. The main list (pages/mods/MainList.tsx) and the server page's Library pane
// (pages/servers/ServerModsPanes.tsx) show them; the Deck's Mods screen has its own pad-friendly row (deck/screens/Mods.tsx).
import type { ReactNode } from "react";
import { useT } from "../i18n";
import { ROW_SIDES, type RowSide, type SideChoice } from "../shell/mods";
import { Segmented } from "../ui";

/** Each chip's word and what it means on hover (mods.list.side*). */
export const SIDE_WORD: Record<SideChoice, string> = {
  hosted: "mods.list.sideHosted", server: "mods.list.sideServer", both: "mods.list.sideBoth", client: "mods.list.sideClient", unknown: "mods.list.sideUnknown",
};
export const SIDE_TIP: Record<SideChoice, string> = {
  hosted: "mods.list.sideHostedTip", server: "mods.list.sideServerTip", both: "mods.list.sideBothTip", client: "mods.list.sideClientTip", unknown: "mods.list.sideUnknownTip",
};

/** The chips a list offers: All, then "hosted" (server and both, when asked for), Server, Both, Client, and Unknown
 *  only while a mod has no known side. */
export function sideChoices(present: readonly RowSide[], hosted = false): SideChoice[] {
  return [...(hosted ? ["hosted" as const] : []), ...ROW_SIDES.filter((x) => x !== "unknown" || present.includes("unknown"))];
}

/** The count a chip shows, from the counts of each side. */
export const choiceCount = (c: SideChoice, n: Record<RowSide, number>) => (c === "hosted" ? n.server + n.both : n[c]);

export function SideChips({ present, counts, total, value, onChange, hosted = false, className, end }: {
  /** The sides the whole list has (not only what the other filters leave): the chips show while there are two or more. */
  present: readonly RowSide[];
  /** How many of what the other filters leave run on each side. */
  counts: Record<RowSide, number>;
  /** How many the other filters leave (All's number). */
  total: number;
  value: SideChoice | "";
  onChange: (v: SideChoice | "") => void;
  /** Offer "Server + Both" (the server page: what a dedicated server loads). */
  hosted?: boolean;
  className?: string;
  /** What stands at the row's far end (the Play screen's Update all, in Classic). */
  end?: ReactNode;
}) {
  const t = useT();
  if (present.length < 2) return null;
  const n = (x: number) => <span className="k-side-chips-n">{x}</span>;
  return (
    <div className={"k-side-chips" + (className ? ` ${className}` : "")}>
      <span className="k-side-chips-label" aria-hidden="true">{t("mods.list.sideFilter")}</span>
      <Segmented<SideChoice | "all"> aria-label={t("mods.list.sideFilter")} value={value || "all"} onChange={(v) => onChange(v === "all" ? "" : v)}
        options={[
          { id: "all", label: <>{t("mods.list.sideAll")}{" "}{n(total)}</>, title: t("mods.list.sideAllTip") },
          ...sideChoices(present, hosted).map((x) => ({ id: x, label: <>{t(SIDE_WORD[x])}{" "}{n(choiceCount(x, counts))}</>, title: t(SIDE_TIP[x]) })),
        ]} />
      {end}
    </div>
  );
}
