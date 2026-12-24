// The main screen's list of every mod (shell/mods.ts): a switch, the name, the kind, the version, one short note when
// there is something to say, and a menu with what the profile tabs and the Library page offered for the mod (settings,
// configs, the version, its folder, remove). A mod found in the game folder is a row with its state and its fix, no
// switch. Above the list: the filter (with many mods), then Check for updates, Load order, Engines, Catalog, Notes (what
// the last activation said about mod folders, when it said something), Last adds, Add mods, and the list's "More" menu.
// All on and All off live only in that menu (HadToRegister 12-01: "All off (35)" wrapped right above "Add mods" and one
// misclick switched every mod off), with "Restore the mod set from before …" for the profile's last bulk switches
// (shell/mods.ts keepModSet). The links never wrap one by one: what does not fit goes into the menu, Add mods never; the
// menu's button then names them, with an ember dot, and a link that leaves or comes back flies: the genie (./barMore.tsx,
// ./barGenie.ts; HadToRegister 12-02).
// A bulk switch's Undo shows at once under the bar, and only there (HadToRegister 12-01). It scrolls inside the page.
import { offerAdded, offerGreeneye } from "../../shell/greeneye";
import { SfSelfHostedNotice } from "../../components/SfSelfHostedNotice";
import { EmlRNotice } from "../../components/EmlRNotice";
import { ShroudlinkNotice } from "../../components/ShroudlinkNotice";
import { AcknowledgedClashesModal, ForeignClashNotice, useForeignClashes } from "../../components/ForeignClashNotice";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { defaultRangeExtractor, useVirtualizer, type Range } from "@tanstack/react-virtual";
import { ArrowUp, Check, MoreHorizontal, Plus, RefreshCw, Search, Settings as SettingsIcon, SlidersHorizontal, X } from "lucide-react";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type KeyboardEvent, type ReactNode, type RefObject } from "react";
import { flushSync } from "react-dom";
import { useNavigate, useSearchParams, Link } from "react-router-dom";
import * as api from "../../api/commands";
import type { AddReport, GameInstall, ModKind, ModSet } from "../../api/commands";
import { qk, useNexusEnabled } from "../../api/hooks";
import { onProfileSwitch } from "../../api/oneActivation";
import { KIND_NAME, KIND_SHORT, KIND_TONE, SETTINGS_KINDS } from "../../api/kinds";
import { EngineSettingsModal } from "../../components/EngineSettings";
import { FolderNotesButton } from "../../components/FolderNotes";
import { RecentAddsButton } from "../../shell/importResult";
import { ConfigEditor } from "../../components/ConfigEditor";
import { cookAgain } from "../../shell/cook";
import { BackgroundPrepBanner, CookingTrack, useCookingAhead } from "../../shell/cookAhead";
import { useAddMods } from "../../shell/drop";
import { changedFilesLabel, takeOver } from "../../shell/libraryChanged";
import { MOD_FILE_FILTERS, modFileWords } from "../../shell/modFiles";
import {
  bulkPlan, changeKey, companionIssueNote, crossEngineNames, displayRows, duplicateRemovalNote, engineIdLabel, filterRows,
  isCrossEngineSameName, kindsOf, modSetsOf, restorePlan, rowBaseLabel, rowKind, rowLabel, rowSide as modRowSide, sideCounts,
  sideNow as sideAsShown, sidesOf, switchOffCompanionMessage, type BulkPlan, type ModRow, type RowSide,
} from "../../shell/mods";
import { SideChips, SIDE_WORD } from "../../components/SideChips";
import { notifyAdd } from "../../shell/notices";
import { useListProfile } from "../../shell/CrucibleUpdate";
import { BackAfterFailure, DetailsUpdate, historyItems, RowUpdate, rowButton, rowSays, UpdateAll, UpdateNews, useModInstall } from "../../modInstall";
import { availableUpdate, checkNow, noticeable, statusOf, UpdateBadge, UpdateSourceModal, useModUpdates } from "../../shell/modUpdates";
import {
  effectiveRemoveRows, expandPairedRemovals, hasPairedRemoval, isUnusedVersionRemoval, leftBehindSettings,
  notRemovableText, removable, removalCompanionNotes, removalCompanionsForTarget, removalSameNameNote,
  keepsSettings, removeMany, removeMod, settingsNotes, useRemoveCheck, useRemoveMany, wholeMod, withoutRows, type RemoveTarget,
} from "../../shell/removeMod";
import { canReplaceDll, replacementLabel } from "../../shell/replaceDll";
import { otherVersions, rollBack, rollbackTargets } from "../../shell/rollback";
import { NONE, all as selectAll, ownerOf, pick as pickSelected, pruneSelection, range as selectRange, setSelection, toggle as toggleSelected, useOwnedSelection } from "../../shell/selection";
import {
  companionOffStillApplies, companionWatchPairs, forgetBulkUndo, getCompanionOff, setCompanionOff,
  subscribeCompanionOff, type BulkUndo, type CompanionWatchPair, type useMods,
} from "../../shell/useMods";
import { withDropin } from "../profiles/dropins";
import { ModIcon, iconRef, iconSwitchProps } from "../../shell/modIcons";
import { useNewLook } from "../../shell/newLook";
import { hiddenClashCount } from "../../shell/foreignClash";
import { noteModsLit, useForgeEggs } from "../../shell/forgeEggs";
import { EASE_OUT, animateGated, switchFx } from "../../ui/motion";
import { Badge, Button, ConfirmDanger, Menu, Modal, Select, WellInput, pickPaths, runTask, toast, type MenuItem } from "../../ui";
import { formatLocale, useT } from "../../i18n";
import { MoreDot, moreLabel, useBarGenie } from "./barMore";
import { MOD_DETAILS_ID, ModDetails, type ModDetailsActions, type ModDetailsCompanion } from "./ModDetails";
import { neighbourKey, nextDetailEscapeAction, resolveDetailRow, rowStep, toggleDetailKey } from "./details";
import { keepsArrows, keepRowWhole, revealDetail, scrollParentOf } from "./detailsView";
import { folderOffer, gameFolderFor, installedIn, type FolderOffer } from "./openFolder";
import { useModFolders } from "../profiles/GameFolder";
import { ROW_ESTIMATE, setDensity, useDensity } from "./density";

/** More rows than this: the filter shows. */
const FILTER_FROM = 6;

type Mods = ReturnType<typeof useMods>;
/** How long a bulk action's Undo stays under the bar: longer than a plain toast's 8 s, since a player may first look at
 *  what changed (another page, the game folder notes) before deciding to undo many switches. */
const BULK_UNDO_MS = 20_000;
/** The mounted list (one at a time): what a bulk action's Undo acts through. */
let liveList: { mods: Mods } | null = null;
/** How many "Restore the mod set from before …" entries the More menu offers (the profile keeps MOD_SETS_KEPT). */
const RESTORE_SHOWN = 3;

/** The last bulk switch, for the Undo under the bar: kept outside the list (like the selection), so the list shown
 *  again within its time (back from another page, a start's bar) has it too. No toast: the strip is the one place it
 *  says what the switch did (and what it left out) and offers its Undo (HadToRegister 12-01). */
interface LastBulk { rec: BulkUndo; text: string; detail?: string; baseDetail?: string; warn?: boolean; companionPairs?: CompanionWatchPair[] }
let lastBulk: LastBulk | null = null;
const lastBulkSubs = new Set<() => void>();
function setLastBulk(next: LastBulk | null) {
  lastBulk = next;
  lastBulkSubs.forEach((f) => f());
}
function settleBulkCompanion(cur: LastBulk) {
  const rec = cur.rec;
  if (rec.changes.every((c) => rec.touched.has(changeKey(c)))) {
    forgetBulkUndo(rec);
    setLastBulk(null);
  } else {
    const next: LastBulk = { rec, text: cur.text, detail: cur.baseDetail };
    setLastBulk(next);
    setTimeout(() => { if (lastBulk === next) { forgetBulkUndo(rec); setLastBulk(null); } }, BULK_UNDO_MS);
  }
}
const subscribeLastBulk = (f: () => void) => { lastBulkSubs.add(f); return () => { lastBulkSubs.delete(f); }; };
// another profile loaded in its game: the Undo under the bar goes (shell/useMods.ts ends the record too), also when the
// first profile is loaded again within its time
onProfileSwitch((gameId, profileId) => {
  if (lastBulk && lastBulk.rec.gameId === gameId && (profileId === undefined || lastBulk.rec.profileId !== profileId)) {
    forgetBulkUndo(lastBulk.rec);
    setLastBulk(null);
  }
});
// A newer single-toggle companion notice supersedes an earlier bulk companion warning so only one companion strip shows.
subscribeCompanionOff(() => {
  const co = getCompanionOff();
  if (co && lastBulk?.warn && lastBulk.rec.gameId === co.rec.gameId && lastBulk.rec.profileId === co.rec.profileId) {
    settleBulkCompanion(lastBulk);
  }
});
/** Undo of a bulk switch, from under the bar: the strip goes, and the list as it is now undoes it. */
async function undoBulk(rec: BulkUndo, t: ReturnType<typeof useT>) {
  if (lastBulk?.rec === rec) setLastBulk(null);
  if (getCompanionOff()?.rec === rec) setCompanionOff(null);
  const res = liveList ? await liveList.mods.undoAll(rec) : { ok: false as const, why: t("mods.list.listNotOpen") };
  if (!res.ok) toast.info(t("mods.list.cantUndo"), t("mods.list.cantUndoDetail", { why: `${res.why[0].toUpperCase()}${res.why.slice(1)}` }));
  else if (res.kept) toast.info(t("mods.list.undoKept"), t("mods.list.undoKeptDetail", { count: res.kept }));
}

/** The bar's links that may go into the More menu when the bar is narrow, the first kept longest: Catalog goes first,
 *  then Engines, then Load order, and Check for updates last (HadToRegister 12-02, with the window's 1024 minimum). */
type BarLink = "order" | "updates" | "engines" | "catalog";
const KEEP_ORDER: BarLink[] = ["updates", "order", "engines", "catalog"];
const BAR_ORDER: BarLink[] = ["updates", "order", "engines", "catalog"];

/** How many of `links` (KEEP_ORDER) fit beside the bar's other actions: the actions group shows them on its line, never
 *  wrapped one by one, and the rest go into the More menu. `acts`: the group (its children are what it shows); `measure`:
 *  every link, hidden, by name (data-link), for the width of the next one to come back; `moreOwn`: the More menu has
 *  items of its own, so its button stays with every link on the bar (else the last link back takes the button's room).
 *  Checked after every render, as the window is resized (before that frame is painted), when the bar's width changes,
 *  and when an action comes, goes or changes its width; a check that changes nothing renders nothing (only a changed
 *  count does). */
function useBarFit(bar: RefObject<HTMLDivElement | null>, acts: RefObject<HTMLDivElement | null>, measure: RefObject<HTMLDivElement | null>, links: BarLink[], moreOwn: boolean): number {
  const [fit, setFit] = useState(links.length);
  const n = Math.min(fit, links.length);
  // one step (a link fewer or one more) from the count this render shows; the next render takes the next step
  const step = useRef(() => {});
  step.current = () => {
    const b = bar.current, a = acts.current, m = measure.current;
    if (!b || !a || !m) return;
    const style = getComputedStyle(a);
    const gap = parseFloat(style.columnGap) || 0;
    const kids = [...a.children].filter((k) => (k as HTMLElement).offsetParent !== null) as HTMLElement[];
    const used = kids.reduce((w, k) => w + k.getBoundingClientRect().width, 0) + gap * Math.max(0, kids.length - 1);
    const bs = getComputedStyle(b);
    // When the two groups share a single line, make the same allowance
    // for the filter chips when removing a link and when putting it back.
    const line = bs.flexWrap === "nowrap" ? a.clientWidth
      : b.clientWidth - (parseFloat(bs.paddingLeft) || 0) - (parseFloat(bs.paddingRight) || 0);
    if (used > a.clientWidth + 0.5 && n > 0) setFit(n - 1);
    else if (n < links.length) {
      const next = m.querySelector<HTMLElement>(`[data-link="${links[n]}"]`);
      // the last link back empties a menu that held only links: the More button goes, and its room is the link's
      const more = n === links.length - 1 && !moreOwn ? a.querySelector(".k-mods-more")?.closest("[data-k-menu]") : null;
      const freed = more && more.parentElement === a ? more.getBoundingClientRect().width + gap : 0;
      // the group on a line of its own when it has to: the whole bar's width is its room
      if (next && used - freed + gap + next.getBoundingClientRect().width <= line - 0.5) setFit(n + 1);
    }
  };
  useEffect(() => {
    const el = bar.current, group = acts.current;
    if (!el || !group || typeof ResizeObserver === "undefined") return;
    // the bar: its width only (its own height changes when its groups wrap, which a step just did). The width last
    // fitted for is shared by the resize event and the observer, so one width is fitted once (Sol 12-02)
    let width = -1;
    const newWidth = (w: number) => {
      if (Math.abs(w - width) < 0.01) return false;
      width = w;
      return true;
    };
    const watch = new ResizeObserver((seen) => {
      if (newWidth(seen[seen.length - 1]?.contentRect.width ?? -1)) step.current();
    });
    watch.observe(el);
    if (el.classList.contains("k-d6-subbar")) watch.observe(group);
    // the window resized: the fit is done before the frame is painted (the observers' steps come after it, so for one
    // frame the actions would overflow the bar; Sol 12-02)
    const resized = () => {
      const s = getComputedStyle(el), edge = (v: string) => parseFloat(v) || 0;
      const w = el.getBoundingClientRect().width - edge(s.paddingLeft) - edge(s.paddingRight) - edge(s.borderLeftWidth) - edge(s.borderRightWidth);
      if (newWidth(w)) flushSync(() => step.current());
    };
    window.addEventListener("resize", resized);
    // the actions themselves: one that comes, goes or changes its width. Notes and Last adds show by their own state,
    // without a render of this list or a change of the bar's width (Sol 12-02: Notes (12) left Check for updates cut off)
    const widths = new WeakMap<Element, number>();
    const sized = new ResizeObserver((seen) => {
      let changed = false;
      for (const e of seen) {
        if (widths.get(e.target) !== e.contentRect.width) changed = true;
        widths.set(e.target, e.contentRect.width);
      }
      if (changed) step.current();
    });
    const kids = new Set<Element>();
    const track = () => {
      for (const k of kids) if (k.parentElement !== group) { kids.delete(k); sized.unobserve(k); }
      for (const k of group.children) if (!kids.has(k)) { kids.add(k); sized.observe(k); }
    };
    track();
    const comings = new MutationObserver(() => { track(); step.current(); });
    comings.observe(group, { childList: true });
    return () => { watch.disconnect(); window.removeEventListener("resize", resized); sized.disconnect(); comings.disconnect(); };
  }, [bar, acts]);
  useLayoutEffect(() => step.current(), [links.length, moreOwn]);
  return n;
}

const VIRTUALIZE_FROM = 50;
/** (33.23) How long after a held Up/Down/Home/End's last repeat the details panel catches up with the focused row. */
const HOLD_FOLLOW_MS = 120;
/** The Active Loadout's rows rose in once already this session (33.12 R3): never again. */
let loadoutEntered = false;


/** Hearth Dusk's lit count ("4 of 9 lit"). (33.12 Round 4 E4) A forge streak gleams it gold for 1.2 s, and at ten it says
 *  so for 2 s (shell/forgeEggs.ts noteModsLit). Its own component: the streak re-renders the chip alone. */
function LitCount({ on, total }: { on: number; total: number }) {
  const t = useT();
  const gleam = useForgeEggs((s) => s.gleam);
  const streak = useForgeEggs((s) => s.streakWhisper);
  return (
    <span className="k-d6-lit-count" data-testid="lit-count" data-gleam={gleam ? "" : undefined} data-streak={streak !== null ? "" : undefined}>
      {streak !== null ? t("newLook.egg.streak", { count: streak }) : t("newLook.litCount", { on, total })}
    </span>
  );
}

export function MainList({ game, mods, running }: { game: GameInstall; mods: Mods; running: boolean }) {
  const t = useT();
  const qc = useQueryClient();
  const nexus = useNexusEnabled();
  const newLook = useNewLook();
  const addMods = useAddMods();
  const [params, setParams] = useSearchParams();
  const [text, setText] = useState(params.get("filter") ?? "");
  // (33.12 R16) "Updates · N": only the rows with an update offered (its chip in the Runs-on row; Play's "N updates")
  const [updatesOnly, setUpdatesOnly] = useState(false);
  // a row the command palette (or another page) asked to open in the inspector: `?inspect=<kind>/<id>`, kept until the
  // list has read its rows (the profile's identity change below resets the inspector)
  const [pendingInspect, setPendingInspect] = useState<string | null>(null);
  const { density, choice: densityChoice } = useDensity();
  const [searchExpanded, setSearchExpanded] = useState(false);
  const searchEl = useRef<HTMLInputElement>(null);
  useLayoutEffect(() => {
    if (searchExpanded) searchEl.current?.focus();
  }, [searchExpanded]);
  const [ackedClashesOpen, setAckedClashesOpen] = useState(false);
  const foreignClashesQuery = useForeignClashes(game, mods);
  // pairs marked OK and pairs left to their engine (kiln#343): both are in the hidden-warnings dialog
  const hiddenClashes = hiddenClashCount(foreignClashesQuery.data, mods.rows);
  const [kind, setKind] = useState<ModKind | "">("");
  const [side, setSide] = useState<RowSide | "">("");
  const [settings, setSettings] = useState<{ kind: ModKind; id: string; name: string } | null>(null);
  const [configs, setConfigs] = useState<string | null>(null);
  const [rm, setRm] = useState<RemoveTarget | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  // update notices (shell/modUpdates.tsx): words and a link per mod, shared with the Catalog page
  const updates = useModUpdates();
  // installing updates (../../modInstall): null in a build that installs none, and until the check has answered
  const mi = useModInstall(game, mods);
  const [checking, setChecking] = useState(false);
  const [source, setSource] = useState<{ kind: ModKind; id: string; name: string } | null>(null);
  const [replaceConfirm, setReplaceConfirm] = useState<{ message: string; run: () => Promise<void> } | null>(null);
  const [detailKey, setDetailKey] = useState<string | null>(null);
  // the details panel's catch-up after a held key (keys(), HOLD_FOLLOW_MS), dropped with the page
  const holdFollow = useRef(0);
  useEffect(() => () => clearTimeout(holdFollow.current), []);
  const pid = mods.profileId;
  // " (replaced DLL, 15 Nov)" after the version of a build a DLL replacement made
  const replacedNote = (r: ModRow) => {
    const label = replacementLabel(r.lib?.versions.find((v) => v.version === r.entry?.version && v.hash === r.entry?.hash));
    return label ? ` (${label})` : "";
  };
  const replaceDll = async (r: ModRow) => {
    if (!pid || !r.kind || !r.entry) return;
    try {
      const paths = await pickPaths({ multiple: false, filters: [{ name: t("mods.list.windowsDll"), extensions: ["dll"] }], title: t("mods.list.replaceDllTitle"), kind: "replaceDll" });
      if (!paths?.length || !(await mods.edit.flush())) return;
      const entry = { kind: r.kind, id: r.id, version: r.entry.version, hash: r.entry.hash };
      const run = async (confirmed: boolean) => {
        setBusy(r.key);
        try {
          const result = await api.libraryReplaceDll(pid, entry, paths[0], confirmed);
          await Promise.all([qc.invalidateQueries({ queryKey: ["library_list"] }), qc.invalidateQueries({ queryKey: qk.profile(pid) }),
            qc.invalidateQueries({ queryKey: ["profile_resolve"] }), qc.invalidateQueries({ queryKey: ["found_scan"] })]);
          toast.ok(t("mods.list.replacedDll", { name: labelOf(r) }), result.notices.join(" ") || undefined);
        } catch (e) {
          const err = e as { message?: string; detail?: { replaceDllConfirmation?: boolean } };
          if (!confirmed && err.detail?.replaceDllConfirmation) setReplaceConfirm({ message: err.message ?? t("mods.list.confirmReplacement"), run: () => run(true) });
          else toast.error(e, t("mods.list.replaceDllFailed", { name: labelOf(r) }));
        } finally { setBusy(null); }
      };
      await run(false);
    } catch (e) { toast.error(e, t("mods.list.openDllFailed")); }
  };
  const cfg = useQuery({ queryKey: qk.configs({ profile: pid ?? "" }), queryFn: () => api.configList({ profile: pid! }), enabled: !!pid });
  const withConfig = useMemo(() => new Set((cfg.data ?? []).map((f) => f.mod).filter(Boolean) as string[]), [cfg.data]);
  // the mods the launcher cooks for this game (models, animations, sounds made from the game): "Cook again" in their menu
  const cook = useQuery({ queryKey: ["cook_plan", game.id], queryFn: () => api.cookPlan(game.id) });
  const cookable = useMemo(() => new Map((cook.data ?? []).map((j) => [j.id, j])), [cook.data]);
  // the mod the background cook works on now (it is cooked when it is installed: shell/cookAhead.tsx)
  const cookingAhead = useCookingAhead(game.id);
  // where each mod is installed in this game: what "Open folder" opens (pages/mods/openFolder.ts)
  const folders = useModFolders(game.id, pid).data;
  const visibleRows = useMemo(() => mods.displayRows ?? displayRows(mods.rows), [mods.displayRows, mods.rows]);
  const rowsByKey = useMemo(() => new Map(mods.rows.map((x) => [x.key, x])), [mods.rows]);
  const updatesMap = useMemo(() => {
    const m = new Map<string, ReturnType<typeof statusOf>>();
    // (until the profile is there no row knows which version it has, and every mod looks like one of the Library alone)
    if (!mods.loading) for (const s of updates.data?.mods ?? []) m.set(`${s.libraryRef.kind}:${s.libraryRef.id}`, s);
    return m;
  }, [updates.data, mods.loading]);
  const updateOf = (k: ModKind | null | undefined, id: string) => (k ? updatesMap.get(`${k}:${id}`) : undefined);
  const kinds = useMemo(() => kindsOf(visibleRows), [visibleRows]);
  const many = newLook || !!text || visibleRows.length > FILTER_FROM;
  // where it runs (server, both, client): its chips show while the mods run in more than one place; a choice whose
  // mods are all gone (removed, or another profile) is not kept, as it could not be seen or cleared
  const sides = useMemo(() => sidesOf(visibleRows), [visibleRows]);
  const sideNow = many ? sideAsShown(side, sides) : "";
  const named = useMemo(() => filterRows(visibleRows, many ? text : "", many ? kind : ""), [visibleRows, many, text, kind]);
  const sideCount = useMemo(() => sideCounts(named), [named]);
  // a row with an update offered for it (or for its paired settings companion): what "Updates · N" keeps
  const offered = useMemo(() => {
    const has = (r: ModRow | null | undefined) => !!(r?.lib && (mi && r.entry ? mi.offered(r)
      : availableUpdate(r.kind ? updatesMap.get(`${r.kind}:${r.id}`) : undefined, r.entry?.version)));
    return (r: ModRow) => has(r) || has(r.pairedCompanion);
  }, [updatesMap, mi]);
  const updatesHere = useMemo(() => named.filter(offered).length, [named, offered]);
  const updatesAll = useMemo(() => visibleRows.filter(offered).length, [visibleRows, offered]);
  const updatesNow = many && updatesOnly;
  const shown = useMemo(() => {
    const bySide = sideNow ? filterRows(named, "", "", sideNow) : named;
    return updatesNow ? bySide.filter(offered) : bySide;
  }, [named, sideNow, updatesNow, offered]);
  // a choice that no longer shows ends, so it does not come back by itself when the list grows again
  useEffect(() => { if (side && !sideNow) setSide(""); }, [side, sideNow]);
  // every offered update taken: the Updates filter ends with the last one (its chip goes with it)
  useEffect(() => { if (updatesOnly && updates.data && !mods.loading && updatesAll === 0) setUpdatesOnly(false); }, [updatesOnly, updates.data, mods.loading, updatesAll]);
  const loaded = !!mods.profile;
  // "Also remove paired Kiln settings": checked by default so removing a paired entry cleans up both halves
  const [rmIncludeCompanion, setRmIncludeCompanion] = useState(true);
  const check = useRemoveCheck(rm, pid, rmIncludeCompanion);

  useEffect(() => {
    const filter = params.get("filter");
    setText(filter ?? "");
    if (filter) { setKind(""); setSide(""); setUpdatesOnly(false); }
    // one-shot asks in the address (the command palette, Play's "N updates"): taken, then dropped from it, so the same
    // ask made again is a new address
    const show = params.get("show"), inspect = params.get("inspect");
    if (show === "updates") { setText(""); setKind(""); setSide(""); setUpdatesOnly(true); }
    // (its row must not be filtered away)
    if (inspect) { setKind(""); setSide(""); setUpdatesOnly(false); setPendingInspect(inspect); }
    if (show || inspect) {
      const next = new URLSearchParams(params);
      next.delete("show");
      next.delete("inspect");
      setParams(next, { replace: true });
    }
  }, [params, setParams]);
  // All on / All off: the rows shown now (the filter narrows them), one save, Undo under the bar
  const filtered = shown.length !== visibleRows.length;
  const planOn = useMemo(() => bulkPlan(shown, true, mods.profile), [shown, mods.profile]);
  const planOff = useMemo(() => bulkPlan(shown, false, mods.profile), [shown, mods.profile]);
  const bulkTitle = (on: boolean) => {
    const p = on ? planOn : planOff;
    if (!loaded) return t("mods.list.loadProfileFirst");
    const n = p.change.filter((c) => !c.companion).length;
    const total = shown.length;
    const what = n
      ? on ? (filtered ? t("mods.list.bulkOnFiltered", { count: n, total }) : t("mods.list.bulkOnAll", { count: n, total }))
        : (filtered ? t("mods.list.bulkOffFiltered", { count: n, total }) : t("mods.list.bulkOffAll", { count: n, total }))
      : on ? (filtered ? t("mods.list.everyOnFiltered") : t("mods.list.everyOnAll"))
        : (filtered ? t("mods.list.everyOffFiltered") : t("mods.list.everyOffAll"));
    return p.left.length ? `${what} ${t("mods.list.cantSwitch", { count: p.left.length, why: [...new Set(p.left.map((l) => l.why))].join("; ") })}` : what;
  };
  // the Undo runs on the list as it is when pressed (its profile, its save queue), never on this render's copy
  const here = useRef({ mods });
  here.current.mods = mods;
  useEffect(() => {
    const me = here.current;
    liveList = me;
    return () => { if (liveList === me) liveList = null; };
  }, []);
  const sharedNames = useMemo(() => crossEngineNames(visibleRows), [visibleRows]);
  const allSharedNames = useMemo(() => crossEngineNames(mods.rows), [mods.rows]);
  const labelOf = (r: ModRow) => rowLabel(r, sharedNames);
  const fullLabelOf = (r: ModRow) => rowLabel(r, allSharedNames);
  /** A bulk switch done: what it did and its Undo at once, under the bar, for BULK_UNDO_MS or until the next one. */
  const offerUndo = (undo: BulkUndo, text: string, detail?: string, opts?: { warn?: boolean; persist?: boolean; baseDetail?: string; companionPairs?: CompanionWatchPair[] }) => {
    if (lastBulk && lastBulk.rec !== undo) forgetBulkUndo(lastBulk.rec);
    const mine: LastBulk = { rec: undo, text, detail, baseDetail: opts?.baseDetail, warn: opts?.warn, companionPairs: opts?.companionPairs };
    setLastBulk(mine);
    if (!opts?.persist) setTimeout(() => { if (lastBulk === mine) { forgetBulkUndo(mine.rec); setLastBulk(null); } }, BULK_UNDO_MS);
  };
  /** All on / All off, and the selection's Switch on / Switch off: the same plan, one save, the same Undo. */
  const switchRows = (rows: ModRow[], on: boolean, scope: "all" | "shown" | "selected") => {
    const r = mods.setAll(rows, on, scope);
    if (!r?.undo) return;
    const { plan, undo, companionOff: leftBehind } = r;
    const n = plan.change.filter((c) => !c.companion).length || plan.change.length;
    // (33.12 Round 4 E4) a bulk switch-on counts toward the forge streak
    if (on) noteModsLit(n);
    const left = plan.left.length ? t("mods.list.leftOut", { count: plan.left.length, why: [...new Set(plan.left.map((l) => l.why))].join("; ") }) : undefined;
    if (!on && leftBehind.length) {
      const msg = switchOffCompanionMessage(leftBehind, allSharedNames);
      offerUndo(undo, t("mods.list.switchedOff", { count: n }), [msg.detail, left].filter(Boolean).join(" "), {
        warn: true, persist: true, baseDetail: left, companionPairs: companionWatchPairs(leftBehind),
      });
    } else {
      offerUndo(undo, on ? t("mods.list.switchedOn", { count: n }) : t("mods.list.switchedOff", { count: n }), left);
    }
  };
  const setAll = (on: boolean) => switchRows(shown, on, filtered ? "shown" : "all");
  /** "Restore the mod set from before …" (the More menu). */
  const restore = (set: ModSet) => {
    const r = mods.restoreSet(set);
    if (!r?.undo) return;
    const gone = r.plan.gone ? t("mods.list.restoreGone", { count: r.plan.gone }) : undefined;
    offerUndo(r.undo, t("mods.list.restored", { count: r.plan.change.length }), gone);
  };
  const bulk = useSyncExternalStore(subscribeLastBulk, () => lastBulk, () => lastBulk);
  const undoHere = bulk && pid && bulk.rec.gameId === game.id && bulk.rec.profileId === pid && !bulk.rec.over ? bulk : null;
  const companionOff = useSyncExternalStore(subscribeCompanionOff, getCompanionOff, getCompanionOff);
  const companionOffHere = companionOff && pid && companionOff.rec.gameId === game.id && companionOff.rec.profileId === pid && !companionOff.rec.over
    ? companionOff : null;
  useEffect(() => {
    if (!mods.loading && mods.rows.length > 0 && companionOffHere && !companionOffStillApplies(companionOffHere, mods.rows)) {
      forgetBulkUndo(companionOffHere.rec);
      setCompanionOff(null);
    }
  }, [mods.loading, mods.rows, companionOffHere]);
  useEffect(() => {
    if (!mods.loading && mods.rows.length > 0 && undoHere?.companionPairs && !companionOffStillApplies(undoHere.companionPairs, mods.rows)) {
      settleBulkCompanion(undoHere);
    }
  }, [mods.loading, mods.rows, undoHere]);

  // ---- the selection (shell/selection.ts): one loaded profile's in one game, kept outside the list, so a hidden list
  // (a start's bar) gets it back; another profile loaded meanwhile (or one made again under the same id) has none ----
  const owner = ownerOf(pid, mods.profile);
  const { sel, note: selNote } = useOwnedSelection(game.id, owner);
  // "Use <version>" in the dialog of an update from a Crucible pack (shell/CrucibleUpdate.tsx), in this list's profile
  useListProfile(loaded ? `${game.id}\n${owner}` : null, (ref) => {
    const r = rowsByKey.get(`${ref.kind}/${ref.id}`);
    if (r) mods.setVersion(r, ref.version, ref.hash);
  });
  const order = shown.map((r) => r.key);
  const orderKey = order.join("\n");
  const read = !mods.loading && visibleRows.length > 0; // not read yet (or between two reads): nothing is let go
  useEffect(() => {
    pruneSelection(game.id, owner, orderKey ? orderKey.split("\n") : [], read, true);
  }, [orderKey, read, game.id, owner]);
  const picked = pickSelected(sel, shown);
  const selecting = picked.length > 0;
  const choose = (key: string, shift: boolean) => setSelection(game.id, owner, shift ? selectRange(sel, key, order) : toggleSelected(sel, key));
  const clearSel = () => setSelection(game.id, owner, NONE);
  // the list's own shortcuts: only for a key pressed on the list itself (its rows and their controls), never for one
  // that bubbles here through React from a portalled menu or dialog, nor in the filter or another field; an event they
  // do not handle goes on untouched
  const detailMod = resolveDetailRow(shown, detailKey);
  const detailVisible = !detailKey || detailMod !== null;
  useEffect(() => {
    if (!mods.loading && !detailVisible) setDetailKey(null);
  }, [mods.loading, detailVisible]);
  const toggleDetail = (key: string) => setDetailKey((cur) => toggleDetailKey(cur, key));
  const openDetails = (key: string) => {
    setDetailKey(key);
    // preventScroll: the panel is put in sight by the layout effect below (with its row), not by the focus
    const focusClose = () => {
      listEl.current?.parentElement?.querySelector<HTMLButtonElement>("[data-testid='mod-details-close']")?.focus({ preventScroll: true });
    };
    if (typeof requestAnimationFrame === "function") requestAnimationFrame(focusClose);
    else focusClose();
  };
  const closeDetails = (restoreFocus = false) => {
    const key = detailKey;
    setDetailKey(null);
    if (restoreFocus && key) {
      const focusRow = () => {
        const btns = listEl.current?.querySelectorAll<HTMLButtonElement>("button.k-mod-name");
        const match = btns ? [...btns].find((b) => b.dataset.modKey === key) : null;
        match?.focus();
      };
      if (typeof requestAnimationFrame === "function") requestAnimationFrame(focusRow);
      else focusRow();
    }
  };

  const listEl = useRef<HTMLUListElement>(null);
  // A mod removed (from its More menu or the details panel): the dialog gives the focus back to the button that opened
  // it, which goes with the row (or with the panel, which closes when its row goes), so the focus would fall to the page.
  // It goes to the row that took the removed one's place, else the list's first. (Passive effects: the dialog's
  // clean-up, which hands the focus back, runs before this one.)
  const refocusAfterRemove = useRef<{ removed: string; next: string | null; preferDetail?: boolean } | null>(null);
  useEffect(() => {
    const after = refocusAfterRemove.current;
    if (rm || !after) return;
    refocusAfterRemove.current = null;
    const at = document.activeElement as HTMLElement | null;
    const lost = !at || at === document.body || !!at.closest(".k-mod-detail")
      || at.closest("li.k-mod")?.querySelector<HTMLElement>("button.k-mod-name")?.dataset.modKey === after.removed;
    if (!lost) return;
    if (after.preferDetail) {
      const closeBtn = listEl.current?.parentElement?.querySelector<HTMLButtonElement>("[data-testid='mod-details-close']");
      if (closeBtn) { closeBtn.focus(); return; }
    }
    const names = [...(listEl.current?.querySelectorAll<HTMLButtonElement>("button.k-mod-name") ?? [])].filter((b) => b.dataset.modKey !== after.removed);
    (names.find((b) => b.dataset.modKey === after.next) ?? names[0])?.focus();
  }, [rm]);
  // The panel takes room the list had (its width beside it, its height under it): the row it shows is put back in the
  // list's view, and in the column's (a short window), before the frame is painted, so a row low in the list is never
  // left behind the panel or below the fold (./detailsView.ts)
  const inspectedKey = detailMod?.key ?? null;
  useLayoutEffect(() => {
    if (!inspectedKey) return;
    const list = listEl.current;
    const row = list?.querySelector<HTMLElement>("li.inspected");
    if (!list || !row) return;
    revealDetail(list, row, list.parentElement?.querySelector<HTMLElement>(".k-mod-detail") ?? null);
    // while it shows: the list can get shorter under the row, or be pushed down in a short window's scrolling column
    // (the undo strip after a switch, the summary over the list, the window), and a row in sight is kept in sight with
    // the panel (one the player scrolled away stays away). Observed: the list and the column's children.
    if (typeof ResizeObserver === "undefined") return;
    const column = scrollParentOf(list);
    const ro = new ResizeObserver(() => {
      const r = list.querySelector<HTMLElement>("li.inspected");
      if (r) keepRowWhole(list, r, list.parentElement?.querySelector<HTMLElement>(".k-mod-detail") ?? null);
    });
    ro.observe(list);
    // A toggle can add a note to this row without resizing the list.
    ro.observe(row);
    for (const el of column ? [...column.children] : [list.closest(".k-mods")]) if (el) ro.observe(el);
    return () => ro.disconnect();
  }, [inspectedKey]);
  // WebKit leaves focus on the body after a pointer presses a button.
  // Keep Escape local to the inspector when no other control took focus.
  useEffect(() => {
    if (!newLook || !inspectedKey) return;
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented || event.target !== document.body
          || event.ctrlKey || event.metaKey || event.altKey || document.querySelector('[role="dialog"], [role="menu"]')) return;
      setDetailKey(null);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [newLook, inspectedKey]);
  const keys = (e: KeyboardEvent) => {
    const el = e.target as HTMLElement;
    if (el.closest('[role="menu"], [role="dialog"]')) return;
    if (/^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName) || el.isContentEditable) return;
    const inList = !!listEl.current?.contains(el);
    const inDetail = !!el.closest(".k-mod-detail");
    if (e.key === "Escape" && !e.ctrlKey && !e.metaKey && !e.altKey) {
      const action = nextDetailEscapeAction({
        inDetail,
        inList,
        selecting,
        hasDetail: !!detailMod,
      });
      if (action === "close-and-focus") { e.preventDefault(); closeDetails(true); }
      else if (action === "clear-selection") { e.preventDefault(); clearSel(); }
      else if (action === "close") { e.preventDefault(); setDetailKey(null); }
      return;
    }
    if (inList && (e.ctrlKey || e.metaKey) && !e.altKey && (e.key === "a" || e.key === "A") && order.length) { e.preventDefault(); setSelection(game.id, owner, selectAll(order)); return; }
    // Up/Down (and Home/End) go from row to row on the same kind of control, in both looks (33.23: Classic too), and
    // Tab past the last row the virtual list has drawn goes on into the next one (it is scrolled to first). From the
    // details panel, a control with no arrows of its own (its buttons and links) hands them to the list: they go on
    // from the row it shows. The panel follows the row they go to.
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    const li = inList ? el.closest<HTMLElement>("li.k-mod") : null;
    const fromDetail = !li && inDetail && !!detailMod && !keepsArrows(el);
    if (!li && !fromDetail) return;
    // a row asked for and not drawn yet (keys faster than the virtual list draws): the keys go on from it, not from the
    // row that still has the focus, so none is lost
    const pending = e.key === "Tab" ? null : pendingRow.current;
    const pos = pending ? pending.pos : li ? Number(li.dataset.pos) : shown.indexOf(detailMod!);
    if (!Number.isFinite(pos) || pos < 0) return;
    const sel = pending ? pending.sel : !li ? "button.k-mod-name" : arrowCol.current?.el === el ? arrowCol.current.sel
      : el.matches("button.k-mod-switch") ? "button.k-mod-switch" : el.matches("button.k-mod-check") ? "button.k-mod-check" : "button.k-mod-name";
    const to = e.shiftKey ? null : rowStep(e.key, pos, shown.length);
    if (to !== null) {
      // held at the first and last row: the list does not scroll away from the row that has the keyboard
      e.preventDefault();
      if (to !== pos || !li) focusRow(to, sel);
      const next = shown[to];
      if (holdFollow.current) { clearTimeout(holdFollow.current); holdFollow.current = 0; }
      if (detailMod && next && next.key !== detailMod.key) {
        // a held key (the key's repeats) moves the focus at once and the panel once it is let go: no re-render and no
        // crossfade (SwapFade copies the whole panel) per repeat. A click on a row drops the catch-up, and a panel
        // closed meanwhile (Escape) stays closed.
        if (e.repeat) {
          holdFollow.current = window.setTimeout(() => {
            holdFollow.current = 0;
            setDetailKey((cur) => (cur ? next.key : cur));
          }, HOLD_FOLLOW_MS);
        } else setDetailKey(next.key);
      }
    } else if (e.key === "Tab" && virtualize && li) {
      dropPendingRow();
      const stops = [...li.querySelectorAll<HTMLElement>("button, a[href], input, select, textarea, [tabindex]")]
        .filter((x) => x.tabIndex >= 0 && !(x as HTMLButtonElement).disabled && x.getClientRects().length > 0);
      const to = pos + (e.shiftKey ? -1 : 1);
      if (el === (e.shiftKey ? stops[0] : stops[stops.length - 1]) && to >= 0 && to < shown.length
          && !listEl.current?.querySelector(`li.k-mod[data-pos="${to}"]`)) {
        e.preventDefault();
        focusRow(to);
      }
    }
  };
  const selectedSet = useMemo(() => new Set(sel.keys), [sel.keys]);
  const selOn = useMemo(() => (picked.length ? bulkPlan(picked, true, mods.profile) : { change: [], left: [] }), [picked, mods.profile]);
  const selOff = useMemo(() => (picked.length ? bulkPlan(picked, false, mods.profile) : { change: [], left: [] }), [picked, mods.profile]);
  const toRemove = picked.filter(removable);
  const skipRemove = picked.length - toRemove.length;
  const [removing, setRemoving] = useState<ModRow[] | null>(null);
  const check2 = useRemoveMany(removing ?? [], pid, !!removing);
  // "Remove its settings too": unchecked each time the dialog opens (the settings stay by default)
  const [rmSettings, setRmSettings] = useState(false);
  useEffect(() => { setRmSettings(false); setRmIncludeCompanion(true); }, [rm, removing]);
  // Profile-local controls end at the identity change, never at a later data refresh.
  useLayoutEffect(() => {
    setText(params.get("filter") ?? ""); setKind(""); setSide("");
    setSettings(null); setConfigs(null); setRm(null); setRemoving(null);
    setSource(null); setReplaceConfirm(null); setAckedClashesOpen(false);
    setDetailKey(null);
  }, [game.id, pid]);
  const skipLine = (p: ReturnType<typeof bulkPlan>) => (p.left.length ? ` ${t("mods.list.skipped", { count: p.left.length, why: [...new Set(p.left.map((l) => l.why))].join("; ") })}` : "");
  const selTitle = (on: boolean) => {
    const p = on ? selOn : selOff;
    if (!loaded) return t("mods.list.loadProfileFirst");
    const n = p.change.filter((c) => !c.companion).length;
    const total = picked.length;
    return `${n ? (on ? t("mods.list.selOn", { count: n, total }) : t("mods.list.selOff", { count: n, total })) : (on ? t("mods.list.selEveryOn") : t("mods.list.selEveryOff"))}${skipLine(p)}`;
  };
  const removeTitle = running ? t("mods.list.closeGameFirst") : `${t("mods.list.selRemove", { count: toRemove.length, total: picked.length })}${skipRemove ? ` ${t("mods.list.skipped", { count: skipRemove, why: notRemovableText() })}` : ""}`;

  const pick = async () => {
    try {
      const paths = await pickPaths({ multiple: true, filters: MOD_FILE_FILTERS, title: t("mods.list.addMods"), kind: "addMods" });
      if (paths?.length) await addMods(paths, game);
    } catch (e) { toast.error(e, t("mods.list.openFilesFailed")); }
  };

  const fixFound = async (r: ModRow) => {
    const f = r.found;
    if (!f || !pid) return;
    if (f.fix === "dropins" && f.kind) { const k = f.kind; mods.edit.update((p) => withDropin(p, k, true)); return; }
    if (f.fix !== "add") return;
    setBusy(r.key);
    try {
      const rep = await runTask<AddReport>(() => api.foundAdd(game.id, pid, f.path), { quiet: true });
      const skipped = rep.import.skipped[0];
      offerAdded(qc, game, rep);
      notifyAdd(rep);
      if (!rep.added.length && !rep.already.length && skipped) toast.error({ code: "refused", message: skipped.reason }, t("mods.list.libraryRefused", { name: labelOf(r) }));
      else toast.ok(t("mods.list.isOn", { name: labelOf(r) }), rep.applied ? t("mods.list.writtenToGame") : undefined);
    } catch (e) {
      toast.error(e, t("mods.list.addFailed", { name: labelOf(r) }));
    } finally {
      setBusy(null);
      void qc.invalidateQueries({ queryKey: ["found_scan"] });
      void qc.invalidateQueries({ queryKey: qk.profile(pid) });
      void qc.invalidateQueries({ queryKey: ["library_list"] });
    }
  };

  /** "Use the changed files" of a mod changed in its Library folder. */
  const takeChanged = async (r: ModRow) => {
    if (!r.changed) return;
    setBusy(r.key);
    try { await takeOver(qc, r.changed, labelOf(r)); } finally { setBusy(null); }
  };

  /** Open folder (the mod's own folder in the game, when it has one), Open library copy (always, when the Library has it; the
   *  one entry when there is no folder in the game, and its tooltip says so) and Open game folder (mods that write files next
   *  to enshrouded.exe). */
  const openThis = (path: string, base?: string) => () => { void api.appOpenPath(path, base).catch((e) => toast.error(e)); };
  /** What the row's menu and its details panel offer for the folders of a mod. */
  const offerOf = (r: ModRow): FolderOffer => {
    if (r.found) {
      // a mod found in the game folder is installed there: its folder is the one it opens
      return folderOffer({ installed: r.found.path, base: game.path, gameFolder: gameFolderFor(folders, r.found.kind, game.path) });
    }
    const versions = r.lib?.versions ?? [];
    const cur = r.entry?.version ?? versions[0]?.version;
    const library = versions.find((v) => v.version === cur)?.folder ?? versions[0]?.folder;
    return folderOffer({ installed: installedIn(folders, r.kind, r.id), library, gameFolder: gameFolderFor(folders, r.kind, game.path) });
  };
  /** `skipOpen`: the inspector has its own Open folder button (33.12 R7), so its ⋯ menu leaves it out. */
  const folderItems = (o: FolderOffer, skipOpen = false): MenuItem[] => [
    ...(o.open && !skipOpen ? [{ label: t("mods.list.openFolder"), title: t("mods.list.openFolderHint"), onSelect: openThis(o.open.path, o.open.base) }] : []),
    ...(o.library ? [{ label: t("mods.list.openLibrary"), title: o.open ? t("mods.list.openLibraryHint") : t("mods.list.openLibraryNoFolderHint"), onSelect: openThis(o.library) }] : []),
    ...(o.gameFolder ? [{ label: t("mods.list.openGameFolder"), title: t("mods.list.openGameFolderHint"), onSelect: openThis(o.gameFolder) }] : []),
  ];

  const removeTargetFor = (r: ModRow, version: string | null): RemoveTarget => {
    const comp = r.pairedCompanion;
    const candidate: RemoveTarget = { row: r, version };
    return {
      row: r,
      version,
      companion: comp && removable(comp) && !isUnusedVersionRemoval(candidate) ? comp : null,
    };
  };

  const menu = (r: ModRow, inInspector = false): MenuItem[] => {
    const details = inInspector ? [] : [{ label: t("mods.details.menuItem"), onSelect: () => openDetails(r.key) }];
    if (r.found) {
      const f = r.found;
      return [
        ...details,
        ...(f.fix === "dropins" && f.kind ? [{ label: t("mods.list.loadDropins", { kind: KIND_SHORT[f.kind] }), onSelect: () => void fixFound(r) }] : []),
        ...(f.fix === "add" ? [{ label: t("mods.list.addToMyMods"), onSelect: () => void fixFound(r) }] : []),
        ...folderItems(offerOf(r), inInspector && newLook),
      ];
    }
    const versions = r.lib?.versions ?? [];
    const cur = r.entry?.version ?? versions[0]?.version;
    const comp = r.pairedCompanion ?? null;
    const compCur = comp ? (comp.entry?.version ?? comp.lib?.versions[0]?.version) : undefined;
    const sw: MenuItem[] = loaded && (r.entry || r.lib) ? [{ label: r.on ? t("mods.list.switchOff") : t("mods.list.switchOn"), onSelect: () => { mods.toggle(r, !r.on); if (!r.on) noteModsLit(1); } }] : [];
    const compToggleLabel = comp
      ? r.on
        ? (comp.on ? t("companions.menuTurnOff") : t("companions.menuTurnOn"))
        : (r.companionOptedOut ? t("companions.menuInclude") : t("companions.menuKeepOff"))
      : "";
    const compToggleTarget = comp ? (r.on ? !comp.on : !!r.companionOptedOut) : false;
    const runningHint = running ? t("mods.list.closeGameFirst") : undefined;
    const busyHint = busy ? t("contextMenu.busy") : undefined;
    const compItems: MenuItem[] = comp ? [
      // (kiln#317) a companion found in the game folder is read-only: the launcher has no switch for it
      ...(loaded && !comp.found ? [{ label: compToggleLabel, onSelect: () => mods.toggleCompanion(r, comp, compToggleTarget) }] : []),
      ...(comp.changed ? [{ label: changedFilesLabel(), disabled: running || !!busy, title: runningHint ?? busyHint, onSelect: () => void takeChanged(comp) }] : []),
      ...(withConfig.has(comp.id) && withConfig.has(r.id) ? [{ label: t("companions.menuConfigs"), onSelect: () => setConfigs(comp.id) }] : []),
      ...(comp.kind === "kiln" && comp.on && cookable.has(comp.id) ? [{ label: t("mods.list.cookAgain"), disabled: running, title: runningHint,
        onSelect: () => void cookAgain(game.id, comp.id, fullLabelOf(comp)).then(() => qc.invalidateQueries({ queryKey: ["cook_plan"] })) }] : []),
      ...otherVersions(comp.lib, compCur).map((v) => ({ label: t("companions.menuUseVersion", { version: v.version }), disabled: !loaded, title: !loaded ? t("mods.list.loadProfileFirst") : undefined, onSelect: () => mods.setVersion(comp, v.version, v.hash) })),
      ...(comp.kind && comp.entry && pid ? rollbackTargets(comp.lib, comp.entry, pid).map((v) => ({
        label: t("companions.menuRollBack", { version: v.version }), disabled: !!busy, title: busyHint,
        onSelect: () => void rollBack(qc, game.id, pid, comp.kind!, comp.id, fullLabelOf(comp), v, mods.edit.flush),
      })) : []),
      ...(comp.kind && comp.lib ? [{ label: t("companions.menuUpdates"), onSelect: () => setSource({ kind: comp.kind!, id: comp.id, name: fullLabelOf(comp) }) }] : []),
      ...(removable(comp) ? [{ label: t("companions.menuRemoveOnly"), danger: true, disabled: running, title: runningHint, onSelect: () => setRm({ row: comp, version: null }) }] : []),
    ] : [];
    if (compItems.length) compItems[0] = { ...compItems[0], sep: true };
    return [
      ...(r.changed ? [{ label: changedFilesLabel(), disabled: running || !!busy, title: runningHint ?? busyHint, onSelect: () => void takeChanged(r) }] : []),
      ...sw,
      ...(canReplaceDll(r.kind, !!r.lib, !!r.entry && !!pid) ? [{ label: t("mods.list.replaceDllMenu"), disabled: !!busy || !api.isTauri(), title: !api.isTauri() ? t("contextMenu.desktop") : busyHint, onSelect: () => void replaceDll(r) }] : []),
      ...(r.kind && r.entry && SETTINGS_KINDS.includes(r.kind) ? [{ label: t("mods.list.settings"), onSelect: () => setSettings({ kind: r.kind!, id: r.id, name: labelOf(r) }) }] : []),
      ...(withConfig.has(r.id) ? [{ label: t("mods.list.configs"), onSelect: () => setConfigs(r.id) }]
        : comp && withConfig.has(comp.id) ? [{ label: t("mods.list.configs"), onSelect: () => setConfigs(comp.id) }] : []),
      ...(r.kind === "kiln" && r.on && cookable.has(r.id) ? [{ label: t("mods.list.cookAgain"), disabled: running, title: runningHint,
        onSelect: () => void cookAgain(game.id, r.id, labelOf(r)).then(() => qc.invalidateQueries({ queryKey: ["cook_plan"] })) }] : []),
      ...otherVersions(r.lib, cur).map((v) => ({ label: t("mods.list.useVersion", { version: v.version }), disabled: !loaded, title: !loaded ? t("mods.list.loadProfileFirst") : undefined, onSelect: () => mods.setVersion(r, v.version, v.hash) })),
      // an earlier version an update kept, with its settings (shell/rollback.ts); the one the update list goes back to
      // is that list's own entry
      ...(r.kind && r.entry && pid ? rollbackTargets(r.lib, r.entry, pid).filter((v) => { const back = mi?.back(r); return !back || back.version !== v.version || back.hash !== v.hash; }).map((v) => ({ label: v.version === r.entry!.version ? t("mods.list.rollBackEarlier", { version: v.version }) : t("mods.list.rollBack", { version: v.version }), disabled: !!busy, title: busyHint,
        onSelect: () => void rollBack(qc, game.id, pid, r.kind!, r.id, labelOf(r), v, mods.edit.flush) })) : []),
      ...(mi ? mi.menu(r) : []),
      ...details,
      ...folderItems(offerOf(r), inInspector && newLook),
      ...(r.kind && r.lib ? [{ label: t("mods.list.updates"), onSelect: () => setSource({ kind: r.kind!, id: r.id, name: labelOf(r) }) }] : []),
      ...compItems,
      ...(() => {
        const distinct = [...new Set(versions.map((v) => v.version))];
        const removeVers: MenuItem[] = distinct.length > 1
          ? distinct.filter((ver) => ver !== r.entry?.version).map((ver, i) => ({
            label: t("mods.list.removeVersion", { version: ver }),
            danger: true,
            disabled: running, title: runningHint,
            sep: i === 0 && compItems.length > 0,
            onSelect: () => setRm(removeTargetFor(r, ver)),
          }))
          : [];
        return [
          ...removeVers,
          { label: t("common.remove"), danger: true, disabled: running, title: runningHint, sep: compItems.length > 0 && !removeVers.length, onSelect: () => setRm(removeTargetFor(r, null)) },
        ];
      })(),
    ];
  };

  /** The details panel's own Turn off / Remove (the row's switch and More menu stay as they were). A mod found in the
   *  game folder has neither: its fixes are on its row. */
  const detailActions = (r: ModRow): ModDetailsActions | undefined => r.found ? undefined : {
    openCopy: (path) => openThis(path, game.path)(),
    removeCopy: running || busy || !loaded ? undefined : (target) => {
      if (removable(target) && target.entry) setRm({ row: target, version: target.entry.version, companion: null, copyOnly: true });
    },
    toggle: loaded && (r.entry || r.lib) ? { on: r.on, onClick: () => { mods.toggle(r, !r.on); if (!r.on) noteModsLit(1); } } : undefined,
    remove: { disabled: running, title: running ? t("mods.list.closeGameFirst") : undefined, onClick: () => setRm(removeTargetFor(r, null)) },
  };

  /** Companion details & power-user controls for a paired gameplay row inside `ModDetails`. */
  const detailCompanion = (r: ModRow): ModDetailsCompanion | undefined => {
    const comp = r.pairedCompanion;
    if (!comp) return undefined;
    const compCur = comp.entry?.version ?? comp.lib?.versions[0]?.version;
    const toggleLabel = r.on
      ? (comp.on ? t("mods.details.turnOff") : t("mods.details.turnOn"))
      : (r.companionOptedOut ? t("companions.detailInclude") : t("companions.detailKeepOff"));
    const toggleTarget = r.on ? !comp.on : !!r.companionOptedOut;
    return {
      updateStatus: statusOf(updates.data, comp.kind, comp.id),
      folders: offerOf(comp),
      // (kiln#317) a companion found in the game folder is read-only: no switch for it
      toggle: loaded && !comp.found ? { label: toggleLabel, onClick: () => mods.toggleCompanion(r, comp, toggleTarget) } : undefined,
      configs: withConfig.has(comp.id) ? { onClick: () => setConfigs(comp.id) } : undefined,
      updates: comp.kind && comp.lib ? { onClick: () => setSource({ kind: comp.kind!, id: comp.id, name: fullLabelOf(comp) }) } : undefined,
      changed: comp.changed ? { label: busy === comp.key ? t("mods.list.takingOver") : changedFilesLabel(), disabled: running || !!busy, onClick: () => void takeChanged(comp) } : undefined,
      versions: otherVersions(comp.lib, compCur).map((v) => ({
        label: t("mods.list.useVersion", { version: v.version }),
        disabled: !loaded,
        onClick: () => mods.setVersion(comp, v.version, v.hash),
      })),
      rollbacks: comp.kind && comp.entry && pid ? rollbackTargets(comp.lib, comp.entry, pid).map((v) => ({
        label: v.version === comp.entry!.version ? t("mods.list.rollBackEarlier", { version: v.version }) : t("mods.list.rollBack", { version: v.version }),
        disabled: !!busy,
        onClick: () => void rollBack(qc, game.id, pid, comp.kind!, comp.id, fullLabelOf(comp), v, mods.edit.flush),
      })) : [],
      removeOnly: removable(comp) ? {
        disabled: running,
        title: running ? t("mods.list.closeGameFirst") : undefined,
        onClick: () => setRm({ row: comp, version: null }),
      } : undefined,
    };
  };

  // ---- the bar: links that fit, the rest and the bulk switches in the More menu ----
  const navigate = useNavigate();
  const barEl = useRef<HTMLDivElement>(null);
  const actsEl = useRef<HTMLDivElement>(null);
  const measureEl = useRef<HTMLDivElement>(null);
  const links = KEEP_ORDER.filter((l) => (l === "updates" ? visibleRows.length > 0 : l === "catalog" ? nexus : true));
  // the More menu's own items: the bulk switches (with mods listed) and the mod sets to restore
  const bulkShown = visibleRows.length > 0 && !mods.error;
  const sets = mods.error ? [] : modSetsOf(mods.profile).slice(0, RESTORE_SHOWN);
  const candidates = newLook ? (detailMod ? [] : links.filter((l) => l === "updates" || l === "order")) : links;
  const fit = useBarFit(barEl, actsEl, measureEl, candidates, newLook || bulkShown || sets.length > 0 || hiddenClashes > 0);
  // HadToRegister 12-02 (32.11, B11): Check for updates is the last link to leave the bar. In Hearth Dusk it never goes
  // into More: with the inspector open (the bar has no room for links) or once its words no longer fit (a 1024 px
  // window), it stays as an icon with its name (33.12 R4). The icon's room counts when the words come back (useBarFit
  // measures what the bar shows), so the two never take turns.
  const pinUpdates = newLook && links.includes("updates") && (!!detailMod || !candidates.slice(0, fit).includes("updates"));
  const inline: BarLink[] = pinUpdates ? ["updates", ...candidates.slice(0, fit).filter((l) => l !== "updates")] : candidates.slice(0, fit);
  const linkText = (l: BarLink): string => l === "updates" ? (checking ? t("mods.list.checking") : t("mods.list.checkUpdates"))
    : l === "order" ? t("mods.tabs.order") : l === "engines" ? t("mods.tabs.engines") : t("mods.list.catalog");
  // the links in the More menu, in the bar's order: the button names them and shows its dot (./barMore.tsx)
  const inMenu = links.filter((l) => !inline.includes(l)).sort((a, b) => BAR_ORDER.indexOf(a) - BAR_ORDER.indexOf(b));
  const moreName = moreLabel(t, inMenu.map((l) => (l === "updates" ? t("mods.list.checkUpdates") : linkText(l))));
  const fxEl = useRef<HTMLCanvasElement>(null);
  useBarGenie({ bar: barEl, acts: actsEl, measure: measureEl, fx: fxEl }, links, inline);
  const runUpdates = () => { setChecking(true); void checkNow(qc).finally(() => setChecking(false)); };
  const updatesIcon = (
    <button type="button" className="k-d6-tool-btn icon k-d6-upd-pin" data-testid="mods-check-updates" disabled={checking} aria-busy={checking || undefined}
      aria-label={t("mods.list.checkUpdates")} title={checking ? t("mods.list.checking") : t("mods.list.checkUpdates")} onClick={runUpdates}>
      <RefreshCw size={15} aria-hidden />
    </button>
  );
  const to: Record<Exclude<BarLink, "updates">, string> = { order: "/mods/order", engines: "/mods/engines", catalog: "/catalog" };
  const barLink = (l: BarLink): ReactNode => l === "updates"
    ? <button type="button" className="k-link" disabled={checking} title={t("mods.list.checkUpdatesHint")} onClick={runUpdates}>{linkText(l)}</button>
    : <Link className="k-link" to={to[l]}>{linkText(l)}</Link>;
  const setName = (s: ModSet): string => {
    const n = s.count ?? 0;
    if (s.action === "restore") return t("mods.list.setRestore");
    if (s.action !== "on" && s.action !== "off") return t("mods.list.setOther");
    const on = s.action === "on";
    if (s.scope === "shown") return on ? t("mods.list.shownOn", { count: n }) : t("mods.list.shownOff", { count: n });
    if (s.scope === "selected") return on ? t("mods.list.setSelOn", { count: n }) : t("mods.list.setSelOff", { count: n });
    return on ? t("mods.list.allOn", { count: n }) : t("mods.list.allOff", { count: n });
  };
  const setWhen = (iso: string): string => {
    const at = new Date(iso);
    const today = at.toDateString() === new Date().toDateString();
    return today ? at.toLocaleTimeString(formatLocale(), { hour: "numeric", minute: "2-digit" })
      : at.toLocaleString(formatLocale(), { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" });
  };
  const restoreItem = (s: ModSet, first: boolean): MenuItem => {
    const p: (BulkPlan & { gone: number }) | null = mods.profile ? restorePlan(mods.profile, s) : null;
    return {
      label: t("mods.list.restoreSet", { action: setName(s), time: setWhen(s.at) }), sep: first, disabled: !loaded || !p?.change.length,
      title: !loaded ? t("mods.list.loadProfileFirst") : p?.change.length ? t("mods.list.restoreSetHint", { count: p.change.length }) : t("mods.list.restoreSetSame"),
      onSelect: () => restore(s),
    };
  };
  const bulkOnCount = planOn.change.filter((c) => !c.companion).length || planOn.change.length;
  const bulkOffCount = planOff.change.filter((c) => !c.companion).length || planOff.change.length;
  const bulkItems: MenuItem[] = bulkShown ? [
    { label: filtered ? t("mods.list.shownOn", { count: bulkOnCount }) : t("mods.list.allOn", { count: bulkOnCount }), sep: true,
      disabled: !loaded || !planOn.change.length, title: bulkTitle(true), onSelect: () => setAll(true) },
    { label: filtered ? t("mods.list.shownOff", { count: bulkOffCount }) : t("mods.list.allOff", { count: bulkOffCount }),
      disabled: !loaded || !planOff.change.length, title: bulkTitle(false), onSelect: () => setAll(false) },
  ] : [];
  const moreItems: MenuItem[] = [
    ...inMenu.map((l): MenuItem => (l === "updates"
      ? { label: linkText(l), disabled: checking, title: t("mods.list.checkUpdatesHint"), onSelect: runUpdates }
      : { label: linkText(l), onSelect: () => navigate(to[l]) })),
    ...historyItems(mi, t),
    ...bulkItems,
    ...sets.map((s, i) => restoreItem(s, i === 0)),
    ...(hiddenClashes > 0 ? [{ label: t("foreignClashNotice.manageMenu", { count: hiddenClashes }), sep: true, onSelect: () => setAckedClashesOpen(true) }] : []),
    // (33.12 R16) the rows' height: a pick here is kept; without one a short window gets compact rows (./density.ts)
    ...(newLook && visibleRows.length > 0 ? [
      { label: t("newLook.density.comfortable"), icon: density === "comfortable" ? <Check aria-hidden /> : undefined, sep: true,
        title: t("newLook.density.hint"), onSelect: () => setDensity("comfortable") },
      { label: t("newLook.density.compact"), icon: density === "compact" ? <Check aria-hidden /> : undefined,
        title: densityChoice ? t("newLook.density.hint") : t("newLook.density.autoHint"), onSelect: () => setDensity("compact") },
    ] : []),
  ];

  const foundStart = useMemo(() => shown.findIndex((r) => r.found), [shown]);
  // Classic rows wrap freely and rely on native tab order across the whole list.
  const virtualize = newLook && shown.length > VIRTUALIZE_FROM;
  // (33.23) the row that has the keyboard stays drawn while the list scrolls away from it (the wheel, the scroll bar):
  // a row the virtual list let go of would take the focus with it to the page, and Down would scroll the list again
  const rowIndex = useMemo(() => new Map(shown.map((r, i) => [r.key, i])), [shown]);
  const rowIndexRef = useRef(rowIndex);
  rowIndexRef.current = rowIndex;
  const keepFocusedRow = useCallback((range: Range) => {
    const out = defaultRangeExtractor(range);
    const at = document.activeElement;
    const key = at && listEl.current?.contains(at)
      ? at.closest("li.k-mod")?.querySelector<HTMLElement>("button.k-mod-name")?.dataset.modKey : undefined;
    const i = key ? rowIndexRef.current.get(key) : undefined;
    return i === undefined || out.includes(i) ? out : [...out, i].sort((a, b) => a - b);
  }, []);
  const virtualizer = useVirtualizer({
    count: virtualize ? shown.length : 0,
    getScrollElement: () => listEl.current,
    estimateSize: () => ROW_ESTIMATE[density],
    overscan: 8,
    rangeExtractor: keepFocusedRow,
    enabled: virtualize,
  });
  // the rows change height with the density: measured again (the rows on screen re-measure themselves)
  useEffect(() => { if (virtualize) virtualizer.measure(); }, [density, virtualize, virtualizer]);
  // the control kind Up/Down asked for: a row without it (a game-folder mod has no switch) lends its name for that
  // stop, and the next row gets the asked-for kind again
  const arrowCol = useRef<{ el: HTMLElement; sel: string } | null>(null);
  /** (33.12 owner review) The row the keyboard asked for last while it is not focused yet (the virtual list draws it a
   *  frame or more later), read synchronously by the next key; and the newest focusRow's number, so an older wait that
   *  lands late never takes the focus back. Dropped when the row lands, on a click in the list, when the focus leaves
   *  the list and when the rows change. */
  const pendingRow = useRef<{ pos: number; sel: string } | null>(null);
  const focusGen = useRef(0);
  const dropPendingRow = () => {
    if (!pendingRow.current) return;
    pendingRow.current = null;
    focusGen.current++;
  };
  useEffect(() => dropPendingRow(), [shown]); // eslint-disable-line react-hooks/exhaustive-deps
  /** The keyboard into row `pos` (Arrow keys, Home/End, Tab past the last row drawn): a row the virtual list has not
   *  drawn is scrolled to first and focused once it is (33.12 R16; HadToRegister's 52 mods are a virtual list). */
  const focusRow = (pos: number, sel = "button.k-mod-name") => {
    const at = Math.max(0, Math.min(shown.length - 1, pos));
    const gen = ++focusGen.current;
    const find = () => {
      const li = listEl.current?.querySelector<HTMLElement>(`li.k-mod[data-pos="${at}"]`);
      return li?.querySelector<HTMLElement>(sel) ?? li?.querySelector<HTMLElement>("button.k-mod-name") ?? null;
    };
    const land = (el: HTMLElement) => {
      pendingRow.current = null;
      el.focus();
      arrowCol.current = { el, sel };
    };
    const now = find();
    if (virtualize) virtualizer.scrollToIndex(at, { align: "auto" });
    if (now) { land(now); return; }
    pendingRow.current = { pos: at, sel };
    let tries = 0;
    const again = () => {
      if (gen !== focusGen.current) return; // a newer key (or a click, or the focus leaving) took over
      const el = find();
      if (el) land(el);
      else if (tries++ < 12) requestAnimationFrame(again);
      else pendingRow.current = null; // never drawn: the keys go on from the focused row again
    };
    requestAnimationFrame(again);
  };
  /** (33.23, HadToRegister) A pointer's click anywhere on a row gives that row the keyboard, so Up/Down go on from it
   *  at once. Only an element that can take the focus gets it from a click, and in WebKit (Linux and macOS) not even a
   *  button: a click on the row's background, its text, its kind badge (or, in WebKit, its name) left the focus on
   *  the page, and Down scrolled the list ("it seems to work randomly"). The clicked control takes it (as Chromium's
   *  click gives it), else the row's name. Left alone: a click whose control already has the focus or handed it out of
   *  the list (a menu, a dialog), one through React from a portal (not in the row's DOM), and text being selected. */
  const claimRowFocus = (li: HTMLElement, target: HTMLElement) => {
    if (!li.contains(target)) return;
    if (holdFollow.current) { clearTimeout(holdFollow.current); holdFollow.current = 0; }
    const at = document.activeElement;
    const kept = at && at !== document.body && at !== document.documentElement;
    // a control of this row has it, or something outside the list took it (another row's control gives it up)
    if (kept && (li.contains(at) || !listEl.current?.contains(at))) return;
    // text being selected on this row (a drag, a double-click) keeps its selection; one left elsewhere on the page (the
    // panel's description: a click on a button need not clear it) does not stop the row taking the keyboard
    const s = window.getSelection();
    if (s && !s.isCollapsed && s.toString() && s.containsNode(li, true)) return;
    const hit = target.closest<HTMLElement>("button, a[href]");
    const to = hit && li.contains(hit) && hit.tabIndex >= 0 && !(hit as HTMLButtonElement).disabled
      ? hit : li.querySelector<HTMLElement>("button.k-mod-name");
    to?.focus({ preventScroll: true });
  };
  // (33.12 R3 §3.2) the Active Loadout's first showing in this session: the rows on screen rise in, 18 ms apart (the
  // first 10). Never again (a module flag), and not when the list opens scrolled or onto a mod the address asked for.
  // `translate`, not `transform`: a virtual list's rows are placed by their transform
  const hasRows = shown.length > 0;
  useLayoutEffect(() => {
    const list = listEl.current;
    if (!newLook || loadoutEntered || !list || !hasRows) return;
    loadoutEntered = true;
    if (pendingInspect || detailKey || list.scrollTop > 0) return;
    [...list.querySelectorAll<HTMLElement>("li.k-mod")].slice(0, 10).forEach((li, i) =>
      animateGated(li, [{ opacity: 0, translate: "0 8px" }, { opacity: 1, translate: "0 0" }], { duration: 220, delay: i * 18, easing: EASE_OUT, fill: "backwards" }));
  }, [newLook, hasRows]); // eslint-disable-line react-hooks/exhaustive-deps
  // a filter chip switched (kind, side, updates): the list's new rows fade in, crisp (120 ms); typing does not flicker it
  const chipKey = `${kind}|${side}|${updatesOnly}`;
  const lastChips = useRef(chipKey);
  useLayoutEffect(() => {
    if (lastChips.current === chipKey) return;
    lastChips.current = chipKey;
    if (newLook) animateGated(listEl.current, [{ opacity: 0 }, { opacity: 1 }], { duration: 120, easing: EASE_OUT });
  }, [chipKey, newLook]);
  // a row the address asked to open (the command palette's mod): opened once the list has read its rows, scrolled to
  useEffect(() => {
    if (!pendingInspect || mods.loading || (!visibleRows.length && !mods.profile)) return;
    setPendingInspect(null);
    const at = shown.findIndex((r) => r.key === pendingInspect || r.pairedCompanion?.key === pendingInspect);
    if (at < 0) return;
    if (virtualize) virtualizer.scrollToIndex(at, { align: "center" });
    openDetails(shown[at].key);
  }, [pendingInspect, mods.loading, mods.profile, visibleRows.length, shown, virtualize, virtualizer]); // eslint-disable-line react-hooks/exhaustive-deps
  const sideTextOf = (r: ModRow): string | null => {
    const s = modRowSide(r);
    if (s === "client") return t("mods.details.sideClient");
    if (s === "server") return t("mods.details.sideServer");
    if (s === "both") return t("mods.details.sideBoth");
    return null;
  };
  const quickSettings = (r: ModRow) => {
    if (r.found || !pid) return null;
    const kind = r.kind;
    if (kind && SETTINGS_KINDS.includes(kind)) {
      return { label: t("mods.list.settings"), run: () => setSettings({ kind, id: r.id, name: labelOf(r) }) };
    }
    return withConfig.has(r.id) ? { label: t("mods.list.configs"), run: () => setConfigs(r.id) } : null;
  };
  const renderModRow = (r: ModRow, pos: number, style?: React.CSSProperties, index?: number) => {
    const base = rowBaseLabel(r);
    const label = labelOf(r);
    const kindOf = rowKind(r);
    const disambig = kindOf && isCrossEngineSameName(r, sharedNames) ? engineIdLabel(kindOf, r.id) : null;
    const rtRow = r.restoreTarget && loaded ? rowsByKey.get(r.restoreTarget.key) : undefined;
    const restoreTarget = rtRow && !rtRow.on ? rtRow : null;
    const comp = r.pairedCompanion ?? null;
    const compIssue = comp ? companionIssueNote(r, comp) : null;
    const rowUpdate = r.lib ? updateOf(r.kind, r.id) : undefined;
    const compUpdate = comp?.lib ? updateOf(comp.kind, comp.id) : undefined;
    const install = mi && r.entry ? mi : null;
    const rowHasUpdate = install ? rowSays(install, r) : !!(r.lib && noticeable(rowUpdate, r.entry?.version));
    const compUpdateNoticeable = !!(comp?.lib && noticeable(compUpdate, comp.entry?.version));
    // a mod's cook, and its companion's: under way in the background, or failed
    const cookIds = r.found ? [] : [r, comp].flatMap((x) => (x?.kind === "kiln" && x.on ? [x.id] : []));
    const cookingNow = cookIds.some((id) => cookingAhead.has(id));
    const notCooked = cookingNow ? undefined : cookIds.map((id) => cookable.get(id)).find((j) => j?.reason === "lastFailed");
    const hasNoteLine = !!(r.duplicates || comp?.duplicates || r.found || r.note || r.age || r.beta || restoreTarget || comp || rowHasUpdate || compUpdateNoticeable
      || cookingNow || notCooked);
    const verTitle = comp?.version
      ? t("companions.pairedVersion", { version: r.version ?? "", companionVersion: comp.version })
      : (r.lib?.versions.length ?? 0) > 1
        ? t("mods.list.versionsInLibrary", { count: r.lib!.versions.length })
        : r.version ?? undefined;
    const isPicked = selectedSet.has(r.key);
    const quickGear = newLook ? quickSettings(r) : null;
    const rowSide = sideTextOf(r);
    return (
      <li key={r.key}
        style={style}
        data-index={index}
        data-pos={pos}
        aria-setsize={virtualize ? shown.length : undefined}
        aria-posinset={virtualize ? pos + 1 : undefined}
        ref={index !== undefined ? virtualizer.measureElement : undefined}
        className={"k-mod" + (r.on ? " on" : " off") + (r.found ? " found" : "") + (comp ? " paired" : "") + (r === shown[foundStart] && foundStart > 0 ? " first-found" : "") + (isPicked ? " picked" : "") + (detailMod?.key === r.key ? " inspected" : "")}
        data-kind={r.kind ?? undefined}
        data-companion-key={comp?.key}
        onClick={(e) => {
          claimRowFocus(e.currentTarget, e.target as HTMLElement);
          if ((e.target as HTMLElement).closest("button, a, input, select, textarea, [role='switch'], [role='checkbox'], [role='menu'], [role='menuitem'], [role='dialog'], [data-k-menu]")) return;
          if (typeof window !== "undefined" && window.getSelection()?.toString()) return;
          toggleDetail(r.key);
        }}>
        <button type="button" role="checkbox" className="k-mod-check" aria-checked={isPicked} aria-label={t("mods.list.select", { name: label })}
          title={t("mods.list.selectHint")}
          onClick={(e) => choose(r.key, e.shiftKey)}
          onKeyDown={(e) => { if (e.key === " " || e.key === "Enter") { e.preventDefault(); choose(r.key, e.shiftKey); } }}>
          {isPicked && <Check aria-hidden strokeWidth={3} />}
        </button>
        {r.found ? (
          <span className="k-mod-switch found" title={t("mods.list.inGameFolder")}><ModIcon kind={r.kind ?? r.found.kind ?? null} entry={iconRef(r.kind, r.lib, r.entry)} folderIcon={r.folderIcon} /></span>
        ) : (
          // IconSwitch's own button, with the pressed switch itself for its ignite/quench (no look-up by its name)
          <button {...iconSwitchProps({ on: r.on, name: label, disabled: !loaded, title: loaded ? undefined : t("mods.list.loadProfileFirst"), onChange: () => {}, t })}
            onClick={(e) => {
              const on = !r.on;
              mods.toggle(r, on);
              // ignite or quench the medallion (Hearth Dusk; a keyboard's Space/Enter clicks it too)
              switchFx(e.currentTarget, on);
              if (on) noteModsLit(1);
            }}>
            <ModIcon kind={r.kind} entry={iconRef(r.kind, r.lib, r.entry)} folderIcon={r.folderIcon} />
            <span className="k-mod-switch-mark" aria-hidden />
          </button>
        )}
        <span className="k-mod-text">
          <button type="button" className={"k-mod-name" + (disambig ? " same-name" : "")}
            data-mod-key={r.key}
            aria-expanded={detailMod?.key === r.key}
            aria-controls={detailMod?.key === r.key ? MOD_DETAILS_ID : undefined}
            title={disambig ? label : r.name !== r.id ? t("mods.list.nameWithId", { name: r.name, id: r.id }) : r.name}
            // Enter or Space (a click with no pointer, detail 0): the focus goes into the panel, as from the More
            // menu's Details, so the keyboard need not Tab past every row after it to reach it (Escape comes back);
            // a pointer's click leaves the focus on the name
            onClick={(e) => { if (e.detail === 0 && detailMod?.key !== r.key) openDetails(r.key); else toggleDetail(r.key); }}>
            {disambig ? (
              <>
                <span className="k-mod-name-label">{base}</span>
                <span className="k-mod-disambig k-mono" data-testid="mod-disambig"> ({disambig})</span>
              </>
            ) : base}
          </button>
          {(newLook || hasNoteLine) && (
            <span className="k-mod-note">
              {newLook && (
                <span className="k-d6-mod-sub" title={verTitle}>
                  {r.version && <code className="k-mono" data-menu-copy={r.version}>{r.version}{replacedNote(r)}</code>}
                  {r.version && (rowSide || !r.on || r.found) && <span className="k-d6-sub-dot" aria-hidden>·</span>}
                  {r.found ? <span className="k-mod-where">{t("mods.order.gameFolder")}</span>
                    : !r.on ? <span>{t("newLook.disabled")}</span>
                    : rowSide ? <span>{rowSide}</span> : null}
                </span>
              )}
              {comp && (
                <button
                  type="button"
                  className={"k-mod-companion-pill" + (!r.on || r.companionOptedOut ? " off" : "") + (compIssue ? ` tone-${compIssue.tone}` : "")}
                  data-testid="paired-companion-badge"
                  title={t("companions.pairedBadgeTitle", { id: `${comp.kind}:${comp.id}` })}
                  onClick={() => { if (detailMod?.key !== r.key) openDetails(r.key); else toggleDetail(r.key); }}>
                  {r.companionOptedOut ? t("companions.pairedBadgeOff") : t("companions.pairedBadge")}
                </button>
              )}
              {install ? <RowUpdate mi={install} mod={r} part={newLook ? "note" : undefined} />
                : !newLook && r.lib && <UpdateBadge status={rowUpdate} installed={r.entry?.version} canUse />}
              {/* a settings companion's update: in the row only while its mod has nothing of its own to say */}
              {comp && (mi && comp.entry ? !rowSays(mi, r) && <RowUpdate mi={mi} mod={comp} />
                : compUpdateNoticeable && <UpdateBadge status={compUpdate} installed={comp.entry?.version} canUse />)}
              {!newLook && r.found && <span className="k-mod-where">{t("mods.order.gameFolder")}</span>}
              {cookingNow && <CookingTrack gameId={game.id} label={t("mods.list.cooking")} />}
              {notCooked && <span className="k-tone-warn" data-testid="mod-not-cooked" title={notCooked.last?.error ?? undefined}>{t("mods.list.notCooked")}</span>}
              {(r.duplicates || comp?.duplicates) && (
                <button type="button" className="k-mod-companion-pill tone-warn" onClick={() => openDetails(r.key)}>
                  {t("shell.mods.duplicate")}
                </button>
              )}
              {r.note && <span className={`k-tone-${r.note.tone}`} title={r.note.title}>{r.note.text}</span>}
              <BackAfterFailure mi={mi} mod={r} />
              {r.age && r.age !== r.note && <span className={`k-tone-${r.age.tone}`} title={r.age.title}>{r.age.text}</span>}
              {r.beta && <span className={`k-tone-${r.beta.tone}`} title={r.beta.title} data-testid="beta-built">{r.beta.text}</span>}
              {compIssue && <span className={`k-tone-${compIssue.tone}`} title={compIssue.title} data-testid="paired-companion-issue">{compIssue.text}</span>}
              {/* a launcher page (`to`: Runtime, whose header tab may be hidden), else the browser (`url`) */}
              {r.note?.link?.to ? <Link className="k-link" to={r.note.link.to} title={r.note.link.title}>{r.note.link.label}</Link> : r.note?.link && (
                <button type="button" className="k-link" title={r.note.link.title} data-menu-link={r.note.link.url}
                  onClick={() => { const url = r.note?.link?.url; if (url) api.appOpenUrl(url).catch((e) => toast.error(e)); }}>
                  {r.note.link.label}
                </button>
              )}
              {compIssue?.link && (compIssue.link.to !== r.note?.link?.to || compIssue.link.url !== r.note?.link?.url) && (
                compIssue.link.to ? <Link className="k-link" to={compIssue.link.to} title={compIssue.link.title}>{compIssue.link.label}</Link> : (
                  <button type="button" className="k-link" title={compIssue.link.title} data-menu-link={compIssue.link.url}
                    onClick={() => { const url = compIssue.link?.url; if (url) api.appOpenUrl(url).catch((e) => toast.error(e)); }}>
                    {compIssue.link.label}
                  </button>
                )
              )}
              {restoreTarget && (
                <button type="button" className="k-link" data-testid="companion-restore" onClick={() => mods.toggle(restoreTarget, true)}>
                  {t("companions.turnOnTarget", { name: labelOf(restoreTarget) })}
                </button>
              )}
              {r.greeneye && r.greeneye !== "unverified" && (
                <button type="button" className="k-link" onClick={() => void offerGreeneye(qc, game, [{ kind: "greeneye", id: r.id, name: r.name }])}>
                  {t("companions.retry")}
                </button>
              )}
              {r.changed && (
                <button type="button" className="k-link" disabled={!!busy || running} onClick={() => void takeChanged(r)}
                  aria-label={t("mods.list.useChangedOf", { action: changedFilesLabel(), name: label })} title={t("mods.list.useChangedHint")}>
                  {busy === r.key ? t("mods.list.takingOver") : changedFilesLabel()}
                </button>
              )}
              {!r.changed && comp?.changed && (
                <button type="button" className="k-link" disabled={!!busy || running} onClick={() => void takeChanged(comp)}
                  aria-label={t("mods.list.useChangedOf", { action: changedFilesLabel(), name: fullLabelOf(comp) })} title={t("mods.list.useChangedHint")}>
                  {busy === comp.key ? t("mods.list.takingOver") : changedFilesLabel()}
                </button>
              )}
              {r.found?.fix && (
                <button type="button" className="k-link" disabled={!!busy || !loaded} onClick={() => void fixFound(r)}
                  aria-label={r.found.fix === "dropins" && r.found.kind ? t("mods.list.loadDropins", { kind: KIND_SHORT[r.found.kind] }) : t("mods.list.addNamed", { name: label })}
                  title={r.found.fix === "dropins" && r.found.kind ? t("mods.list.loadDropinsHint", { kind: KIND_SHORT[r.found.kind] }) : t("mods.list.addHint")}>
                  {busy === r.key ? t("mods.list.adding") : r.found.fix === "dropins" ? t("mods.list.loadThem") : t("mods.list.addIt")}
                </button>
              )}
            </span>
          )}
        </span>
        {newLook && (install ? rowButton(install, r) : rowHasUpdate && (!detailMod || availableUpdate(rowUpdate, r.entry?.version))) && (
          <span className="k-d6-row-upd">
            {detailMod ? (
              <span className="k-d6-upd-arrow" title={t("mods.list.updates")}><ArrowUp size={15} aria-hidden /></span>
            ) : install ? (
              <RowUpdate mi={install} mod={r} part="side" />
            ) : (
              <UpdateBadge status={rowUpdate} installed={r.entry?.version} canUse />
            )}
          </span>
        )}
        <span className="k-mod-kind" data-engine={r.kind ?? undefined}>
          {r.kind && <Badge tone={KIND_TONE[r.kind]} title={KIND_NAME[r.kind]}>{KIND_SHORT[r.kind]}</Badge>}
        </span>
        {!newLook && <span className="k-mono k-mod-ver" data-menu-copy={r.version} title={verTitle}>{r.version ?? ""}{replacedNote(r)}</span>}
        {newLook ? (
          <span className="k-d6-row-actions">
            {quickGear ? (
              <button
                type="button"
                className="k-d6-row-gear"
                aria-label={quickGear.label}
                title={quickGear.label}
                onClick={quickGear.run}
              >
                <SettingsIcon size={16} aria-hidden />
              </button>
            ) : <span className="k-d6-row-gear-gap" aria-hidden />}
            <Menu key={pid} label={t("mods.list.moreFor", { name: label })} icon={<MoreHorizontal />} size="s" items={() => menu(r)} />
          </span>
        ) : (
          <Menu key={pid} label={t("mods.list.moreFor", { name: label })} icon={<MoreHorizontal />} size="s" items={() => menu(r)} />
        )}
      </li>
    );
  };
  return (
    <div className={"k-mods" + (visibleRows.length ? "" : " empty") + (selecting ? " selecting" : "") + (detailMod ? " has-detail" : "")}
      data-density={newLook ? density : undefined} onKeyDown={keys}>
      <SfSelfHostedNotice profile={mods.profile} found={mods.found.data} />
      <EmlRNotice found={mods.found.data} />
      <ShroudlinkNotice game={game} mods={mods} />
      <ForeignClashNotice game={game} mods={mods} />
      {newLook ? (
        <div className={"k-d6-load-top" + (detailMod && (searchExpanded || text) ? " searching" : "")}>
          <div className="k-d6-load-head">
            <div className="k-d6-load-titlewrap">
              <h2 className="k-d6-load-title">{t("newLook.modsTitle")}</h2>
              {visibleRows.length > 0 && (
                <LitCount on={mods.count.on} total={visibleRows.length} />
              )}
            </div>
            <div className="k-d6-load-tools">
              <UpdateAll mi={mi} in="header" />
              {(!detailMod || searchExpanded || !!text) ? (
                <div className="k-d6-search">
                  <Search size={15} aria-hidden />
                  <input
                    ref={searchEl}
                    type="search"
                    value={text}
                    onKeyDown={(e) => {
                      if (e.key === "Escape") {
                        e.preventDefault();
                        if (text) setText("");
                        else if (detailMod) { setSearchExpanded(false); requestAnimationFrame(() => barEl.current?.parentElement?.querySelector<HTMLButtonElement>(".k-d6-search-open")?.focus()); }
                      }
                    }}
                    placeholder={t("newLook.searchMods")}
                    aria-label={t("mods.list.filter")}
                    onChange={(e) => setText(e.target.value)}
                    onBlur={() => { if (!text) setSearchExpanded(false); }}
                  />
                  {text && (
                    <button type="button" className="k-d6-search-clear" aria-label={t("mods.list.clear")} onClick={() => { setText(""); searchEl.current?.focus(); }}>
                      <X size={13} aria-hidden />
                    </button>
                  )}
                </div>
              ) : (
                <button type="button" className="k-d6-tool-btn icon k-d6-search-open" aria-label={t("mods.list.filter")} title={t("newLook.searchMods")} onClick={() => setSearchExpanded(true)}>
                  <Search size={16} aria-hidden />
                </button>
              )}
              {kinds.length > 1 && (
                <label className={"k-d6-tool-btn icon k-d6-kind" + (kind ? " active" : "")} title={kind ? KIND_SHORT[kind] : t("mods.list.kind")}>
                  <SlidersHorizontal size={16} aria-hidden />
                  <Select aria-label={t("mods.list.kind")} className="k-mods-kind" value={kind} onChange={(v) => setKind(v as ModKind | "")}
                    options={[{ value: "", label: t("mods.list.everyKind") }, ...kinds.map((k) => ({ value: k, label: KIND_SHORT[k] }))]} />
                </label>
              )}
              {/* (33.16 HTR) the card's call to action: ember-filled (newLook.css .k-d6-add) */}
              <button
                type="button"
                className={"k-d6-tool-btn k-d6-add" + (detailMod ? " icon" : "")}
                data-testid="mods-add"
                aria-label={t("mods.list.addMods")}
                disabled={!api.isTauri() && !nexus}
                title={api.isTauri() ? t("mods.list.addModsHint") : nexus ? t("mods.list.catalog") : t("mods.list.needsDesktop")}
                onClick={() => api.isTauri() ? void pick() : navigate("/catalog")}
              >
                <Plus size={16} aria-hidden />
                {!detailMod && <span>{t("newLook.addShort")}</span>}
              </button>
            </div>
          </div>
          <div ref={barEl} className="k-mods-bar k-d6-subbar">
            <canvas ref={fxEl} className="k-mods-fx" width={0} height={0} aria-hidden="true" />
            {detailMod && sides.length > 1 ? (
              <Select className="k-d6-side-select" aria-label={t("mods.list.sideFilter")} value={sideNow}
                onChange={(v) => setSide(v as RowSide | "")} options={[
                  { value: "", label: `${t("mods.list.sideAll")} · ${named.length}` },
                  ...sides.map((v) => ({ value: v, label: `${t(SIDE_WORD[v])} · ${sideCount[v]}` })),
                ]} />
            ) : (
              <SideChips present={sides} counts={sideCount} total={named.length} value={sideNow} onChange={(v) => setSide(v as RowSide | "")} className="k-d6-sides" />
            )}
            {/* (33.12 R16) "Updates · N" in the Runs-on row: only the rows with an update offered */}
            {(updatesHere > 0 || updatesNow) && (
              <button type="button" className={"k-mods-upd-chip" + (updatesNow ? " on" : "")} aria-pressed={updatesNow} data-testid="updates-filter"
                title={t("newLook.updatesCount", { count: updatesHere })} onClick={() => setUpdatesOnly((v) => !v)}>
                <ArrowUp size={13} aria-hidden />
                {/* (33.12 R5) beside an open inspector the bar is narrow: the chip is its arrow and number (its word stays for
                    screen readers), so the Runs-on picker keeps its whole "All · 52" */}
                <span className={detailMod ? "k-sr-only" : undefined}>{t("servers.mods.updates.label")}</span>
                <span className="k-mods-upd-chip-n">{!detailMod && <span aria-hidden>· </span>}{updatesHere}</span>
              </button>
            )}
            <div ref={actsEl} className="k-mods-acts">
              {inline.map((l) => <span key={l} className="k-mods-act" data-link={l}>{pinUpdates && l === "updates" ? updatesIcon : barLink(l)}</span>)}
              <FolderNotesButton gameId={game.id} />
              <RecentAddsButton />
              {moreItems.length > 0 && <Menu label={moreName} icon={<><MoreHorizontal /><MoreDot inMenu={inMenu.length} /></>} buttonClass="k-mods-more k-d6-more-btn" size="s" items={moreItems} />}
            </div>
            <div ref={measureEl} className="k-mods-measure" aria-hidden="true">
              {links.map((l) => <span key={l} className="k-link" data-link={l}>{linkText(l)}</span>)}
            </div>
          </div>
        </div>
      ) : (
        <>
          <div ref={barEl} className="k-mods-bar">
            <canvas ref={fxEl} className="k-mods-fx" width={0} height={0} aria-hidden="true" />
            {many && (
              <div className="k-mods-find">
                <WellInput label={t("mods.list.filter")} compact value={text} onChange={(e) => setText(e.target.value)} onClear={() => setText("")} wellStyle={{ flex: "1 1 130px", maxWidth: 250 }}
                  note={text || kind || sideNow ? `${shown.length}/${visibleRows.length}` : undefined} />
                {kinds.length > 1 && (
                  <Select aria-label={t("mods.list.kind")} className="k-mods-kind" value={kind} onChange={(v) => setKind(v as ModKind | "")}
                    options={[{ value: "", label: t("mods.list.everyKind") }, ...kinds.map((k) => ({ value: k, label: KIND_SHORT[k] }))]} />
                )}
              </div>
            )}
            <div ref={actsEl} className="k-mods-acts">
              {/* without the side-filter row below, Update all stands here */}
              {!(many && sides.length > 1) && <UpdateAll mi={mi} in="bar" />}
              {BAR_ORDER.filter((l) => inline.includes(l)).map((l) => <span key={l} className="k-mods-act" data-link={l}>{barLink(l)}</span>)}
              <FolderNotesButton gameId={game.id} />
              <RecentAddsButton />
              {/* (33.16 HTR) the bar's call to action, in ember (base.css .k-mods-add): a link still, as a button's padding
                  would push Load order into More at 1024 (HadToRegister 12-02) */}
              <button type="button" className="k-link k-mods-add" data-testid="mods-add" disabled={!api.isTauri()} title={api.isTauri() ? t("mods.list.addModsHint") : t("mods.list.needsDesktop")} onClick={() => void pick()}>{t("mods.list.addMods")}</button>
              {moreItems.length > 0 && <Menu label={moreName} icon={<><MoreHorizontal /><MoreDot inMenu={inMenu.length} /></>} buttonClass="k-mods-more" size="s" items={moreItems} />}
            </div>
            <div ref={measureEl} className="k-mods-measure" aria-hidden="true">
              {links.map((l) => <span key={l} className="k-link" data-link={l}>{linkText(l)}</span>)}
            </div>
          </div>
          {many && <SideChips present={sides} counts={sideCount} total={named.length} value={sideNow} onChange={(v) => setSide(v as RowSide | "")}
            end={<UpdateAll mi={mi} in="sides" />} />}
        </>
      )}
      <BackgroundPrepBanner gameId={game.id} />
      {undoHere && (
        <div className={"k-mods-undo" + (undoHere.warn ? " k-mods-companion" : "")} role="status" data-testid={undoHere.warn ? "companion-off-notice" : undefined}>
          <span className="k-mods-undo-text">{undoHere.text}</span>
          {undoHere.detail && <span className="k-hint">{undoHere.detail}</span>}
          <button type="button" className="k-link" data-testid={undoHere.warn ? "companion-off-restore" : undefined} onClick={() => void undoBulk(undoHere.rec, t)}>{t("common.undo")}</button>
          <button type="button" className="k-link k-mods-undo-close" data-testid={undoHere.warn ? "companion-off-dismiss" : undefined} onClick={() => { forgetBulkUndo(undoHere.rec); setLastBulk(null); }}>{t("common.ok")}</button>
        </div>
      )}
      {companionOffHere && (
        <div className="k-mods-undo k-mods-companion" role="status" data-testid="companion-off-notice">
          <span className="k-mods-undo-text">{companionOffHere.title}</span>
          <span className="k-hint">{companionOffHere.detail}</span>
          <button type="button" className="k-link" data-testid="companion-off-restore" onClick={() => void undoBulk(companionOffHere.rec, t)}>{t("companions.turnBackOn")}</button>
          <button type="button" className="k-link k-mods-undo-close" data-testid="companion-off-dismiss" onClick={() => { forgetBulkUndo(companionOffHere.rec); setCompanionOff(null); }}>{t("common.ok")}</button>
        </div>
      )}
      <Modal open={!!replaceConfirm} title={t("mods.list.replaceDllConfirm")} onClose={() => setReplaceConfirm(null)}
        footer={<><Button variant="ghost" onClick={() => setReplaceConfirm(null)}>{t("common.cancel")}</Button><Button onClick={() => {
          const pending = replaceConfirm; setReplaceConfirm(null); void pending?.run();
        }}>{t("mods.list.replaceDllTitle")}</Button></>}><p>{replaceConfirm?.message}</p></Modal>
      {selecting && (
        <div className="k-mods-selbar" role="toolbar" aria-label={t("mods.list.selectedMods")}>
          <span className="k-mods-selbar-count" aria-live="polite">{t("mods.list.selectedCount", { count: picked.length })}</span>
          <button type="button" className="k-link" disabled={!loaded || !selOn.change.length} title={selTitle(true)} onClick={() => switchRows(picked, true, "selected")}>{t("mods.list.switchOn")}</button>
          <button type="button" className="k-link" disabled={!loaded || !selOff.change.length} title={selTitle(false)} onClick={() => switchRows(picked, false, "selected")}>{t("mods.list.switchOff")}</button>
          <button type="button" className="k-link k-tone-err" disabled={running || !toRemove.length} title={removeTitle} onClick={() => setRemoving(expandPairedRemovals(toRemove))}>{t("mods.list.removeMenu")}</button>
          <button type="button" className="k-link" onClick={clearSel} title="Esc">{t("mods.list.clear")}</button>
          {selNote && <span className="k-hint">{selNote}</span>}
        </div>
      )}
      <UpdateNews mi={mi} />
      {mods.error ? (
        <div className="k-mods-empty" role="alert">
          <p>{t("mods.list.notReadable")}</p>
          <p className="k-hint">{t("mods.list.notReadableHint")}</p>
        </div>
      ) : !visibleRows.length ? (
        <div className="k-mods-empty">
          <p>{t("mods.list.firstMod")}</p>
          <p className="k-hint">{nexus ? t("mods.list.firstModHintCatalog", { files: modFileWords() }) : t("mods.list.firstModHint", { files: modFileWords() })}</p>
        </div>
      ) : (
        <div className={"k-mods-body" + (detailMod ? " has-detail" : "")}>
          <ul ref={listEl} className="k-mods-list" aria-label={t("mods.list.mods")}
            onPointerDown={dropPendingRow}
            onBlur={(event) => {
              // the focus going elsewhere (not a row unmounting under it: that has no next target) ends a key's wait
              const next = event.relatedTarget as Node | null;
              if (next && !event.currentTarget.contains(next)) dropPendingRow();
            }}
            onFocus={(event) => {
              // Returning from a row menu can leave the button visible but clip the row.
              const row = event.target.closest<HTMLElement>("li.inspected");
              const list = event.currentTarget;
              if (row) keepRowWhole(list, row, list.parentElement?.querySelector(".k-mod-detail") ?? null);
            }}>
            {virtualize ? (
              // the sizer is no list item: the rows inside it are the list's (aria-setsize/aria-posinset say where)
              <div role="presentation" className="k-mods-virtual" style={{ height: virtualizer.getTotalSize(), position: "relative" }}>
                {virtualizer.getVirtualItems().map((vi) =>
                  renderModRow(shown[vi.index], vi.index, { position: "absolute", top: 0, left: 0, width: "100%", transform: `translateY(${vi.start}px)` }, vi.index),
                )}
              </div>
            ) : (
              shown.map((r, i) => renderModRow(r, i))
            )}
            {!shown.length && <li className="k-mods-none">{t("mods.list.noMatch")}</li>}
          </ul>
          {detailMod && (
            <ModDetails
              row={detailMod}
              rows={mods.rows}
              previewWarnings={mods.preview.data?.warnings}
              updateStatus={updateOf(detailMod.kind, detailMod.id)}
              nexusEnabled={nexus}
              actions={detailActions(detailMod)}
              inspector={newLook ? {
                settings: quickSettings(detailMod),
                menu: () => menu(detailMod, true),
              } : undefined}
              companion={detailCompanion(detailMod)}
              modUpdate={mi && (detailMod.entry || mi.sourceMoved(detailMod)) ? {
                panel: <DetailsUpdate mi={mi} mod={detailMod} />,
                companion: detailMod.pairedCompanion && <DetailsUpdate mi={mi} mod={detailMod.pairedCompanion} />,
              } : undefined}
              folders={offerOf(detailMod)}
              onClose={() => closeDetails(true)}
            />
          )}
        </div>
      )}
      <UpdateSourceModal target={source} onClose={() => setSource(null)} />
      <AcknowledgedClashesModal open={ackedClashesOpen} onClose={() => setAckedClashesOpen(false)} game={game} mods={mods} />
      <EngineSettingsModal target={settings} onClose={() => setSettings(null)} profileId={pid ?? ""} gameId={game.id} />
      <Modal open={!!configs} onClose={() => setConfigs(null)} title={t("mods.list.configs")} width={960} footer={<Button onClick={() => setConfigs(null)}>{t("common.done")}</Button>}>
        {configs && pid && <ConfigEditor target={{ profile: pid }} initial={configs} />}
      </Modal>
      <ConfirmDanger open={!!removing} onClose={() => setRemoving(null)} relaxable word={String(removing?.length ?? 0)} action={t("mods.list.removeCount", { count: removing?.length ?? 0 })}
        title={removing ? t("mods.list.removeManyTitle", { count: removing.length }) : ""} disabled={!check2.ready || running}
        message={removing && (() => {
          const manyCompanions = leftBehindSettings(removing, mods.rows);
          const manyCompanionNotes = removalCompanionNotes(manyCompanions, allSharedNames);
          const manySameName = removalSameNameNote(removing, mods.rows, manyCompanions, allSharedNames);
          return (
            <>
              <span>{!check2.ready ? t("mods.list.checkingUsers") : check2.error ? t("mods.list.checkUsersFailed", { error: check2.error }) : t("mods.list.filesLeave")}</span>
              <ul className="k-remove-list" aria-label={t("mods.list.modsToRemove")}>
                {removing.map((r) => {
                  const o = check2.others.get(r.key) ?? [];
                  return (
                    <li key={r.key}>{fullLabelOf(r)}{!r.lib ? <span className="k-muted"> · {t("mods.list.filesGone")}</span>
                      : o.length ? <span className="k-muted"> · {t("mods.list.alsoListed", { count: o.length, names: o.join(", ") })}</span> : null}</li>
                  );
                })}
              </ul>
              {manyCompanionNotes.length > 0 && (
                <div className="k-remove-warn" role="note" data-testid="remove-companion-warning">
                  {manyCompanionNotes.map((line, i) => <p key={i}>{line}</p>)}
                </div>
              )}
              {manySameName && <p className="k-remove-note" data-testid="remove-same-name-note">{manySameName}</p>}
              <SettingsCheck many checked={rmSettings} onChange={setRmSettings} />
            </>
          );
        })()}
        onConfirm={async () => {
          const rows = removing!;
          try {
            const r = await removeMany(qc, rows, check2.users, async () => { mods.edit.update((p) => withoutRows(p, rows)); return mods.edit.flush(); }, rmSettings, fullLabelOf, mods.profile?.companionOptOuts);
            clearSel();
            if (r.settingsNotes.length) toast.info(t("shell.removeMod.settingsLeft"), r.settingsNotes.join(" "), { ms: 0 });
            if (!r.left.length) toast.ok(t("mods.list.removedMany", { count: r.removed.length }));
            else toast.info(r.removed.length ? t("mods.list.removedSome", { removed: r.removed.length, left: r.left.length }) : t("mods.list.nothingRemoved"),
              t("mods.list.leftInLibrary", { count: r.left.length, list: r.left.map((l) => t("mods.list.leftItem", { name: l.name, why: l.why })).join(" ") }), { ms: 0 });
          } catch (e) { toast.error(e); throw e; }
        }} />
      <ConfirmDanger open={!!rm} onClose={() => setRm(null)} relaxable word={rm?.row.id ?? ""} action={t("common.remove")}
        title={rm ? (rm.version ? t("mods.list.removeVersionTitle", { name: rm.row.pairedInto ? fullLabelOf(rm.row) : labelOf(rm.row), version: rm.version }) : t("mods.list.removeTitle", { name: rm.row.pairedInto ? fullLabelOf(rm.row) : labelOf(rm.row) })) : ""} disabled={!check.ready || check.users.isFetching || running}
        message={rm && (() => {
          const pairedRm = hasPairedRemoval(rm);
          const removeComp = pairedRm && rmIncludeCompanion;
          const rmCompanions = removalCompanionsForTarget(rm, mods.rows, removeComp);
          const rmCompanionNotes = removalCompanionNotes(rmCompanions, allSharedNames);
          const rmSameName = removalSameNameNote(effectiveRemoveRows(rm, removeComp), mods.rows, rmCompanions, allSharedNames, isUnusedVersionRemoval(rm));
          return (
            <>
              {check.message}
              {pairedRm && rm.companion && (
                <label className="k-remove-settings" data-testid="remove-include-companion">
                  <input type="checkbox" checked={rmIncludeCompanion} onChange={(e) => setRmIncludeCompanion(e.target.checked)} />
                  <span>
                    {t("companions.removeInclude", { name: fullLabelOf(rm.companion) })}
                    <small>{t("companions.removeIncludeHint")}</small>
                  </span>
                </label>
              )}
              {rmCompanionNotes.length > 0 && (
                <div className="k-remove-warn" role="note" data-testid="remove-companion-warning">
                  {rmCompanionNotes.map((line, i) => <p key={i}>{line}</p>)}
                </div>
              )}
              {rmSameName && <p className="k-remove-note" data-testid="remove-same-name-note">{rmSameName}</p>}
              {rm.copyOnly && duplicateRemovalNote(rm.row, mods.profile).map((line, i) => (
                <p key={`copy-${i}`} className="k-remove-note" data-testid="remove-copy-note">{line}</p>
              ))}
              {wholeMod(rm) && !keepsSettings(rm) && <SettingsCheck checked={rmSettings} onChange={setRmSettings} />}
            </>
          );
        })()}
        onConfirm={async () => {
          const target = rm!;
          const removeComp = hasPairedRemoval(target) && rmIncludeCompanion;
          const label = target.row.pairedInto ? fullLabelOf(target.row) : labelOf(target.row);
          const dropTargets = effectiveRemoveRows(target, removeComp);
          try {
            const s = await removeMod(qc, target, check.users.data, async () => { mods.dropMany(dropTargets); return mods.edit.flush(); }, rmSettings, removeComp, mods.profile?.companionOptOuts);
            if (!target.version) {
              refocusAfterRemove.current = target.row.pairedInto
                ? { removed: target.row.key, next: target.row.pairedInto, preferDetail: detailKey === target.row.pairedInto }
                : { removed: target.row.key, next: neighbourKey(shown, target.row.key) };
            }
            toast.ok(removeComp ? t("companions.removedWithCompanion", { name: label }) : target.version ? t("mods.list.removedVersion", { name: label, version: target.version }) : t("mods.list.removed", { name: label }));
            const notes = settingsNotes(s);
            if (notes) toast.info(t("shell.removeMod.settingsLeft"), notes, { ms: 0 });
          } catch (e) { toast.error(e); void check.users.refetch(); throw e; }
        }} />
    </div>
  );
}

/** The remove dialog's "Remove its settings too" (unchecked: the settings stay, and come back with the mod). */
function SettingsCheck({ checked, onChange, many }: { checked: boolean; onChange: (on: boolean) => void; many?: boolean }) {
  const t = useT();
  return (
    <label className="k-remove-settings">
      <input type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span>
        {t(many ? "shell.removeMod.settingsTooMany" : "shell.removeMod.settingsToo")}
        <small>{t(many ? "shell.removeMod.settingsTooManyHint" : "shell.removeMod.settingsTooHint")}</small>
      </span>
    </label>
  );
}
