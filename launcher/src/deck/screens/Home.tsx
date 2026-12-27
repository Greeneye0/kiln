import { StoppedStartNotice } from "../../shell/StoppedStartNotice";
// Deck Home: the game's name, how many mods are on (every kind counts), the big Play button (the kiln's mouth), Kiln's
// state with its one next step (Install, Update, Find game), and the last boot in one line. Only a profile other than
// the default is named; profiles are switched in Settings (the desktop UI's, or the Deck's).
// When ShroudForge's startup pass failed at the last start (engine_status `startupFailed`, sf_startup.rs), a line says
// so and a button opens the whole text (what happened, the mods it left out, what to change) in a dialog the right stick
// scrolls: on a Deck nothing else shows it (player report 327). When the pass failed in one mod and ran again without it
// (`startupSkipped`), the same line and dialog name that mod; the other mods loaded.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { ProfileSummary } from "../../api/commands";
import { ArrowRight, ArrowUp, BookOpen, Plus } from "lucide-react";
import { memo, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import { GAME_POLL_MS, invalidateGame, qk, showActive, useGame, useGameStatus, useLaunchState, useNexusEnabled, usePoll, useProfiles, useRuntimeChanges } from "../../api/hooks";
import { KIND_SHORT } from "../../api/kinds";
import { badgeWord } from "../../ui/StatusPill";
import * as up from "../../api/updates";
import type { ModUpdateStatus } from "../../api/updates";
import { engineStatusKey } from "../../components/EngineStatus";
import { KilnArch, PlayGlyph, errorText, toast, useTasks } from "../../ui";
import type { KilnArchHandle } from "../../ui/KilnArch";
import { useHearthEggs } from "../../shell/forgeEggs";
import { HearthWhisper } from "../../shell/ForgeHearth";
import { glimmerProps } from "../../ui/motion";
import { ElapsedClock, clock, usePlayControl } from "../../shell/play";
import { kilnStat } from "../../shell/playWord";
import { applyingWord } from "../../shell/applying";
import { startWords } from "../../shell/startProgress";
import { StartBar } from "../../shell/StartPanel";
import { detectGames, useDetect, useEnsureProfile, useKilnInstall } from "../../shell/firstRun";
import { notifyLibraryChanged } from "../../shell/libraryChanged";
import { ModIcon, iconRef } from "../../shell/modIcons";
import { crossEngineNames, displayRows, rowLabel, rowSide, type ModRow } from "../../shell/mods";
import { availableUpdate, countAvailableUpdates, modUpdatesQueryOptions, openUpdatePage, statusOf } from "../../shell/modUpdates";
import { useNewLook } from "../../shell/newLook";
import { notifyActivation } from "../../shell/notices";
import { DeckModUpdate, deckPageActions, DeckUpdateList, useAskedPage, useModInstall, type ModInstall } from "../../modInstall";
import { savesSwap, swapQuestion, swapResult, type SavesSwap } from "../../shell/profileSwap";
import { isDefaultProfile, useMods } from "../../shell/useMods";
import { extractModDetails, safeExternalUrl } from "../../pages/mods/details";
import { FindGameDialog, InstallDialog, PlayOnceDialog, ProfileDialog } from "../dialogs";
import { DeckButton, Dialog, Row, Screen, Word } from "../ui";
import { bootLine, kilnLabel } from "../status";
import { deckFire } from "../Fire";
import { archHeat, HEARTH_POSE, hearthHeat, igniteHearth } from "../deckMotion";
import type { Heat } from "../../shell/Stage";
import type { DeckAction } from "../layers";
import { useT } from "../../i18n";
import { DeckSendToSupport } from "../../community/parts";
import { DeckMemoryNote } from "../../components/MemoryNotice";
import { crashLine, useCrashNotice } from "../../community/crash";
import { DeckCodeDialog, DeckShareDialog } from "../../crucible/DeckCrucible";
import { DeckExportDialog } from "../../crucible/DeckExport";
import { useCrucibleOn } from "../../crucible/state";
import CRUCIBLE_MARK from "../../assets/crucible/mark-128.png";

type Open = null | "install" | "update" | "once" | "find" | "share" | "code" | "export" | "profile" | "modpacks";

/** (33.12 Round 3) The Deck hearth: KilnArch at Home's heat, warmed to "hover" while Play has the focus and would act
 *  (deckMotion.ts hearthHeat), over a compositor-only glow layer posed per heat (HEARTH_POSE; deck.css .deck-hearth).
 *  The focus is this component's own state: moving the focus re-renders the hearth alone, never Home.
 *  (33.12 Round 4 E6) L3 + R3 stoke it and light the Masterwork Flame (deck/DeckApp.tsx, shell/forgeEggs.ts). */
const DeckHearth = memo(function DeckHearth({ heat, ready }: { heat: Heat; ready: boolean }) {
  const ref = useRef<HTMLDivElement>(null);
  const arch = useRef<KilnArchHandle>(null);
  const egg = useHearthEggs(arch);
  const [playFocused, setPlayFocused] = useState(false);
  useEffect(() => {
    const card = ref.current?.closest(".deck-d6-command");
    if (!card) return;
    const check = () => {
      const a = document.activeElement;
      setPlayFocused(!!a && card.contains(a) && a.matches('[data-deck-id="mouth"]'));
    };
    check();
    card.addEventListener("focusin", check);
    card.addEventListener("focusout", check);
    return () => { card.removeEventListener("focusin", check); card.removeEventListener("focusout", check); };
  }, []);
  const h = hearthHeat(heat, playFocused, ready);
  const pose = HEARTH_POSE[h];
  return (
    <>
      <KilnArch ref={arch} heat={archHeat(h)} className={h === "hover" ? "heat-hover" : undefined} masterwork={egg.masterwork} stoke={egg.stoke} />
      <div ref={ref} className="deck-hearth" data-heat={h} data-testid="deck-hearth" aria-hidden>
        <div className="deck-hearth-glow" style={{ "--hg-o": pose.opacity, "--hg-s": pose.scale } as CSSProperties} />
      </div>
      <HearthWhisper whisper={egg.whisper} className="deck-egg-whisper" />
    </>
  );
});

export default function Home() {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const ctl = usePlayControl();
  const newLook = useNewLook();
  const nexusEnabled = useNexusEnabled();
  const { game, loading, error } = useGame();
  const looking = useDetect((s) => s.busy);
  const tried = useDetect((s) => s.tried);
  const kiln = useKilnInstall(game);
  const status = useGameStatus(game?.id);
  const launch = useLaunchState(game?.id);
  const profiles = useProfiles();
  const mods = useMods(game);
  useEnsureProfile(game);
  const updates = useQuery({ ...modUpdatesQueryOptions(), enabled: newLook });
  // installing updates (../../modInstall): null in a build that installs none, and until the check has answered
  const mi = useModInstall(game, mods);
  const [focusModKey, setFocusModKey] = useState<string | null>(null);
  const [detailModKey, setDetailModKey] = useState<string | null>(null);
  const change = useRuntimeChanges((s) => (game ? s.last[game.id] : undefined));
  // what an install says while it downloads the runtime first ("Downloading Kiln ...: 40 MB of 78 MB"); Kiln has its Cancel
  const download = useTasks((s) => {
    const task = change?.state === "running" && change.taskId ? s.tasks[change.taskId] : undefined;
    return task?.stage === "runtime_download" ? task.message : null;
  });
  const engines = useQuery({ queryKey: engineStatusKey(game?.id ?? ""), queryFn: () => api.engineStatus(game!.id), enabled: !!game,
    refetchInterval: usePoll(GAME_POLL_MS) });
  const sfRow = engines.data?.find((e) => e.kind === "shroudforge");
  const sfStartup = sfRow?.startupFailed ?? null;
  const sfSkipped = sfStartup ? null : sfRow?.startupSkipped ?? null;
  // what the line and its dialog say: a failed pass, or a pass that ran without one mod
  const sfNote: SfNote | null = sfStartup
    ? { title: sfStartup.mods.length ? t("deck.home.sfModsTitle") : t("deck.home.sfPassTitle"), text: sfStartup.text,
        word: sfStartup.mods.length ? t("deck.home.sfModsFailed") : t("deck.home.sfPassFailed") }
    : sfSkipped ? { title: t("deck.home.sfSkippedTitle"), text: sfSkipped.text,
        word: t("deck.home.sfModSkipped", { count: Math.max(1, sfSkipped.skipped.length) }) } : null;
  const [open, setOpen] = useState<Open>(null);
  // the note the dialog shows: the one A was pressed on (a poll that changes it neither closes nor reopens the dialog)
  const [sfOpen, setSfOpen] = useState<SfNote | null>(null);
  const s = status.data;
  const rt = s?.runtime;
  const v = ctl.view;

  // the mouth: one word and what A does
  let word: string, sub = "", act: (() => void) | null = null, heat: Heat = "idle";
  // while the game runs the time on the mouth ticks on its own (shell/play.ts ElapsedClock): the shell does not re-render
  // each second any more
  let shown: ReactNode = null;
  // what a screen reader hears for the mouth while the game runs: its state, never the time of the last render (the
  // clock on it ticks on its own; 33.12)
  let mouthAria: string | null = null;
  if (!game && (looking || loading || (!tried && !error))) { word = t("deck.home.looking"); sub = t("deck.home.lookingSub"); heat = "unlit"; }
  else if (!game) { word = t("deck.home.findGame"); sub = t("deck.home.findGameSub"); heat = "unlit"; act = () => void detectGames(qc).then((g) => { if (!g?.some((x) => x.kind === "client")) setOpen("find"); }); }
  // (33.17) not known until the game's status is read: never Install meanwhile (shell/playWord.ts mouthKind)
  else if (v.phase === "none" || !ctl.known) { word = t("deck.home.play"); sub = status.error ? errorText(status.error) : t("deck.home.checkingGame"); heat = "unlit"; }
  else if (v.phase === "updating") { word = t("deck.home.updating"); sub = t("deck.shared.steamUpdating"); heat = "low"; }
  else if (!ctl.installed && !ctl.running && kiln.installing) { word = t("deck.home.installing"); sub = t("deck.home.intoFolder"); heat = "low"; }
  else if (!ctl.installed && !ctl.running && kiln.shroudforge) { word = t("deck.home.shroudforge"); sub = t("deck.home.shroudforgeSub"); heat = "unlit"; act = () => nav("/deck/kiln"); }
  else if (!ctl.installed && !ctl.running) { word = t("deck.home.install"); sub = t("deck.home.intoFolder"); act = () => setOpen("install"); }
  else if (ctl.timeline) { word = t("deck.shared.starting"); heat = "flare"; }
  else if (ctl.starting) { word = t("deck.shared.starting"); sub = t("deck.home.waitingKiln"); heat = "flare"; }
  else if (ctl.running) {
    word = ctl.elapsed !== null ? clock(ctl.elapsed) : v.label; sub = v.label; heat = "embers";
    if (ctl.startedAt !== null) { shown = <ElapsedClock since={ctl.startedAt} />; mouthAria = v.label; }
  }
  // (29.18) a profile is being applied to the game, whatever started it: Play waits for it (shell/applying.ts)
  else if (ctl.applying) { word = t("deck.home.play"); sub = applyingWord(ctl.applying); heat = "low"; }
  else { word = t("deck.home.play"); if (ctl.canPlay && !kiln.installing) act = () => ctl.play("profile"); }

  // a start that says what it does: the step and the time left under the mouth's word, the bar and the step's line in
  // the text column
  const tl = ctl.timeline;
  const tw = tl ? startWords(tl) : null;
  if (tw) sub = tw.first ? tw.stepOf : tw.short;
  // the fire: the mouth stands on Home, at this heat (Fire.tsx). Home's own field, not the top bar's: the bar renders on
  // its own too (a gamepad connecting), and the one that rendered last used to set the heat for both
  useLayoutEffect(() => { deckFire.home = heat; return () => { deckFire.home = null; }; }, [heat]);
  useEffect(() => { deckFire.play = true; return () => { deckFire.play = false; deckFire.hot = false; }; }, []);
  const other = rt?.installed && mods.summary && !isDefaultProfile(mods.summary) ? mods.summary.name : null;
  const count = !rt?.installed || !mods.profileId || mods.loading ? null
    : mods.count.off ? t("deck.shared.modsOnOff", { count: mods.count.on, off: mods.count.off }) : t("deck.shared.modsOn", { count: mods.count.on });
  const boot = bootLine(launch.data);
  const kilnVer = rt?.receipt?.runtime.version ?? null;
  // Kiln's state and its next step
  let kilnWord: { text: string; tone: "ok" | "warn" | "err" | "idle" };
  if (!game) kilnWord = { text: t("deck.home.gameNotFound"), tone: "warn" };
  else if (change?.state === "failed") kilnWord = { text: t("deck.shared.whatFailed", { what: change.what }), tone: "err" };
  else if (download) kilnWord = { text: download, tone: "idle" };
  else if (!rt) kilnWord = { text: t("deck.shared.checking"), tone: "idle" };
  else if (!rt.installed) kilnWord = { text: kiln.shroudforge ? t("deck.home.shroudforgeHere") : t("deck.shared.kilnNotInstalled"), tone: "warn" };
  // (dev.29) the game's Kiln came with a test build; Play puts this launcher's own in first (shell/play.ts)
  else if (rt.switchBack) kilnWord = { text: t("deck.home.kilnFromBeta", { version: kilnLabel(kilnVer ?? ""), to: kilnLabel(rt.switchBack.to) }), tone: "warn" };
  else if (rt.upgradeAvailable) kilnWord = { text: t("deck.home.kilnUpdateReady", { version: kilnLabel(kilnVer ?? "") }), tone: "warn" };
  else kilnWord = { text: t("deck.home.kilnVersion", { version: kilnLabel(kilnVer ?? "") }), tone: "ok" };
  const crash = useCrashNotice(game?.id);
  const advice = rt?.installed && s?.launchOptions?.advice && (!s.launchOptions.hasDllOverride || s.launchOptions.chainedOverrideMissing);

  const canExport = !!game && !!rt?.installed && !!mods.profileId;
  const crucible = useCrucibleOn() && canExport;
  const visibleRows = useMemo(() => mods.displayRows ?? displayRows(mods.rows), [mods.displayRows, mods.rows]);
  const sharedNames = useMemo(() => crossEngineNames(visibleRows), [visibleRows]);
  const labelOf = (r: ModRow) => rowLabel(r, sharedNames);
  const profileList = profiles.data ?? [];
  const visibleProfiles = useMemo(() => {
    if (profileList.length <= 3) return profileList;
    const idx = profileList.findIndex((p) => p.id === mods.profileId);
    if (idx < 0 || idx < 3) return profileList.slice(0, 3);
    return [profileList[0], profileList[1], profileList[idx]];
  }, [profileList, mods.profileId]);
  // (33.12 O4) a load that swaps worlds and characters asks first (the dialog below); its notice says what moved and
  // that the backend backed the outgoing saves up before the swap
  const [swapAsk, setSwapAsk] = useState<{ p: ProfileSummary; swap: Exclude<SavesSwap, null> } | null>(null);
  const loadProfile = useMutation({
    mutationFn: ({ id }: { id: string; swap: SavesSwap; previous: string | null }) => api.profileActivate(id, game!.id),
    onMutate: ({ id }) => showActive(qc, game!.id, id),
    onSuccess: (r, { id, swap, previous }) => {
      qc.setQueryData(qk.active(game!.id), r);
      invalidateGame(qc, game!.id);
      const pName = profileList.find((p) => p.id === id)?.name ?? id;
      if (swap) {
        void qc.invalidateQueries({ queryKey: qk.backups(game!.id) });
        void qc.invalidateQueries({ queryKey: qk.profileSaves(game!.id) });
      }
      toast.ok(t("profilesSettings.loadedToast", { name: pName }), swap ? swapResult(t, swap, pName, previous) : undefined);
      notifyActivation(r);
    },
    onError: (e, vars, undo) => {
      undo?.();
      if (!notifyLibraryChanged(qc, e, () => loadProfile.mutate(vars))) toast.error(e);
    },
  });
  const curProfile = profileList.find((p) => p.id === mods.profileId) ?? null;
  const pickProfile = (p: ProfileSummary) => {
    const swap = savesSwap(p, curProfile);
    if (swap) setSwapAsk({ p, swap });
    else loadProfile.mutate({ id: p.id, swap: null, previous: curProfile?.name ?? null });
  };
  const updateOf = (r: ModRow): ModUpdateStatus | undefined => (newLook && !r.found ? statusOf(updates.data, r.kind, r.id) : undefined);
  const updateCount = useMemo(() => newLook ? countAvailableUpdates(mods.rows, updates.data, mi?.offered) : 0,
    [newLook, updates.data, mods.rows, mi]);
  const [updatesOpen, setUpdatesOpen] = useState(false);
  const focusedMod = focusModKey ? visibleRows.find((r) => r.key === focusModKey) ?? null : null;
  const detailMod = detailModKey ? visibleRows.find((r) => r.key === detailModKey) ?? mods.rows.find((r) => r.key === detailModKey) ?? null : null;
  // (the Classic look's Home has no page of a mod: Mods has)
  useAskedPage((key) => { if (newLook) setDetailModKey(key); else nav("/deck/mods"); return newLook; });
  const actions: DeckAction[] = [];
  // (33.12) Help left the LB/RB bar in Hearth Dusk: View opens it, and the hint bar says so on Home
  if (newLook) actions.push({ button: "select", label: t("newLook.toolsHelp"), run: () => nav("/deck/help") });
  if (newLook && focusedMod) {
    const key = focusedMod.key;
    actions.push({ button: "y", label: t("newLook.deck.modDetails"), run: () => setDetailModKey(key) });
  }
  if (game && rt?.installed) {
    const playFromList = newLook && focusedMod && word === t("deck.home.play") ? act : null;
    actions.push({
      button: "x",
      label: playFromList ? t("deck.home.play") : t("deck.dialogs.playOnce"),
      run: playFromList ?? (() => setOpen("once")),
      disabled: !ctl.canPlay || kiln.installing,
    });
  }
  const playDisabled = !act && !ctl.starting && !ctl.running && !ctl.applying && !kiln.installing;
  const glimmer = glimmerProps(newLook);

  const dialogs = (
    <>
      {(open === "install" || open === "update") && game && <InstallDialog game={game} update={open === "update"} onClose={() => setOpen(null)} />}
      {open === "once" && <PlayOnceDialog onClose={() => setOpen(null)} onPlay={(m) => ctl.play(m)} />}
      {open === "find" && <FindGameDialog onClose={() => setOpen(null)} />}
      {open === "profile" && game && <ProfileDialog game={game} onClose={() => setOpen(null)} />}
      {open === "modpacks" && (
        <ModpacksShareDialog
          canExport={canExport}
          crucible={crucible}
          profileName={mods.summary?.name ?? mods.profileId ?? ""}
          onPick={(which) => setOpen(which)}
          onClose={() => setOpen(null)}
        />
      )}
      {open === "export" && mods.profileId && <DeckExportDialog profileId={mods.profileId} profileName={mods.summary?.name ?? mods.profileId} onClose={() => setOpen(null)} />}
      {open === "share" && mods.profileId && <DeckShareDialog profileId={mods.profileId} profileName={mods.summary?.name ?? mods.profileId} onClose={() => setOpen(null)} />}
      {open === "code" && <DeckCodeDialog onClose={() => setOpen(null)} />}
      {sfOpen && <SfStartupDialog note={sfOpen} onClose={() => setSfOpen(null)} />}
      {updatesOpen && mi && <DeckUpdateList mi={mi} rows={mods.rows} onPage={(r) => setDetailModKey(r.key)} onClose={() => setUpdatesOpen(false)} />}
      {swapAsk && (
        <Dialog name="profile-swap" title={t("newLook.profiles.askTitle", { name: swapAsk.p.name })} onClose={() => setSwapAsk(null)} backLabel={t("common.cancel")}
          buttons={<>
            <DeckButton primary onClick={() => {
              const a = swapAsk;
              setSwapAsk(null);
              if (!ctl.running && !loadProfile.isPending) loadProfile.mutate({ id: a.p.id, swap: a.swap, previous: curProfile?.name ?? null });
            }}>{t("profilesSettings.load")}</DeckButton>
            <DeckButton onClick={() => setSwapAsk(null)}>{t("common.cancel")}</DeckButton>
          </>}>
          <p className="deck-line deck-wrap" data-testid="deck-profile-swap-ask">{swapQuestion(t, swapAsk.swap, curProfile?.name ?? null)}</p>
        </Dialog>
      )}
      {detailMod && (
        <DeckHomeModDetailDialog
          row={detailMod}
          title={labelOf(detailMod)}
          updateStatus={updateOf(detailMod)}
          nexusEnabled={nexusEnabled}
          canToggle={!!mods.profile && mods.paired && !detailMod.found}
          mi={mi}
          onToggle={() => mods.toggle(detailMod, !detailMod.on)}
          onClose={() => setDetailModKey(null)}
        />
      )}
    </>
  );

  if (newLook) {
    const setup = !rt?.installed && !tl && !ctl.running && !crash && !sfNote && change?.state !== "failed";
    const isPlainPlay = !!act && word === t("deck.home.play");
    const runtimeTone = kilnWord.tone === "ok" ? "ok" : kilnWord.tone === "err" ? "err" : "warn";
    const blocked = mods.rows.filter((r) => r.on && r.wontRun).length;
    const warnings = mods.preview.data?.warnings.length ?? 0;
    const healthTone = blocked || boot.tone === "err" ? "err" : warnings || updateCount || boot.tone === "warn" ? "warn" : "ok";
    const profileBlocked = !game || !rt?.installed || ctl.running || loadProfile.isPending;
    const sideLabelOf = (r: ModRow) => {
      const s = rowSide(r);
      return s === "client" ? t("mods.details.sideClient") : s === "server" ? t("mods.details.sideServer") : s === "both" ? t("mods.details.sideBoth") : "";
    };
    const shownMods = visibleRows.slice(0, 12);
    return (
      <Screen name="home" className="deck-home deck-d6-home" actions={actions}>
        <div className={setup ? "deck-d6-grid setup" : "deck-d6-grid"}>
          <section className="deck-d6-card deck-d6-command">
            <div className="deck-d6-hero">
              <DeckHearth heat={heat} ready={!!act} />
              {/* (33.12 owner review) the hearth is the picture; the game's name stays for screen readers */}
              <h1 className="k-sr-only">Enshrouded</h1>
            </div>

            <StoppedStartNotice ctl={ctl} deck />
            {game && crash && !ctl.running && <p className="deck-d6-alert err" data-testid="deck-crash"><Word tone="err">{t("community.banner.crashTitle")}</Word> <span>{crashLine(crash)}</span></p>}
            {game && sfNote && <p className="deck-d6-alert warn" data-testid="deck-sf-startup"><Word tone="warn">{sfNote.word}</Word></p>}

            {/* Keep aria-disabled focus parking while starting, running, applying a profile, or installing Kiln. */}
            <button
              type="button"
              className={"deck-d6-play" + (ctl.running ? " running" : "") + (ctl.starting ? " starting" : "") + (!act ? " parked" : "")}
              disabled={playDisabled && !loading && !looking && v.phase !== "none"}
              aria-disabled={!act || undefined}
              onClick={(e) => {
                // the bellows' breath starts in this click, before the start holds the game's fire (deckMotion.ts)
                if (isPlainPlay) igniteHearth(e.currentTarget.closest(".deck-d6-command")?.querySelector(".deck-hearth-glow"));
                act?.();
              }}
              data-deck-autofocus=""
              data-deck-id="mouth"
              data-deck-a={act ? word : undefined}
              data-glimmer={act ? "" : undefined}
              aria-label={mouthAria ?? (sub ? t("deck.home.mouthAria", { word, sub }) : word)}
              onPointerEnter={act ? glimmer.onPointerEnter : undefined}
              onFocus={(e) => { setFocusModKey(null); deckFire.hot = !!act; if (act) glimmer.onFocus?.(e); }}
              onBlur={() => { deckFire.hot = false; }}
            >
              <span className="k-forge-sheen" aria-hidden />
              <span className={"deck-d6-play-main" + (isPlainPlay ? " plain" : "")}>
                {isPlainPlay && <PlayGlyph />}
                <span>{shown ?? word}</span>
              </span>
              {sub && <span className="deck-d6-play-sub">{sub}</span>}
            </button>

            {game && rt?.installed && !ctl.running && !ctl.starting && (
              <DeckMemoryNote gameId={game.id} profileId={mods.profileId ?? null} />
            )}

            {game && rt?.installed && visibleProfiles.length > 0 && (
              <div className="deck-d6-profiles" role="group" aria-label={t("profilesSettings.title")} data-testid="deck-profile">
                {visibleProfiles.map((p) => {
                  const active = p.id === mods.profileId;
                  // (33.12 Round 3) mid-game the other profiles stay on the pad's path, parked: A shakes them (DeckApp
                  // press) instead of the focus skipping them without a word
                  const parked = !active && profileBlocked;
                  return (
                    <button
                      key={p.id}
                      type="button"
                      className={"deck-d6-profile-seg" + (active ? " on" : "")}
                      aria-pressed={active}
                      title={p.name}
                      data-deck-id={`profile-${p.id}`}
                      data-deck-a={parked ? "-" : active ? t("deck.shared.change") : t("profilesSettings.load")}
                      aria-disabled={parked || undefined}
                      onFocus={() => setFocusModKey(null)}
                      onClick={() => {
                        if (active) setOpen("profile");
                        else if (!profileBlocked) pickProfile(p);
                      }}
                    >
                      <span>{p.name}</span>
                    </button>
                  );
                })}
              </div>
            )}

            {setup && !game && !looking && tried && (
              <DeckButton id="pick-folder" a={t("common.open")} onClick={() => setOpen("find")}>{t("deck.home.pickFolder")}</DeckButton>
            )}
            {!setup && <div className="deck-d6-stats">
              <button
                type="button"
                className="deck-d6-stat-btn"
                data-deck-id="home-runtime"
                data-deck-a={t("common.open")}
                onFocus={() => setFocusModKey(null)}
                onClick={() => {
                  if (!game) setOpen("find");
                  // (33.17) the install only once the status says Kiln is not in the game; before it, the Kiln screen
                  else if (kilnStat({ known: !!s, failed: !!status.error, installed: !!rt?.installed }) === "missing" && !kiln.shroudforge) setOpen("install");
                  else if (rt?.upgradeAvailable) setOpen("update");
                  else nav("/deck/kiln");
                }}
              >
                <i className={`deck-d6-dot ${runtimeTone}`} aria-hidden />
                <span className="deck-d6-stat-label">
                  {t("newLook.runtimeLabel")}
                  {kilnVer && <code className="deck-mono" title={kilnLabel(kilnVer)}>{kilnVer.split("+")[0]}</code>}
                </span>
                <span className={`deck-d6-stat-val ${runtimeTone}`} data-testid="deck-kiln-state">
                  {rt?.installed && !rt.upgradeAvailable && !rt.switchBack && change?.state !== "failed" && change?.state !== "running" ? t("newLook.runtimeReady") : kilnWord.text}
                </span>
              </button>

              {game && rt?.installed && <button
                type="button"
                className="deck-d6-stat-btn"
                data-deck-id="home-health"
                data-deck-a={t("common.open")}
                onFocus={() => setFocusModKey(null)}
                // (when the tile tells of a failed start instead of updates, it leads to the mods as before)
                onClick={() => (mi && updateCount && boot.tone !== "err" && boot.tone !== "warn" ? setUpdatesOpen(true) : nav("/deck/mods"))}
              >
                <i className={`deck-d6-dot ${healthTone}`} aria-hidden />
                <span className="deck-d6-stat-label">{t("newLook.modHealth")}</span>
                <span className="deck-d6-stat-val" data-testid="deck-last-boot">
                  {game && (boot.tone === "err" || boot.tone === "warn")
                    ? <Word tone={boot.tone}>{boot.text}</Word>
                    : <><span>{blocked ? t("newLook.issuesCount", { count: blocked }) : warnings ? t("newLook.warningsCount", { count: warnings }) : t("newLook.noIssues")} · </span><span className={updateCount > 0 ? "gold" : ""}>{t("newLook.updatesCount", { count: updateCount })}</span></>}
                </span>
              </button>}

              {(canExport || crucible) && (
                <button
                  type="button"
                  className="deck-d6-stat-btn"
                  data-deck-id="modpacks-share"
                  data-deck-a={t("common.open")}
                  onFocus={() => setFocusModKey(null)}
                  onClick={() => setOpen("modpacks")}
                >
                  <img className="deck-d6-crucible-mark" src={CRUCIBLE_MARK} alt="" aria-hidden width={28} height={28} />
                  <span className="deck-d6-stat-label">{t("newLook.cruciblePack")}</span>
                  <span className="deck-d6-stat-val gold">{t("newLook.shareImport")} <ArrowRight size={17} aria-hidden /></span>
                </button>
              )}
            </div>}
          </section>

          {!setup && <section className="deck-d6-card deck-d6-load">
            <div className="deck-d6-load-head">
              <div className="deck-d6-load-titlewrap">
                <h2>{t("newLook.modsTitle")}</h2>
                <span className="deck-d6-lit" data-testid="deck-mods">
                  {count ? t("newLook.litCount", { on: mods.count.on, total: visibleRows.length }) : mods.loading ? t("deck.mods.reading") : null}
                </span>
              </div>
              <div className="deck-d6-load-tools">
                {game && rt?.installed && (
                  <button type="button" className="deck-d6-tool-btn" data-deck-id="home-add" data-deck-a={t("common.open")} onFocus={() => setFocusModKey(null)} onClick={() => nav("/deck/add")}>
                    <Plus size={18} aria-hidden /><span>{t("newLook.addShort")}</span>
                  </button>
                )}
                {game && rt?.installed && nexusEnabled && (
                  <button type="button" className="deck-d6-tool-btn" data-deck-id="home-catalog" data-deck-a={t("common.open")} onFocus={() => setFocusModKey(null)} onClick={() => nav("/deck/catalog")}>
                    <BookOpen size={18} aria-hidden /><span>{t("deck.app.tabs.catalog")}</span>
                  </button>
                )}
              </div>
            </div>

            {tl && tw ? (
              <div className="deck-d6-start-wrap" data-testid="deck-start">
                <p className="deck-line deck-start-line" role="status">{tw.line}</p>
                <StartBar t={tl} words={tw} className="k-start-bar deck-start-bar" />
                <p className={"deck-line deck-start-left" + (tl.estimate.slow ? " k-tone-warn" : "")}>{tw.left}{tw.basis && <span className="deck-start-basis"> {tw.basis}.</span>}</p>
                {ctl.waitingForGame && <DeckButton id="stop-waiting" onClick={ctl.stopWaiting}>{t("shell.play.stopWaiting")}</DeckButton>}
              </div>
            ) : (
              <>
                {((crash && !ctl.running) || (ctl.stuck && rt?.installed) || ctl.kilnMissing || change?.state === "failed" || !!sfNote || advice || (!game && !looking && tried)) && (
                  <div className="deck-d6-quick-fixes">
                    {game && rt && v.phase !== "none" && ((crash && !ctl.running) || (ctl.stuck && rt.installed) || ctl.kilnMissing || change?.state === "failed" || !!sfNote) && (
                      <DeckSendToSupport target={{ game: game.id }} kind={crash && !ctl.running ? "crash" : sfNote ? "mod" : "noload"} />
                    )}
                    {game && rt && v.phase !== "none" && sfNote && <DeckButton id="sf-startup" a={t("deck.shared.read")} onClick={() => setSfOpen(sfNote)}>{t("deck.home.sfWhy")}</DeckButton>}
                    {!game && !looking && tried && <DeckButton id="pick-folder" a={t("common.open")} onClick={() => setOpen("find")}>{t("deck.home.pickFolder")}</DeckButton>}
                    {(advice || (ctl.stuck && rt?.installed)) && <DeckButton id="steam-setting" a={t("deck.home.how")} onClick={() => nav("/deck/help")}>{s?.launchOptions?.hasDllOverride && s.launchOptions.chainedOverrideMissing ? t("deck.home.steamSettingAsi") : ctl.stuck ? t("deck.home.notLoading") : t("deck.shared.steamSetting")}</DeckButton>}
                  </div>
                )}

                <div className="deck-d6-list deck-scroll" role="group" aria-label={t("deck.app.tabs.mods")}>
                  {shownMods.length === 0 ? (
                    <p className="deck-d6-empty">{!game ? t("deck.shared.noGame") : !rt?.installed ? t("deck.shared.kilnNotInGame") : mods.loading ? t("deck.mods.reading") : t("mods.list.firstMod")}</p>
                  ) : (
                    <>
                      {shownMods.map((r) => {
                        const label = labelOf(r);
                        const upd = updateOf(r);
                        const hasUpd = mi ? mi.offered(r) : availableUpdate(upd, r.entry?.version);
                        const side = sideLabelOf(r);
                        const kindBadge = r.found ? t("deck.mods.gameFolder") : r.kind ? badgeWord(KIND_SHORT[r.kind]) : "";
                        return (
                          <button
                            key={r.key}
                            type="button"
                            aria-pressed={r.found ? undefined : r.on}
                            className={"deck-d6-row" + (r.on || r.found ? " on" : " off")}
                            data-deck-id={`home-mod-${r.key}`}
                            data-deck-a={r.found ? t("common.open") : t("newLook.deck.toggleMod")}
                            disabled={!r.found && !(mods.profile && mods.paired)}
                            onFocus={() => setFocusModKey(r.key)}
                            onClick={() => (r.found ? nav("/deck/mods") : mods.toggle(r, !r.on))}
                          >
                            <span className={"k-mod-switch deck-d6-medal" + (r.found ? " found" : r.on ? " on" : " off")} aria-hidden="true">
                              <ModIcon kind={r.kind ?? r.found?.kind ?? null} entry={iconRef(r.kind, r.lib, r.entry)} folderIcon={r.folderIcon} />
                              {!r.found && <span className="k-mod-switch-mark" />}
                            </span>
                            <span className="deck-d6-row-main">
                              <span className="deck-d6-row-name">{label}</span>
                              <span className="deck-d6-row-meta">
                                {r.version && <code className="deck-mono">{r.version}</code>}
                                {r.version && (side || !r.on) && " · "}
                                {!r.on && !r.found ? t("newLook.disabled") : side}
                              </span>
                            </span>
                            <span className="deck-d6-row-end">
                              {hasUpd && <span className="deck-d6-upd"><ArrowUp size={14} aria-hidden />{t("common.update")}</span>}
                              {kindBadge && <span className="deck-d6-engine" data-engine={r.kind ?? undefined}>{kindBadge}</span>}
                            </span>
                          </button>
                        );
                      })}
                      {visibleRows.length > shownMods.length && (
                        <button type="button" className="deck-d6-more-mods" data-deck-id="home-all-mods" data-deck-a={t("common.open")} onFocus={() => setFocusModKey(null)} onClick={() => nav("/deck/mods")}>
                          <span>{t("newLook.deck.moreMods", { count: visibleRows.length })}</span>
                          <ArrowRight size={18} aria-hidden />
                        </button>
                      )}
                    </>
                  )}
                </div>
              </>
            )}
          </section>}
        </div>
        {dialogs}
      </Screen>
    );
  }

  return (
    <Screen name="home" className="deck-home" actions={actions}>
      <div className="deck-home-text">
        <div className="deck-kicker">{game?.buildId ? t("deck.home.build", { build: game.buildId }) : "Enshrouded"}</div>
        <h1 className="deck-name">Enshrouded</h1>
        {count && <p className="deck-line" data-testid="deck-mods"><span className="deck-label">{t("deck.home.modsLabel")}</span> {count}{other && <span data-testid="deck-profile"> {t("deck.home.profile", { name: other })}</span>}</p>}
        <p className="deck-line" data-testid="deck-kiln-state"><Word tone={kilnWord.tone}>{kilnWord.text}</Word></p>
        <StoppedStartNotice ctl={ctl} deck />
        {tl && tw && (
          <div className="deck-start" data-testid="deck-start">
            <p className="deck-line deck-start-line" role="status">{tw.line}</p>
            <StartBar t={tl} words={tw} className="k-start-bar deck-start-bar" />
            <p className={"deck-line deck-start-left" + (tl.estimate.slow ? " k-tone-warn" : "")}>{tw.left}{tw.basis && <span className="deck-start-basis"> {tw.basis}.</span>}</p>
          </div>
        )}
        {game && !tl && <p className="deck-line" data-testid="deck-last-boot"><span className="deck-label">{t("deck.home.lastBoot")}</span> <Word tone={boot.tone}>{boot.text}</Word></p>}
        {game && crash && !ctl.running && <p className="deck-line" data-testid="deck-crash"><Word tone="err">{t("community.banner.crashTitle")}</Word> <span className="deck-dim">{crashLine(crash)}</span></p>}
        {game && sfNote && (
          <p className="deck-line" data-testid="deck-sf-startup"><span className="deck-label">{t("deck.home.shroudforge")}</span> <Word tone="warn">{sfNote.word}</Word></p>
        )}
        <div className="deck-home-actions">
          {/* (Discord) a problem offers Kiln support next to its fix; nothing while the Community page is hidden */}
          {game && rt && v.phase !== "none" && ((crash && !ctl.running) || (ctl.stuck && rt.installed) || ctl.kilnMissing || change?.state === "failed" || !!sfNote) && (
            <DeckSendToSupport target={{ game: game.id }} kind={crash && !ctl.running ? "crash" : sfNote ? "mod" : "noload"} />
          )}
          {/* (29.18) Play waits for a game Steam has not started (a launch cancelled in Steam): Play again at once */}
          {game && ctl.waitingForGame && <DeckButton id="stop-waiting" onClick={ctl.stopWaiting}>{t("shell.play.stopWaiting")}</DeckButton>}
          {/* once the game's state is known, as the other actions: the arch takes the first focus (it is disabled before) */}
          {game && rt && v.phase !== "none" && sfNote && <DeckButton id="sf-startup" a={t("deck.shared.read")} onClick={() => setSfOpen(sfNote)}>{t("deck.home.sfWhy")}</DeckButton>}
          {!game && !looking && tried && <DeckButton id="pick-folder" a={t("common.open")} onClick={() => setOpen("find")}>{t("deck.home.pickFolder")}</DeckButton>}
          {game && rt && !rt.installed && !kiln.shroudforge && !kiln.installing && ctl.canPlay && (
            <DeckButton id="install" onClick={() => setOpen("install")}>{t("deck.shared.installKiln")}</DeckButton>
          )}
          {game && rt?.installed && rt.upgradeAvailable && <DeckButton id="update" disabled={!ctl.canPlay || kiln.installing} onClick={() => setOpen("update")}>{t("deck.home.updateKiln")}</DeckButton>}
          {(advice || (ctl.stuck && rt?.installed)) && <DeckButton id="steam-setting" a={t("deck.home.how")} onClick={() => nav("/deck/help")}>{s?.launchOptions?.hasDllOverride && s.launchOptions.chainedOverrideMissing ? t("deck.home.steamSettingAsi") : ctl.stuck ? t("deck.home.notLoading") : t("deck.shared.steamSetting")}</DeckButton>}
          {crucible && <DeckButton id="crucible-share" a={t("crucible.share.button")} onClick={() => setOpen("share")}>{t("crucible.share.button")}</DeckButton>}
          {canExport && <DeckButton id="pack-export" onClick={() => setOpen("export")}>{t("crucible.save.button")}</DeckButton>}
          {crucible && <DeckButton id="crucible-code" onClick={() => setOpen("code")}>{t("crucible.deck.enterCode")}</DeckButton>}
          {change?.state === "failed" && <DeckButton id="kiln-failed" onClick={() => nav("/deck/kiln")}>{t("deck.app.tabs.kiln")}</DeckButton>}
        </div>
      </div>
      {/* while the game starts or runs, a profile is being applied or Kiln is installed, the mouth keeps the focus
          (aria-disabled, A does nothing): a gamepad is never left with nothing focused for the two minutes of a start,
          or after it, nor when an install's task has ended a moment before its change has */}
      <button type="button" className={`deck-mouth heat-${heat}`} disabled={playDisabled} aria-disabled={!act || undefined} onClick={() => act?.()}
        data-deck-autofocus="" data-deck-id="mouth" data-deck-a={act ? word : undefined} aria-label={mouthAria ?? (sub ? t("deck.home.mouthAria", { word, sub }) : word)}
        onFocus={() => { deckFire.hot = !!act; }} onBlur={() => { deckFire.hot = false; }}>
        <span className="deck-mouth-fire" aria-hidden />
        <svg className="deck-mouth-ring" viewBox="0 0 100 88" preserveAspectRatio="none" aria-hidden>
          <path d="M0.6 88V64C1.5 50 4 40 8.8 31 14 22 18 17 23.6 13.5 29 9.5 33 6.5 38.1 4.2 43 2.2 46 1 50 0.6 54 1 57 2.2 61.9 4.2 67 6.5 71 9.5 76.4 13.5 82 17 86 22 91.2 31 96 40 98.5 50 99.4 64V88" />
        </svg>
        <span className="deck-mouth-lab" aria-hidden>
          <span className={"deck-mouth-word" + (word.length > 7 ? " long" : "")}>{shown ?? word}</span>
          {sub && <span className="deck-mouth-sub">{sub}</span>}
        </span>
      </button>
      {dialogs}
    </Screen>
  );
}

/** Consolidated Modpacks & Share dialog (New Look Home): Share to Crucible, Save as file, Enter a code. */
function ModpacksShareDialog({ canExport, crucible, profileName, onPick, onClose }: {
  canExport: boolean; crucible: boolean; profileName: string;
  onPick: (which: "share" | "export" | "code") => void; onClose: () => void;
}) {
  const t = useT();
  return (
    <Dialog name="modpacks-share" title={t("newLook.deck.modpacksShare")} wide onClose={onClose} backLabel={t("common.close")}>
      <div className="deck-list">
        {crucible && (
          <Row id="crucible-share" title={t("crucible.share.button")}
            sub={t("crucible.deck.shareTitle", { name: profileName })}
            a={t("crucible.share.button")} onClick={() => onPick("share")} />
        )}
        {canExport && (
          <Row id="pack-export" title={t("crucible.save.button")}
            sub={<span className="deck-wrap">{t("crucible.deck.exportLocal")}</span>}
            a={t("common.open")} onClick={() => onPick("export")} />
        )}
        {crucible && (
          <Row id="crucible-code" title={t("crucible.deck.enterCode")}
            sub={t("crucible.deck.codeHint")}
            a={t("common.open")} onClick={() => onPick("code")} />
        )}
      </div>
    </Dialog>
  );
}

/** What Home's ShroudForge line says: its word, and the dialog's title and text. */
type SfNote = { title: string; text: string; word: string };

/** ShroudForge's failed startup pass, or its pass that ran without one mod, in full: a long text (the mods it left out,
 *  the cure or what to do), so the body scrolls with the right stick, as the Deck's notices do; A on OK or B closes it. */
function SfStartupDialog({ note, onClose }: { note: SfNote; onClose: () => void }) {
  const t = useT();
  return (
    <Dialog name="sf-startup" title={note.title} wide onClose={onClose}
      backLabel={t("common.close")} buttons={<DeckButton primary onClick={onClose}>{t("common.ok")}</DeckButton>}>
      <div className="deck-scroll" data-kind="warn" style={{ overflowWrap: "anywhere" }}>{note.text}.</div>
    </Dialog>
  );
}

/** Focused mod details dialog on Deck Home (Y button in New Look). */
function DeckHomeModDetailDialog({ mi, row, title, updateStatus, nexusEnabled, canToggle, onToggle, onClose }: {
  mi: ModInstall | null; row: ModRow; title: string; updateStatus: ModUpdateStatus | undefined; nexusEnabled: boolean;
  canToggle: boolean; onToggle: () => void; onClose: () => void;
}) {
  const t = useT();
  const info = extractModDetails(row, updateStatus, nexusEnabled);
  // where Kiln installs updates, its part of the page stands for the link to the update
  const install = mi && row.entry && !row.found ? mi : null;
  const showUpdate = !install && availableUpdate(updateStatus, row.entry?.version);
  const homepage = info.homepage ? safeExternalUrl(info.homepage) : null;
  return (
    <Dialog name="home-mod-details" title={title} wide onClose={onClose} backLabel={t("common.close")}
      actions={install ? deckPageActions(install, row, t) : undefined}
      buttons={<>
        {canToggle && (
          <DeckButton primary={!row.on} autoFocus={!!install} onClick={() => { onToggle(); onClose(); }}>
            {row.on ? t("mods.details.turnOff") : t("mods.details.turnOn")}
          </DeckButton>
        )}
        {showUpdate && updateStatus && (
          <DeckButton data-menu-link={up.pageOf(updateStatus)} onClick={() => openUpdatePage(updateStatus)}>
            {up.updateWords(updateStatus).word}
          </DeckButton>
        )}
        {homepage && (
          <DeckButton data-menu-link={homepage} onClick={() => void api.appOpenUrl(homepage).catch((e) => toast.error(e))}>
            {t("mods.details.homepage")}
          </DeckButton>
        )}
        <DeckButton onClick={onClose}>{t("common.close")}</DeckButton>
      </>}>
      <div className="deck-nl-details-head">
        <span className={"k-mod-switch deck-d6-medal" + (row.found ? " found" : row.on ? " on" : " off")} aria-hidden="true">
          <ModIcon kind={row.kind ?? row.found?.kind ?? null} entry={iconRef(row.kind, row.lib, row.entry)} folderIcon={row.folderIcon} />
          {!row.found && <span className="k-mod-switch-mark" />}
        </span>
        <div className="deck-nl-details-meta">
          <div className="deck-nl-details-tags">
            {info.kind && <span className="deck-nl-badge" data-engine={info.kind}>{badgeWord(KIND_SHORT[info.kind])}</span>}
            {info.version && <span className="deck-mono deck-dim">{info.version}</span>}
            <Word tone={row.on || row.found ? "ok" : "idle"}>{row.on || row.found ? t("newLook.enabled") : t("newLook.disabled")}</Word>
          </div>
          {info.authors.length > 0 && <span className="deck-note">{t("mods.details.author")}: {info.authors.join(", ")}</span>}
        </div>
      </div>
      {install && <DeckModUpdate mi={install} mod={row} />}
      {(info.description || info.found) && <div className="deck-scroll">
        <p className="deck-nl-details-desc">{info.description || t("mods.details.foundEmpty")}</p>
      </div>}
    </Dialog>
  );
}
