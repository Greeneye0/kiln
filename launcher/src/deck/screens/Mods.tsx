// Deck Mods: every mod of every kind (the desktop's main list, shell/mods.ts), one row each: A switches it on or off
// (one the profile lacks goes in, on), X removes it (out of the list, its files out of the Library), Y cooks a Kiln mod
// that has something to cook again ("Cook again", shell/cook.ts), and a mod found in the game folder says its state, A
// doing its one fix. Chips above the list (All, Server, Both, Client, Unknown: where each mod runs, from its manifest's
// `side`, as the desktop list's side filter) keep one side; the pad reaches them with Up from the first row. The count covers every kind. Saves right away; the game's profile.json follows (applies at the
// next start while the game runs). Profiles are in the desktop UI's Settings.
import { offerAdded, offerGreeneye } from "../../shell/greeneye";
import { SfSelfHostedNotice } from "../../components/SfSelfHostedNotice";
import { EmlRNotice } from "../../components/EmlRNotice";
import { ShroudlinkNotice } from "../../components/ShroudlinkNotice";
import { AcknowledgedClashesModal, ForeignClashNotice, useForeignClashes } from "../../components/ForeignClashNotice";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { useSearchParams, useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { AddReport } from "../../api/commands";
import { qk, useGame, useGameStatus } from "../../api/hooks";
import { KIND_SHORT } from "../../api/kinds";
import { cookAgain } from "../../shell/cook";
import { useEnsureProfile } from "../../shell/firstRun";
import {
  bulkPlan, companionIssueNote, crossEngineNames, displayRows, filterRows, rowLabel, sideCounts,
  sideNow as sideAsShown, sidesOf, switchOffCompanionMessage, type ModRow, type RowSide,
} from "../../shell/mods";
import { SIDE_TIP, SIDE_WORD, choiceCount, sideChoices } from "../../components/SideChips";
import { notifyAdd } from "../../shell/notices";
import {
  effectiveRemoveRows, expandPairedRemovals, hasPairedRemoval, isUnusedVersionRemoval, leftBehindSettings,
  notRemovableText, removable, removalCompanionNotes, removalCompanionsForTarget, removalSameNameNote,
  removeMany, removeMod, settingsNotes, useRemoveCheck, useRemoveMany, wholeMod, withoutRows, type RemoveTarget,
} from "../../shell/removeMod";
import { NONE, ownerOf, pick as pickSelected, pruneSelection, setSelection, toggle as toggleSelected, useOwnedSelection } from "../../shell/selection";
import { useMods } from "../../shell/useMods";
import { withDropin } from "../../pages/profiles/dropins";
import { runTask, toast } from "../../ui";
import { DeckButton, Dialog, Row, Screen, Word } from "../ui";
import { KIND_WORD } from "../status";
import type { DeckAction } from "../layers";
import { useT } from "../../i18n";

export default function Mods() {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const [params] = useSearchParams();
  const { game } = useGame();
  const status = useGameStatus(game?.id);
  const mods = useMods(game);
  useEnsureProfile(game);
  const [focusKey, setFocusKey] = useState<string | null>(null);
  const [removing, setRemoving] = useState<RemoveTarget | null>(null);
  const [rmIncludeCompanion, setRmIncludeCompanion] = useState(true);
  const [companionMenuKey, setCompanionMenuKey] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [ackedClashesOpen, setAckedClashesOpen] = useState(false);
  const foreignClashesQuery = useForeignClashes(game, mods);
  const ackedClashes = foreignClashesQuery.data?.acknowledged ?? [];
  const check = useRemoveCheck(removing, mods.profileId, rmIncludeCompanion);
  const running = !!status.data?.running;
  // the confirm's Remove waits for the check of what else uses the mod; once it can be pressed, it has the focus (A)
  // once per opened dialog (never stealing focus back when toggling "Also remove paired Kiln settings")
  const checked = check.ready && !check.users.isFetching;
  const focusedRemoveFor = useRef<RemoveTarget | null>(null);
  useEffect(() => {
    if (!removing) { focusedRemoveFor.current = null; return; }
    if (checked && focusedRemoveFor.current !== removing) {
      focusedRemoveFor.current = removing;
      document.querySelector<HTMLElement>('[data-deck-dialog="remove"] [data-deck-id="remove-confirm"]')?.focus();
    }
  }, [removing, checked]);
  const installed = !!status.data?.runtime.installed;
  const loaded = !!mods.profile;
  // the Kiln mods the launcher cooks for this game (made from the game: models, animations, sounds): Y cooks one again
  const cook = useQuery({ queryKey: ["cook_plan", game?.id ?? ""], queryFn: () => api.cookPlan(game!.id), enabled: !!game && installed });
  const cookable = new Set((cook.data ?? []).map((j) => j.id));
  const [cooking, setCooking] = useState<string | null>(null);

  const fix = async (r: ModRow) => {
    const f = r.found;
    if (!f || !game || !mods.profileId || busy) return;
    if (f.fix === "dropins" && f.kind) { const k = f.kind; mods.edit.update((p) => withDropin(p, k, true)); return; }
    if (f.fix !== "add") return;
    setBusy(r.key);
    try {
      const rep = await runTask<AddReport>(() => api.foundAdd(game.id, mods.profileId!, f.path), { quiet: true });
      offerAdded(qc, game, rep);
      notifyAdd(rep);
      if (rep.added.length || rep.already.length) toast.ok(t("deck.shared.isOn", { name: labelOf(r) }));
      else toast.error({ code: "refused", message: rep.import.skipped[0]?.reason ?? t("deck.mods.notTaken") }, t("deck.mods.notTakenTitle", { name: labelOf(r) }));
    } catch (e) { toast.error(e, t("deck.mods.couldNotAdd", { name: labelOf(r) })); }
    finally {
      setBusy(null);
      void qc.invalidateQueries({ queryKey: ["found_scan"] });
      void qc.invalidateQueries({ queryKey: qk.profile(mods.profileId) });
      void qc.invalidateQueries({ queryKey: ["library_list"] });
    }
  };

  // the selection (shell/selection.ts, the same one the desktop list keeps): L2 selects the focused row, R2 opens what
  // can be done with the selected ones
  const visibleRows = useMemo(() => mods.displayRows ?? displayRows(mods.rows), [mods.displayRows, mods.rows]);
  const gid = game?.id ?? "";
  const owner = ownerOf(mods.profileId, mods.profile);
  const { sel } = useOwnedSelection(gid, owner);
  const picked = pickSelected(sel, visibleRows);
  // a row that is gone (removed elsewhere, or by a filter of the profile) leaves the selection
  const rowKeys = visibleRows.map((r) => r.key).join("\n");
  const read = !mods.loading && visibleRows.length > 0;
  useEffect(() => {
    if (gid) pruneSelection(gid, owner, rowKeys ? rowKeys.split("\n") : [], read);
  }, [rowKeys, read, gid, owner]);
  // where they run (the desktop list's side filter): the chips show while the mods run in more than one place
  const [side, setSide] = useState<RowSide | "">("");
  const sides = useMemo(() => sidesOf(visibleRows), [visibleRows]);
  const sideOn = sideAsShown(side, sides);
  const named = filterRows(visibleRows, params.get("filter") ?? "", "");
  const sideN = sideCounts(named);
  const listed = sideOn ? filterRows(named, "", "", sideOn) : named;
  const focus = focusKey ? listed.find((r) => r.key === focusKey) ?? null : null;
  // the screen's first stop is the first row A can act on, not the chips above the list
  const first = listed.findIndex((r) => !r.found || !!r.found.fix);
  useEffect(() => { if (side && !sideOn) setSide(""); }, [side, sideOn]);
  const [selMenu, setSelMenu] = useState(false);
  const [removingMany, setRemovingMany] = useState<ModRow[] | null>(null);
  const many = useRemoveMany(removingMany ?? [], mods.profileId, !!removingMany);
  // "Remove its settings too": off each time a remove dialog opens (the settings stay by default)
  const [rmSettings, setRmSettings] = useState(false);
  useEffect(() => { setRmSettings(false); setRmIncludeCompanion(true); }, [removing, removingMany]);
  const settingsRow = (many: boolean) => (
    <Row id="remove-settings" title={t(many ? "shell.removeMod.settingsTooMany" : "shell.removeMod.settingsToo")}
      sub={t(many ? "shell.removeMod.settingsTooManyHint" : "shell.removeMod.settingsTooHint")} a={t("deck.shared.change")}
      aria-label={`${t(many ? "shell.removeMod.settingsTooMany" : "shell.removeMod.settingsToo")}: ${rmSettings ? t("deck.shared.on") : t("deck.shared.off")}`}
      end={<Word tone={rmSettings ? "warn" : "idle"}>{rmSettings ? t("deck.shared.on") : t("deck.shared.off")}</Word>}
      onClick={() => setRmSettings((on) => !on)} />
  );
  useLayoutEffect(() => {
    setFocusKey(null); setSelMenu(false); setRemoving(null); setRemovingMany(null); setCompanionMenuKey(null); setAckedClashesOpen(false);
  }, [gid, mods.profileId]);
  const live = useRef(mods);
  live.current = mods;
  const sharedNames = useMemo(() => crossEngineNames(visibleRows), [visibleRows]);
  const allSharedNames = useMemo(() => crossEngineNames(mods.rows), [mods.rows]);
  const labelOf = (r: ModRow) => rowLabel(r, sharedNames);
  const fullLabelOf = (r: ModRow) => rowLabel(r, allSharedNames);
  const switchPicked = (on: boolean) => {
    const r = mods.setAll(picked, on, "selected");
    setSelMenu(false);
    if (!r?.undo) return;
    const { plan, undo, companionOff: leftBehind } = r;
    const n = plan.change.filter((c) => !c.companion).length || plan.change.length;
    const skipped = plan.left.length ? t("deck.mods.skippedWhy", { count: plan.left.length, why: [...new Set(plan.left.map((l) => l.why))].join("; ") }) : undefined;
    const undoAction = async () => {
      const res = await live.current.undoAll(undo);
      if (!res.ok) toast.info(t("deck.mods.cantUndo"), `${res.why[0].toUpperCase()}${res.why.slice(1)}.`);
      else if (res.kept) toast.info(t("deck.mods.undoKept"), t("deck.mods.undoKeptDetail", { count: res.kept }));
    };
    if (!on && leftBehind.length) {
      const msg = switchOffCompanionMessage(leftBehind, allSharedNames);
      toast.info(t("deck.mods.switchedOff", { count: n }), [msg.detail, skipped].filter(Boolean).join(" "), {
        ms: 0,
        actions: [{ label: t("common.undo"), onClick: undoAction }],
      });
      return;
    }
    toast.ok(on ? t("deck.mods.switchedOn", { count: n }) : t("deck.mods.switchedOff", { count: n }), skipped,
      { ms: 20_000, actions: [{ label: t("common.undo"), onClick: undoAction }] });
  };
  const selOn = bulkPlan(picked, true, mods.profile);
  const selOff = bulkPlan(picked, false, mods.profile);
  const toRemove = picked.filter(removable);
  const retry = listed.filter((r) => r.greeneye && r.greeneye !== "unverified");
  const restoreTargets = [...new Map(
    listed.filter((r) => r.restoreTarget).map((r) => {
      const target = mods.rows.find((x) => x.key === r.restoreTarget!.key);
      return target && !target.on ? [target.key, target] as const : null;
    }).filter((x): x is readonly [string, ModRow] => !!x),
  ).values()];

  const actions: DeckAction[] = [];
  if (focus && gid) {
    const f = focus;
    actions.push({ button: "lt", label: sel.keys.includes(f.key) ? t("deck.mods.unselect") : t("deck.app.select"), run: () => setSelection(gid, owner, toggleSelected(sel, f.key)) });
  }
  if (picked.length) actions.push({ button: "rt", label: t("deck.mods.selected", { count: picked.length }), run: () => setSelMenu(true) });
  if (focus && !focus.found && loaded) {
    const f = focus;
    actions.push({
      button: "x",
      label: t("common.remove"),
      run: () => setRemoving({ row: f, version: null, companion: f.pairedCompanion && removable(f.pairedCompanion) ? f.pairedCompanion : null }),
      disabled: running,
    });
  }
  if (focus?.pairedCompanion && loaded) {
    const key = focus.key;
    actions.push({ button: "y", label: t("companions.deckManage"), run: () => setCompanionMenuKey(key) });
  } else if (game && focus && !focus.found && focus.kind === "kiln" && focus.on && cookable.has(focus.id)) {
    const r = focus;
    actions.push({ button: "y", label: cooking === r.key ? t("deck.mods.cooking") : t("deck.mods.cookAgain"), disabled: running || !!cooking, run: () => {
      setCooking(r.key);
      void cookAgain(game.id, r.id, labelOf(r)).finally(() => {
        setCooking(null);
        void qc.invalidateQueries({ queryKey: ["cook_plan"] });
      });
    } });
  }
  const companionMenuRow = companionMenuKey ? visibleRows.find((r) => r.key === companionMenuKey && r.pairedCompanion) ?? null : null;
  useEffect(() => {
    if (companionMenuKey && !mods.loading && !companionMenuRow) setCompanionMenuKey(null);
  }, [companionMenuKey, mods.loading, companionMenuRow]);

  let say: string;
  if (!game) say = t("deck.shared.noGame");
  else if (status.data && !installed) say = t("deck.shared.kilnNotInGame");
  else if (!mods.profileId) say = t("deck.mods.noProfile");
  else if (mods.error) say = t("deck.mods.notReadable", { error: api.toKilnError(mods.error).message });
  else if (mods.loading) say = t("deck.mods.reading");
  else {
    const count = mods.count.off ? t("deck.shared.modsOnOff", { count: mods.count.on, off: mods.count.off }) : t("deck.shared.modsOn", { count: mods.count.on });
    say = running ? t("deck.mods.appliesNext", { mods: count }) : count;
  }

  const word = (r: ModRow) => {
    if (r.found) return busy === r.key ? <Word tone="ember">{t("deck.shared.adding")}</Word> : <Word tone={r.found.state === "loads" ? "ok" : r.found.state === "off" ? "warn" : "idle"}>{r.note?.text ?? ""}</Word>;
    if (cooking === r.key) return <Word tone="ember">{t("deck.mods.cooking")}</Word>;
    return <Word tone={r.on ? "ember" : "idle"}>{r.on ? t("deck.shared.on") : t("deck.shared.off")}</Word>;
  };
  const sub = (r: ModRow) => {
    const comp = r.pairedCompanion;
    const compBadge = comp ? (r.companionOptedOut ? t("companions.pairedBadgeOff") : t("companions.pairedBadge")) : "";
    const compIssue = comp ? companionIssueNote(r, comp)?.text ?? "" : "";
    return [
      r.found ? t("deck.mods.gameFolder") : r.kind ? KIND_WORD[r.kind] : "",
      r.version,
      compBadge,
      !r.found && r.note ? r.note.text : "",
      compIssue,
      r.age && r.age !== r.note ? r.age.text : "",
    ].filter(Boolean).join(" · ");
  };

  return (
    <Screen name="mods" title={t("deck.app.tabs.mods")} say={say} actions={actions}>
      <SfSelfHostedNotice profile={mods.profile} found={mods.found.data} />
      <EmlRNotice found={mods.found.data} />
      <ShroudlinkNotice game={game} mods={mods} deck />
      {game && retry.length > 0 && (
        <DeckButton id="retry-greeneye" onClick={() => void offerGreeneye(qc, game, retry.map((r) => ({ kind: "greeneye", id: r.id, name: r.name })))}>
          {retry[0].greeneye === "off" ? t("companions.install") : t("companions.repair")}
        </DeckButton>
      )}
      {loaded && restoreTargets.map((target) => (
        <DeckButton key={target.key} id={`restore-${target.kind}-${target.id}`} onClick={() => mods.toggle(target, true)}>
          {t("companions.turnOnTarget", { name: labelOf(target) })}
        </DeckButton>
      ))}
      <ForeignClashNotice game={game} mods={mods} deck />
      {(params.has("filter") || ackedClashes.length > 0) && (
        <div className="deck-places">
          {params.has("filter") && <DeckButton id="clear-filter" onClick={() => nav("/deck/mods")}>{t("deck.mods.showAll")}</DeckButton>}
          {ackedClashes.length > 0 && (
            <DeckButton id="foreign-clash-manage" onClick={() => setAckedClashesOpen(true)}>
              {t("foreignClashNotice.manageMenu", { count: ackedClashes.length })}
            </DeckButton>
          )}
        </div>
      )}
      {!game ? (
        <DeckButton id="go-home" onClick={() => nav("/deck")}>{t("deck.shared.home")}</DeckButton>
      ) : status.data && !installed ? (
        <DeckButton id="go-kiln" primary onClick={() => nav("/deck/kiln")}>{t("deck.shared.installKiln")}</DeckButton>
      ) : mods.error ? null : !visibleRows.length && !mods.loading ? (
        <DeckButton id="go-add" primary onClick={() => nav("/deck/add")}>{t("deck.app.tabs.addMods")}</DeckButton>
      ) : (
        <>
        {/* not while the profile is still read: the rows are disabled until then, and the chips would take the first stop */}
        {sides.length > 1 && (loaded || !mods.profileId) && (
          <div className="deck-places deck-sides" role="group" aria-label={t("mods.list.sideFilter")}>
            <DeckButton id="side-all" pressed={!sideOn} title={t("mods.list.sideAllTip")} onClick={() => setSide("")}>
              {t("mods.list.sideAll")} <span className="deck-side-n">{named.length}</span>
            </DeckButton>
            {sideChoices(sides).map((x) => (
              <DeckButton key={x} id={`side-${x}`} pressed={sideOn === x} title={t(SIDE_TIP[x])} onClick={() => setSide(x as RowSide)}>
                {t(SIDE_WORD[x])} <span className="deck-side-n">{choiceCount(x, sideN)}</span>
              </DeckButton>
            ))}
          </div>
        )}
        <div className="deck-list deck-scroll" role="list" aria-label={t("deck.app.tabs.mods")}>
          {!listed.length && <p className="deck-say">{t("mods.list.noMatch")}</p>}
          {listed.map((r, i) => {
            const label = labelOf(r);
            return r.found ? (
              <Row key={r.key} id={`found-${r.found.path}`} autoFocus={i === first} title={sel.keys.includes(r.key) ? `✓ ${label}` : label} sub={sub(r)} end={word(r)} dim={r.found.state !== "loads"}
                a={r.found.fix === "dropins" && r.found.kind ? t("deck.mods.loadKind", { kind: KIND_SHORT[r.found.kind] }) : r.found.fix === "add" ? t("common.add") : "-"}
                disabled={!r.found.fix || !loaded || !!busy} onFocus={() => setFocusKey(r.key)} onClick={() => void fix(r)}
                aria-label={sel.keys.includes(r.key) ? t("deck.mods.foundAriaSelected", { name: label, note: r.note?.text ?? "" }) : t("deck.mods.foundAria", { name: label, note: r.note?.text ?? "" })} />
            ) : (
              <Row key={r.key} id={`mod-${r.kind}-${r.id}`} autoFocus={i === first} lit={r.on} a={r.on ? t("deck.mods.turnOff") : t("deck.mods.turnOn")} title={sel.keys.includes(r.key) ? `✓ ${label}` : label} sub={sub(r)} end={word(r)}
                disabled={!loaded} onFocus={() => setFocusKey(r.key)} onClick={() => mods.toggle(r, !r.on)} aria-label={sel.keys.includes(r.key) ? (r.on ? t("deck.mods.ariaOnSelected", { name: label }) : t("deck.mods.ariaOffSelected", { name: label })) : r.on ? t("deck.mods.ariaOn", { name: label }) : t("deck.mods.ariaOff", { name: label })} />
            );
          })}
        </div>
        </>
      )}
      {selMenu && (
        <Dialog name="selected" title={t("deck.mods.selected", { count: picked.length })} onClose={() => setSelMenu(false)} backLabel={t("common.close")}>
          <div className="deck-list" role="group" aria-label={t("deck.mods.selectedAria")}>
            <Row id="sel-on" title={t("deck.mods.switchOn")} sub={selOn.left.length ? t("deck.mods.ofSkipped", { n: selOn.change.filter((c) => !c.companion).length, total: picked.length, skipped: selOn.left.length, why: selOn.left[0].why }) : t("deck.mods.of", { n: selOn.change.filter((c) => !c.companion).length, total: picked.length })} a={t("deck.mods.switchOn")}
              disabled={!loaded || !selOn.change.length} onClick={() => switchPicked(true)} />
            <Row id="sel-off" title={t("deck.mods.switchOff")} sub={selOff.left.length ? t("deck.mods.ofSkipped", { n: selOff.change.filter((c) => !c.companion).length, total: picked.length, skipped: selOff.left.length, why: selOff.left[0].why }) : t("deck.mods.of", { n: selOff.change.filter((c) => !c.companion).length, total: picked.length })} a={t("deck.mods.switchOff")}
              disabled={!loaded || !selOff.change.length} onClick={() => switchPicked(false)} />
            <Row id="sel-remove" title={t("deck.mods.removeEllipsis")} sub={running ? t("deck.shared.closeGameFirst") : picked.length > toRemove.length ? t("deck.mods.ofSkipped", { n: toRemove.length, total: picked.length, skipped: picked.length - toRemove.length, why: notRemovableText() }) : t("deck.mods.of", { n: toRemove.length, total: picked.length })} a={t("common.remove")}
              disabled={running || !toRemove.length} onClick={() => { setSelMenu(false); setRemovingMany(expandPairedRemovals(toRemove)); }} />
            <Row id="sel-clear" title={t("deck.mods.clear")} sub={t("deck.mods.unselectAll", { count: picked.length })} a={t("deck.mods.clear")} onClick={() => { setSelection(gid, owner, NONE); setSelMenu(false); }} />
          </div>
        </Dialog>
      )}
      {companionMenuRow && companionMenuRow.pairedCompanion && (() => {
        const comp = companionMenuRow.pairedCompanion;
        const compIssue = companionIssueNote(companionMenuRow, comp);
        const toggleTitle = companionMenuRow.on
          ? (comp.on ? t("companions.menuTurnOff") : t("companions.menuTurnOn"))
          : (companionMenuRow.companionOptedOut ? t("companions.menuInclude") : t("companions.menuKeepOff"));
        const toggleTarget = companionMenuRow.on ? !comp.on : !!companionMenuRow.companionOptedOut;
        const statusText = compIssue?.text ?? (companionMenuRow.on
          ? (comp.on ? t("companions.detailActive") : t("companions.detailOptedOut"))
          : (companionMenuRow.companionOptedOut ? t("companions.detailOptedOut") : t("companions.detailWithMod")));
        const toggleEnd = companionMenuRow.on
          ? <Word tone={comp.on ? "ember" : "idle"}>{comp.on ? t("deck.shared.on") : t("deck.shared.off")}</Word>
          : <Word tone="idle">{companionMenuRow.companionOptedOut ? t("deck.shared.off") : t("companions.detailWithMod")}</Word>;
        const cookTargets = game
          ? [companionMenuRow, comp].filter((row) => row.kind === "kiln" && row.on && cookable.has(row.id))
          : [];
        return (
          <Dialog name="companion" title={t("companions.deckManage")} onClose={() => setCompanionMenuKey(null)} backLabel={t("common.close")}>
            <p className="deck-note">{fullLabelOf(comp)}{comp.version ? ` · ${comp.version}` : ""} · {statusText}</p>
            <div className="deck-list" role="group" aria-label={t("companions.detailHeading")}>
              <Row id="companion-toggle" title={toggleTitle} sub={statusText} a={t("deck.shared.change")}
                end={toggleEnd}
                onClick={() => mods.toggleCompanion(companionMenuRow, comp, toggleTarget)} />
              {cookTargets.map((cookTarget) => (
                <Row key={cookTarget.key} id={cookTarget === comp ? "companion-cook-settings" : "companion-cook"}
                  title={cooking === cookTarget.key ? t("deck.mods.cooking") : t("deck.mods.cookAgain")}
                  sub={cookTarget === comp ? fullLabelOf(comp) : labelOf(companionMenuRow)} a={t("deck.mods.cookAgain")}
                  disabled={running || !!cooking} onClick={() => {
                    setCompanionMenuKey(null);
                    setCooking(cookTarget.key);
                    void cookAgain(game!.id, cookTarget.id, cookTarget === comp ? fullLabelOf(comp) : labelOf(companionMenuRow)).finally(() => {
                      setCooking(null);
                      void qc.invalidateQueries({ queryKey: ["cook_plan"] });
                    });
                  }} />
              ))}
              {removable(comp) && (
                <Row id="companion-remove-only" title={t("companions.detailRemoveOnly")} sub={fullLabelOf(comp)} a={t("common.remove")}
                  disabled={running} onClick={() => { setCompanionMenuKey(null); setRemoving({ row: comp, version: null }); }} />
              )}
            </div>
          </Dialog>
        );
      })()}
      {removingMany && (() => {
        const manyCompanions = leftBehindSettings(removingMany, mods.rows);
        const manyCompanionNotes = removalCompanionNotes(manyCompanions, allSharedNames);
        const manySameName = removalSameNameNote(removingMany, mods.rows, manyCompanions, allSharedNames);
        return (
        <Dialog name="remove-many" title={t("deck.mods.removeManyTitle", { count: removingMany.length })} onClose={() => setRemovingMany(null)} wide
          buttons={<>
            <DeckButton onClick={() => setRemovingMany(null)}>{t("common.cancel")}</DeckButton>
            <DeckButton id="remove-many-confirm" primary disabled={!many.ready || running} onClick={async () => {
              const rows = removingMany;
              setRemovingMany(null);
              setFocusKey(null);
              try {
                const r = await removeMany(qc, rows, many.users, async () => { mods.edit.update((p) => withoutRows(p, rows)); return mods.edit.flush(); }, rmSettings, fullLabelOf, mods.profile?.companionOptOuts);
                setSelection(gid, owner, NONE);
                if (r.settingsNotes.length) toast.info(t("shell.removeMod.settingsLeft"), r.settingsNotes.join(" "), { ms: 0 });
                if (!r.left.length) toast.ok(t("deck.mods.removedMany", { count: r.removed.length }));
                else toast.info(r.removed.length ? t("deck.mods.removedLeft", { removed: r.removed.length, left: r.left.length }) : t("deck.mods.nothingRemoved"),
                  t("deck.mods.leftDetail", { count: r.left.length, lines: r.left.map((l) => `${l.name}: ${l.why}`).join(" ") }), { ms: 0 });
              } catch (e) { toast.error(e); }
            }}>{t("deck.mods.removeCount", { count: removingMany.length })}</DeckButton>
          </>}>
          <p className="deck-note">{!many.ready ? t("deck.mods.checkingUses") : many.error ? t("deck.mods.checkFailed", { error: many.error }) : t("deck.mods.filesLeave")}</p>
          <ul className="deck-remove-list deck-scroll" aria-label={t("deck.mods.toRemoveAria")}>
            {removingMany.map((r) => {
              const o = many.others.get(r.key) ?? [];
              return <li key={r.key}>{fullLabelOf(r)}{o.length ? <span className="deck-dim"> {t("deck.mods.listsItToo", { count: o.length, names: o.join(", ") })}</span> : null}</li>;
            })}
          </ul>
          {manyCompanionNotes.length > 0 && (
            <div className="deck-remove-warn" role="note" data-testid="remove-companion-warning">
              {manyCompanionNotes.map((line, i) => <p key={i} className="deck-note">{line}</p>)}
            </div>
          )}
          {manySameName && <p className="deck-note deck-remove-note" data-testid="remove-same-name-note">{manySameName}</p>}
          {settingsRow(true)}
        </Dialog>
        );
      })()}
      {removing && (() => {
        const pairedRm = hasPairedRemoval(removing);
        const removeComp = pairedRm && rmIncludeCompanion;
        const rmCompanions = removalCompanionsForTarget(removing, mods.rows, removeComp);
        const rmCompanionNotes = removalCompanionNotes(rmCompanions, allSharedNames);
        const rmSameName = removalSameNameNote(effectiveRemoveRows(removing, removeComp), mods.rows, rmCompanions, allSharedNames, isUnusedVersionRemoval(removing));
        const rmLabel = removing.row.pairedInto ? fullLabelOf(removing.row) : labelOf(removing.row);
        return (
        <Dialog name="remove" title={t("deck.mods.removeTitle", { name: rmLabel })} onClose={() => setRemoving(null)}
          buttons={<>
            <DeckButton onClick={() => setRemoving(null)}>{t("common.cancel")}</DeckButton>
            <DeckButton id="remove-confirm" primary disabled={!checked || running} onClick={async () => {
              const target = removing;
              const dropTargets = effectiveRemoveRows(target, removeComp);
              setRemoving(null);
              setFocusKey(null);
              try {
                const s = await removeMod(qc, target, check.users.data, async () => { mods.dropMany(dropTargets); return mods.edit.flush(); }, rmSettings, removeComp, mods.profile?.companionOptOuts);
                toast.ok(removeComp ? t("companions.removedWithCompanion", { name: rmLabel }) : t("deck.mods.removed", { name: rmLabel }));
                const notes = settingsNotes(s);
                if (notes) toast.info(t("shell.removeMod.settingsLeft"), notes, { ms: 0 });
              } catch (e) { toast.error(e); }
            }}>{t("common.remove")}</DeckButton>
          </>}>
          <p className="deck-note">{check.message}</p>
          {pairedRm && removing.companion && (
            <Row id="remove-companion-toggle" title={t("companions.removeInclude", { name: fullLabelOf(removing.companion) })}
              sub={t("companions.removeIncludeHint")} a={t("deck.shared.change")}
              aria-label={`${t("companions.removeInclude", { name: fullLabelOf(removing.companion) })}: ${rmIncludeCompanion ? t("deck.shared.on") : t("deck.shared.off")}`}
              end={<Word tone={rmIncludeCompanion ? "ember" : "warn"}>{rmIncludeCompanion ? t("deck.shared.on") : t("deck.shared.off")}</Word>}
              onClick={() => setRmIncludeCompanion((on) => !on)} />
          )}
          {rmCompanionNotes.length > 0 && (
            <div className="deck-remove-warn" role="note" data-testid="remove-companion-warning">
              {rmCompanionNotes.map((line, i) => <p key={i} className="deck-note">{line}</p>)}
            </div>
          )}
          {rmSameName && <p className="deck-note deck-remove-note" data-testid="remove-same-name-note">{rmSameName}</p>}
          {wholeMod(removing) && settingsRow(false)}
        </Dialog>
        );
      })()}
      <AcknowledgedClashesModal open={ackedClashesOpen} onClose={() => setAckedClashesOpen(false)} game={game} mods={mods} deck />
    </Screen>
  );
}
