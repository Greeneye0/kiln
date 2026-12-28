import { BuildFeatures } from "../components/BuildFeatures";
import { featureRead, partialMode } from "../shell/partialMode";
import { StoppedStartNotice } from "../shell/StoppedStartNotice";
import { ModStartNotice } from "../shell/ModStartNotice";
import { CrashSkipNotice } from "../shell/CrashSkipNotice";
import { noticeFailures, startKey, useDismissedStart } from "../shell/startFailures";
// / Play: in front of the stage. The game's name, one live sentence (how many mods are on, over every kind, and only the
// exceptions a player must know), "Just once" (vanilla, without mods), the list of every mod with a switch
// (pages/mods/MainList.tsx), the boot stages while the game starts, four facts, and the game folder. The mouth
// (shell/AppShell.tsx) is the Play button. Banners (refusal, launch option, Steam update, the game's Kiln older than the
// launcher's with Update game) sit above the name.
// A first start: the launcher looks for the game by itself (shell/firstRun.tsx), then Install Kiln runs right here (the
// mouth and the link open its confirm; the task shows in place of the sentence's links).
// Profiles are a background feature (Settings, Profiles): one is always loaded, "My mods" made by itself when there is
// none; only another one than that is named here, in one small line that leads to Settings.
// The modpack offer is a working dialog (src/pages/servers/ModpackOffer.tsx, loaded when it exists).
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { lazy, Suspense, useEffect, useId, useMemo, useRef, useState, type ComponentType, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { Link, useNavigate } from "react-router-dom";
import { ArrowRight, ChevronDown, FolderPlus, MoreHorizontal, Sparkles } from "lucide-react";
import * as api from "../api/commands";
import type { BootState, GameInstall, LastServer, ProfileSummary, ProxyKind, StartFailure } from "../api/commands";
import { otherFolderProfile, otherFolderTitle } from "../shell/dataFolderText";
import { invalidateGame, qk, showActive, useGame, useGameSel, useGameStatus, useLaunchState, usePreStart, useProfiles, useRuntimeChanges } from "../api/hooks";
import { detectGames, useDetect, useEnsureProfile, useInstallPrompt, useKilnInstall } from "../shell/firstRun";
import { setNewLook, useNewLook } from "../shell/newLook";
import { ElapsedClock, clock, usePlayControl, type PlayControl } from "../shell/play";
import { kilnStat, playHero } from "../shell/playWord";
import { glimmerProps } from "../ui/motion";
import { hearthPlayProps, type KilnArchHandle } from "../ui/KilnArch";
import { RuntimeFailure } from "../shell/RuntimeFailure";
import { halfInstalled } from "../shell/runtimeFiles";
import { updateGame } from "../shell/runtimeChange";
import { applyKey, autoTried, gameBehind, type GameBehind } from "../shell/updateApply";
import { isDefaultProfile, useMods } from "../shell/useMods";
import { checkNow, countAvailableUpdates, useModUpdates } from "../shell/modUpdates";
import { useModInstall } from "../modInstall";
import { useDoctorAttention } from "../shell/doctorAttention";
import { healthIssues, issueLine, lastBootText, type HealthIssue, type HealthRow } from "../shell/modHealth";
import { savesSwap, swapQuestion, swapResult, type SavesSwap } from "../shell/profileSwap";
import { notifyLibraryChanged } from "../shell/libraryChanged";
import { notifyActivation } from "../shell/notices";
import type { Heat } from "../shell/Stage";
import { MainList } from "./mods/MainList";
import { StartProgress } from "../shell/StartPanel";
import { ForgeHearth } from "../shell/ForgeHearth";
import { PlayWidgets } from "../shell/PlayWidgets";
import { preStartLine } from "../shell/startProgress";
import { buildLine, buildTip, currentBuild } from "../shell/gameBuild";
import { channelNotice } from "../api/channel";
import { useUpdate } from "../api/update";
import { rich, t, useT } from "../i18n";
import { ArchText, Banner, Button, Field, KeyValue, KilnArch, Menu, Modal, PathPicker, PlayGlyph, StepTrack, TaskProgress, errorText, toast, type MenuItem } from "../ui";
import { BuildPackNote, StartModal, UnknownBuild, useStartSetup, useStartWord } from "../components/GameStart";
import { PlayMemoryNote, PlayMemoryStat } from "../components/MemoryNotice";
import { PreferSystem32Notice, clearPreferSystem32Dismissed } from "../components/PreferSystem32Banner";
import { NewLookWelcome } from "../components/NewLookWelcome";
import { WithoutModsNote, withoutModsLines } from "../components/WithoutModsNote";
import { OverlayAnyway, overlayAsideTools, overlayFrameGen } from "../components/OverlayAnyway";
import { SendToSupport } from "../community/parts";
import { crashLine, useCrash, useCrashNotice } from "../community/crash";
import { ShareDock } from "../crucible/Share";
import { CrucibleUpdateBanner } from "../crucible/Update";
import { useCrucibleOn } from "../crucible/state";

/** Windows (WebView2): path examples in Windows form. */
const WIN = /Windows/i.test(navigator.userAgent);

type OfferProps = { gameId: string; lastServer: LastServer; open: boolean; onClose: () => void };
const offerSlot = import.meta.glob<{ default: ComponentType<OfferProps> }>("./servers/ModpackOffer.tsx");
const ModpackOffer = offerSlot["./servers/ModpackOffer.tsx"] ? lazy(offerSlot["./servers/ModpackOffer.tsx"]) : null;

export default function PlayPage() {
  const t = useT();
  const ctl = usePlayControl();
  const { games, loading, error } = useGame();
  // a custom folder just added: its start dialog lives here, so it stays when the page turns from "no game" to Play
  const [added, setAdded] = useState<GameInstall | null>(null);
  const dialog = added && <StartModal game={added} added open onClose={() => setAdded(null)} />;
  if (loading) return <section className="k-hero" aria-label={t("play.label")} aria-busy />;
  if (!ctl.game) return <><NoGame error={error} hasOther={games.length > 0} onAdded={setAdded} />{dialog}</>;
  return <><PlayFor game={ctl.game} ctl={ctl} onAdded={setAdded} />{dialog}</>;
}

/** No client known: the launcher is looking by itself (once per start), or found nothing: Add a folder, Look again. */
function NoGame({ error, hasOther, onAdded }: { error: unknown; hasOther: boolean; onAdded: (g: GameInstall) => void }) {
  const t = useT();
  const qc = useQueryClient();
  const newLook = useNewLook();
  const [adding, setAdding] = useState(false);
  const { busy, tried } = useDetect();
  const looking = busy || (!tried && !error);
  const kicker = looking ? t("play.noGame.firstStart") : hasOther ? t("play.noGame.noClient") : t("play.noGame.notFound");
  const msg = error ? errorText(error) : looking ? t("play.noGame.looking") : t("play.noGame.notFoundText");
  if (newLook) {
    return (
      <>
        <div className="k-d6-shell">
          <div className="k-d6-grid setup">
            <section className="k-d6-card k-d6-command" aria-label={t("play.label")}>
              <div className="k-d6-hero">
                <KilnArch heat="unlit" />
                {/* (33.12 owner review) the hearth is the picture; the game's name stays for screen readers */}
                <h1 className="k-sr-only">Enshrouded</h1>
              </div>
              <p className="k-d6-setup-status" role="status">{msg}</p>
              {!looking && (
                <>
                  <div className="k-d6-launch">
                    <button type="button" className="k-d6-play" onClick={() => setAdding(true)} {...glimmerProps(true)}>
                      <span className="k-forge-sheen" aria-hidden />
                      <FolderPlus size={20} className="k-d6-play-icon" aria-hidden />
                      <span className="k-d6-play-label">{t("play.noGame.addFolder")}</span>
                    </button>
                  </div>
                  <Button variant="ghost" onClick={() => void detectGames(qc)}>{t("play.noGame.lookAgain")}</Button>
                </>
              )}
            </section>
          </div>
        </div>
        <AddGameModal open={adding} onClose={() => setAdding(false)} onAdded={onAdded} />
      </>
    );
  }
  return (
    <>
      <section className="k-hero" aria-label={t("play.label")}>
        <div className="k-hero-kicker">{kicker}</div>
        <h1 className="k-hero-name"><span className="k-title static">Enshrouded</span></h1>
        <div className="k-hero-state">
          <p className="k-hero-say" role="status">{msg}</p>
          {!looking && (
            <div className="k-hero-once">
              <button type="button" className="k-link" onClick={() => setAdding(true)}>{t("play.noGame.addFolder")}</button>
              <button type="button" className="k-link" onClick={() => void detectGames(qc)}>{t("play.noGame.lookAgain")}</button>
              <button type="button" className="k-look-pill" data-testid="try-new-look" onClick={() => void setNewLook(qc, true)}>
                <Sparkles aria-hidden /><span>{t("newLook.tryButton")}</span>
              </button>
            </div>
          )}
        </div>
      </section>
      <AddGameModal open={adding} onClose={() => setAdding(false)} onAdded={onAdded} />
    </>
  );
}

/** Add a game folder: any folder with enshrouded.exe, in a Steam library or not. A folder no Steam library knows is a
 *  custom install: right after adding it, the start dialog shows (Kiln starts it directly by default). */
function AddGameModal({ open, onClose, onAdded }: { open: boolean; onClose: () => void; onAdded: (g: GameInstall) => void }) {
  const t = useT();
  const qc = useQueryClient();
  const setGameId = useGameSel((s) => s.setGameId);
  const [path, setPath] = useState("");
  const add = useMutation({
    mutationFn: () => api.gameAdd(path.trim()),
    onSuccess: (g) => {
      qc.invalidateQueries({ queryKey: qk.games });
      setGameId(g.id);
      const isCustom = g.kind === "client" && g.source === "manual" && !g.library;
      toast.ok(isCustom ? t("play.addGame.addedCustom") : t("play.addGame.added"));
      setPath("");
      onClose();
      if (isCustom) onAdded(g);
    },
    onError: (e) => toast.error(e),
  });
  return (
    <Modal open={open} onClose={onClose} title={t("play.addGame.title")}
      footer={<><Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button><Button variant="primary" disabled={!path.trim()} loading={add.isPending} onClick={() => add.mutate()}>{t("common.add")}</Button></>}>
      <Field label={t("play.addGame.folder")} hint={t("play.addGame.folderHint")} htmlFor="add-game">
        <PathPicker id="add-game" value={path} onChange={setPath} directory placeholder={WIN ? "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Enshrouded" : "~/…/steamapps/common/Enshrouded"} />
      </Field>
    </Modal>
  );
}

/** The proxy DLL's owner in words: product names as they are, the launcher's own words translated. */
function proxyName(kind: ProxyKind): string | undefined {
  switch (kind) {
    case "kiln": return t("play.proxy.kiln");
    case "none": return t("play.proxy.none");
    case "emf": return t("play.proxy.emf");
    case "unknown": return t("play.proxy.unknown");
    case "notdll": return t("play.proxy.notdll");
    case "chainloader": return t("play.proxy.chainloader");
    case "nativefolders": return t("play.proxy.nativefolders");
    default: return PROXY_PRODUCT[kind];
  }
}
const PROXY_PRODUCT: Partial<Record<ProxyKind, string>> = {
  shroudforge: "ShroudForge",
  eml: "EML", flame: "Flame (Creative Mode)", shroudlink: "shroudlink", modloaderproxy: "ModLoader Proxy",
  ultimateasiloader: "Ultimate ASI Loader", aldrich: "Aldrich Mod Menu",
  set: "Shrouded Engine Tweaks", enshwick: "Enshwick", greeneye: "Greeneye Loader", shroudtopia: "Shroudtopia",
  ember: "Ember", dllmod: "Enshrouded ModLoader", livemap: "Live Map", sharedxp: "Shared XP", reshade: "ReShade", optiscaler: "OptiScaler",
  embervaletoolkit: "Embervale Toolkit",
};

function PlayFor({ game, ctl, onAdded }: { game: GameInstall; ctl: PlayControl; onAdded: (g: GameInstall) => void }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  // the hearth's handle: Play's hover, press and launch click drive it without re-rendering the page
  const archRef = useRef<KilnArchHandle>(null);
  const status = useGameStatus(game.id);
  const state = useLaunchState(game.id);
  const profiles = useProfiles();
  const mods = useMods(game, { companionOffMode: "inline" });
  useEnsureProfile(game);
  useEffect(() => {
    if (!ctl.preferSystem32) clearPreferSystem32Dismissed(game.id);
  }, [game.id, ctl.preferSystem32]);
  // Pushed immediately on kiln://last-server (hooks.ts) and refetched on focus; no 15s polling needed.
  const pending = useQuery({ queryKey: qk.pending(game.id), queryFn: () => api.modpackPending(game.id) });
  const [vanillaOpen, setVanillaOpen] = useState(false);
  const [offerOpen, setOfferOpen] = useState(false);
  const [adding, setAdding] = useState(false);
  const [startOpen, setStartOpen] = useState(false);
  const startWord = useStartWord();
  const s = status.data;
  const direct = s?.start === "direct";
  const v = ctl.view;
  const run = featureRead(state);
  const install = featureRead(status);
  const boot = state.data?.boot ?? null;
  // The historical Last boot can still show the cached record. Live warnings and counts need a successful read.
  const fresh = !!run.data?.boot && !run.data.stale;
  // what kiln-eml does before the game's window exists (fingerprinting the game's data files): said instead of "Waiting"
  const prep = usePreStart(game.id, (ctl.starting || ctl.running) && !fresh).data ?? null;
  const list = profiles.data ?? [];
  const cur = mods.summary;
  const rt = s?.runtime;
  const detect = useMutation({ mutationFn: api.gameDetect, onSuccess: (g) => { qc.setQueryData(qk.games, g); toast.ok(t("play.detected", { count: g.filter((x) => x.kind === "client").length })); }, onError: (e) => toast.error(e) });
  const { games } = useGame();
  const setGameId = useGameSel((x) => x.setGameId);
  const clients = games.filter((g) => g.kind === "client");
  const kilnInstall = useKilnInstall(game);
  const installTask = kilnInstall.installing ? kilnInstall.change?.taskId ?? null : null;
  const askInstall = () => (kilnInstall.shroudforge ? nav("/runtime") : useInstallPrompt.getState().show());

  // the live sentence: every kind counts
  let say: string;
  if (!s) say = status.error ? errorText(status.error) : t("play.say.checking");
  else if (!rt?.installed) say = kilnInstall.installing ? t("play.say.installing") : rt?.proxy?.kind === "shroudforge" ? t("play.say.shroudforge") : t("play.say.notInstalled");
  else if (!mods.profileId && !list.length) say = profiles.isLoading ? t("play.say.checking") : t("play.say.gettingReady");
  else if (!mods.profileId) say = t("play.say.noProfile");
  else if (mods.error) say = t("play.say.unreadable", { error: errorText(mods.error) });
  else if (mods.loading) say = t("play.say.reading");
  else if (!mods.rows.length) say = t("play.say.noMods");
  else say = mods.count.text;
  const kiln = rt?.receipt?.runtime.version ?? boot?.kiln ?? null;
  const on = mods.count.on;
  const newLook = useNewLook();
  const launchVersion = (newLook ? kiln?.split("+")[0] : kiln) ?? "";
  // a start the runtime ended in safe idle or could not go on with says so, boot.json or not (progress.json's `why`)
  const safeIdle = (why: string | null | undefined) => (why != null ? t("play.run.safeIdle", { why }) : t("play.run.safeIdleOff"));
  const runLine = v.word === "noWord" ? v.detail ?? "" : prep && !fresh ? preStartLine(prep)
    : v.word === "kilnStopped" ? (ctl.lastTimeline?.why != null ? t("play.run.stopped", { why: ctl.lastTimeline.why }) : t("play.run.stoppedSeeLog"))
    : v.word === "safeIdle" && !fresh ? safeIdle(ctl.lastTimeline?.why) : v.phase === "vanilla" ? t("play.run.vanilla") : ctl.preferSystem32 ? t("play.run.kilnMissingPreferSystem32") : ctl.kilnMissing ? (direct ? t("play.run.kilnMissingDirect") : t("play.run.kilnMissing")) : !fresh ? t("play.run.noBootRecord") : boot?.profile?.mode === "no-mods" ? t("play.run.noMods", { version: newLook ? launchVersion : String(boot?.kiln) })
    : v.word === "safeIdle" ? safeIdle(boot?.safeIdle ?? ctl.lastTimeline?.why) : mods.profile ? t("play.run.withMods", { version: launchVersion, count: on }) : t("play.run.with", { version: launchVersion });
  const stages = [{ id: "steam", label: direct ? t("play.stage.start") : "Steam" }, { id: "game", label: t("play.stage.game") }, { id: "kiln", label: "Kiln" }, { id: "mods", label: t("play.stage.mods") }];
  const starting = ctl.starting;
  const stageAt = !ctl.running ? 0 : !fresh ? 1 : 3;
  // the last boot, running or not: boot.json plus what the same run wrote after it (mods.json, native.json)
  const problems = bootProblems(state.data, mods.rows);
  const lastBoot = boot ? boot.bootMs ? t("play.lastBoot.time", { seconds: (boot.bootMs / 1000).toFixed(1), problems: problems.text }) : t("play.lastBoot.done", { problems: problems.text }) : t("play.lastBoot.notYet");
  const change = useRuntimeChanges((x) => x.last[game.id]);
  // the build date tells two dev builds apart; an update that is ready or failed is said next to it
  const kilnNote = change?.state === "failed" ? { text: t("play.kilnNote.failed"), tone: "err", title: t("play.kilnNote.failedTip", { what: change.what, error: change.error?.message ?? "" }) }
    : rt?.switchBack ? { text: t("play.kilnNote.beta"), tone: "warn", title: t("play.kilnNote.betaTip", { version: rt.switchBack.to }) }
    : rt?.upgradeAvailable ? { text: t("play.kilnNote.ready"), tone: "warn", title: t("play.kilnNote.readyTip", { version: rt.upgradeAvailable }) } : null;
  // (0.2.0-dev.32.7) the build as Steam says it now and Kiln's check of the exe as it is now (the banner's), not the
  // install record's build id and the last boot's word: both stale after a game update (shell/gameBuild.ts)
  const cb = currentBuild(game, install.data);
  const build = buildLine(cb, "play") ?? t("play.buildUnknown");
  // only a profile other than the default is named on the main screen in Classic; New Look always surfaces a profile pill
  const other = rt?.installed && cur && !isDefaultProfile(cur) ? cur : null;
  const showList = !!rt?.installed && (!!mods.profileId || list.length > 0);
  const crucible = useCrucibleOn();
  const modUpdates = useModUpdates();
  const [checkingUpdates, setCheckingUpdates] = useState(false);

  // a load from the segments: `swap` says what it does to the saves (asked about first: ProfileSegments), and the
  // notice after it says what moved and that Kiln backed the outgoing saves up first (33.12 O4)
  const loadProfile = useMutation({
    mutationFn: ({ id }: { id: string; swap: SavesSwap; previous: string | null }) => api.profileActivate(id, game.id),
    onMutate: ({ id }) => showActive(qc, game.id, id),
    onSuccess: (r, { id, swap, previous }) => {
      qc.setQueryData(qk.active(game.id), r);
      invalidateGame(qc, game.id);
      const pName = list.find((p) => p.id === id)?.name ?? id;
      if (swap) {
        void qc.invalidateQueries({ queryKey: qk.backups(game.id) });
        void qc.invalidateQueries({ queryKey: qk.profileSaves(game.id) });
      }
      toast.ok(
        t("profilesSettings.loadedToast", { name: pName }),
        swap ? swapResult(t, swap, pName, previous)
          : s?.start === "direct" ? t("profilesSettings.loadedDetailDirect") : t("profilesSettings.loadedDetail"),
      );
      notifyActivation(r);
    },
    onError: (e, vars, undo) => {
      undo?.();
      if (!notifyLibraryChanged(qc, e, () => loadProfile.mutate(vars))) toast.error(e);
    },
  });

  const visibleProfiles = useMemo(() => {
    if (list.length <= 3) return list;
    const activeIdx = list.findIndex((p) => p.id === mods.profileId);
    if (activeIdx < 0 || activeIdx < 3) return list.slice(0, 3);
    return [list[0], list[1], list[activeIdx]];
  }, [list, mods.profileId]);

  const installs = useModInstall(game, mods);
  // what the list offers: this count opens the list filtered to those
  const updateCount = useMemo(() => newLook ? countAvailableUpdates(mods.rows, modUpdates.data, installs?.offered) : 0,
    [newLook, modUpdates.data, mods.rows, installs]);
  const doctorFindings = useDoctorAttention(newLook ? game.id : null);
  const buildView = rt?.installed ? {
    ...partialMode(fresh ? boot : null, fresh ? run.data?.capabilities : null, install.data?.build),
    readError: run.error && install.error && run.error !== install.error
      ? `${run.error} · ${install.error}` : run.error ?? install.error,
  } : null;

  if (newLook) {
    // (33.17, HTR) `card`: the Play card alone, centred (Kiln not in the game, or the game's status not read yet); `setup`:
    // the status says Kiln is not in the game. While it loads, Play says Checking…, disabled: never Install Kiln
    // (shell/playWord.ts)
    const hero = playHero({ known: !!s, failed: !!status.error, installed: !!rt?.installed, running: ctl.running, starting,
      timeline: !!ctl.timeline, updating: v.phase === "updating", installing: kilnInstall.installing });
    const { card, setup } = hero;
    // the action follows the word: Install Kiln installs; "Updating" (Steam updates the game) and "Installing" do nothing
    const primaryAction = hero.word === "install" ? askInstall
      : ctl.canPlay ? () => ctl.play("profile") : null;
    // the Kiln row beside Play (shown during a start too, maybe before the status is read): never "Not installed" then
    const stat = kilnStat({ known: !!s, failed: !!status.error, installed: !!rt?.installed });
    const primaryLabel = {
      updating: t("shell.gameState.updating"),
      installing: t("shell.appShell.installing"),
      install: t("play.installKiln"),
      starting: t("shell.gameState.starting"),
      running: v.label,
      checking: t("play.checking"),
      play: t("nav.play"),
    }[hero.word];
    const isPlainPlay = !!rt?.installed && !ctl.running && !ctl.starting && v.phase !== "updating";
    const archHeat: Heat = !rt?.installed && !ctl.running
      ? "unlit"
      : v.phase === "updating" || kilnInstall.installing || ctl.applying
        ? "low"
        : ctl.starting
          ? "flare"
          : ctl.running
            ? (v.word === "safeIdle" ? "low" : "embers")
            : "idle";

    const launchMenuItems: MenuItem[] = [
      ...(rt?.installed && !ctl.running && !starting ? [
        { label: t("play.withoutMods"), disabled: !ctl.canPlay, title: withoutModsLines(t).join(" "), onSelect: () => ctl.play("no-mods") },
        { label: t("play.vanilla"), disabled: !ctl.canPlay, title: !ctl.canPlay ? v.label : undefined, onSelect: () => setVanillaOpen(true) },
      ] : []),
      ...(s?.start ? [{ label: t("play.startsVia", { how: startWord(s.start) }), sep: true, onSelect: () => setStartOpen(true) }] : []),
      { label: t("newLook.palette.openFolderAction"), sep: !s?.start, onSelect: () => void api.appOpenPath(game.path).catch((e) => toast.error(e)) },
      { label: t("play.detect"), disabled: detect.isPending, title: detect.isPending ? t("contextMenu.busy") : undefined, onSelect: () => detect.mutate() },
      { label: t("play.addGame.title"), onSelect: () => setAdding(true) },
      // the Profiles page (33.10's guided dialog, the same as its optional tab); Classic look lives in Tools and Settings
      { label: t("newLook.manageProfiles"), sep: true, onSelect: () => nav("/profiles") },
    ];

    const runtimeDotTone = !rt?.installed || kilnNote?.tone === "warn" ? "warn" : kilnNote?.tone === "err" ? "err" : "ok";
    // (kiln#344) the issues of the last start, else the mods that will not run (shell/modHealth.ts): the count, and
    // what Logs' Mod Health view lists
    const issues = problems.issues;
    const warnings = mods.preview.data?.warnings ?? [];
    const healthDotTone = issues.length ? "err" : warnings.length || updateCount ? "warn" : "ok";
    const healthTitle = problems.count ? lastBoot : issues.length ? issues.map(issueLine).join("\n") : warnings.join("\n") || undefined;
    // why another profile cannot load now (the pills' and the list's tooltip), null when it can
    const profileBlocked = !rt?.installed ? t("profilesSettings.installKiln") : starting || ctl.running ? t("profilesSettings.closeGame")
      : loadProfile.isPending ? t("contextMenu.busy") : null;
    const showBuildFeatures = !!buildView && (buildView.state !== "verified" || !!buildView.safeIdle || buildView.readError != null ||
      (buildView.off === null ? buildView.live : buildView.off.length > 0) || buildView.pending > 0 || buildView.notInVersion.length > 0);

    return (
      <>
        <div className="k-d6-shell">
          <div className="k-d6-banners">
            {/* "Kiln has a new look." once, for a player who never chose a look (renders nothing for anyone else) */}
            <NewLookWelcome />
            <StoppedStartNotice ctl={ctl} />
            <CrashSkipNotice target={{ game: game.id }} />
            <Banners game={game} ctl={ctl} pending={pending.data ?? null} onOffer={() => setOfferOpen(true)} boot={fresh ? boot : null}
              state={state.data} nameOf={(f) => mods.rows.find((r) => r.kind === f.source && r.id === f.id)?.name} />
            {crucible && rt?.installed && mods.profileId && <CrucibleUpdateBanner game={game} profileId={mods.profileId} />}
          </div>

          <div className={card ? "k-d6-grid setup" : "k-d6-grid"}>
            <section className="k-d6-card k-d6-command" aria-label={t("play.label")}>
              {/* (33.17, owner request) the widget slot over the arch: news, last played and the feed's cards
                  (shell/PlayWidgets.tsx; out of the hearth's flow, shown only where the arch leaves it room) */}
              <PlayWidgets gameId={game.id} />
              <div className="k-d6-hero">
                {clients.length > 1 && (
                  <div className="k-d6-install-pick">
                    <select className="k-kicker-select" aria-label={t("play.game")} value={game.id} onChange={(e) => setGameId(e.target.value)}>
                      {clients.map((g) => <option key={g.id} value={g.id}>{g.path.split(/[\\/]/).filter(Boolean).slice(-3).join("/")} · {sourceWord(g)}</option>)}
                    </select>
                  </div>
                )}
                {/* the hearth with Round 4's forge eggs (shell/ForgeHearth.tsx: E1's stoking, E7's season touches) */}
                <ForgeHearth archRef={archRef} heat={archHeat} />
                {/* (33.12 owner review) no wordmark over the arch: the player opened Kiln for this game. The name stays
                    for screen readers; the build is the status row's (below) */}
                <h1 className="k-sr-only" data-testid="game-build" title={buildTip(cb)}>Enshrouded</h1>
              </div>

              {card && !installTask && <p className="k-d6-setup-status" role="status">{say}</p>}
              {installTask && <div className="k-d6-inline-task"><TaskProgress taskId={installTask} cancel={false} /></div>}

              {starting && !ctl.timeline && (
                <div className="k-d6-live-status" role="status">
                  <p>{prep ? preStartLine(prep) : t("play.waiting")}</p>
                  <ol className="k-boot k-d6-boot" aria-label={t("play.bootStages")}>
                    {stages.map((stage, i) => (
                      <li key={stage.id} aria-current={i === stageAt ? "step" : undefined}>
                        <StepTrack step={i < stageAt ? 1 : i === stageAt ? 0 : -1} count={1} />
                        <span className="k-sc" style={{ color: i <= stageAt ? "var(--k-text-0)" : "var(--k-text-2)" }}>{stage.label}</span>
                      </li>
                    ))}
                  </ol>
                  {ctl.waitingForGame && <StopWaiting ctl={ctl} />}
                </div>
              )}

              {ctl.running && !starting && !ctl.timeline && (
                <div className="k-d6-live-status" role="status" title={v.detail ?? undefined}>
                  <p>{runLine}</p>
                  {rt?.installed && <span className="k-muted">{t("newLook.nextStart")}</span>}
                </div>
              )}

              <div className="k-d6-launch segmented" data-menu-row="">
                <button
                  type="button"
                  className={"k-d6-play" + (ctl.running ? " running" : "") + (ctl.starting ? " starting" : "") + (isPlainPlay ? " plain" : "")}
                  disabled={!primaryAction}
                  data-testid="newlook-play-btn"
                  onClick={() => {
                    // the hearth ignites in the click's own frame, before the launch's fire hold flushes (finite, 420 ms)
                    if (isPlainPlay && primaryAction) archRef.current?.ignite();
                    primaryAction?.();
                  }}
                  {...hearthPlayProps(archRef, !!primaryAction)}
                >
                  <span className="k-forge-sheen" aria-hidden />
                  {isPlainPlay && <PlayGlyph />}
                  <span className="k-d6-play-label">
                    {ctl.running && !starting && ctl.startedAt !== null
                      ? <>{v.label} · <ElapsedClock since={ctl.startedAt} /></>
                      : primaryLabel}
                  </span>
                </button>
                {/* (33.18, owner) ⋯ is the bar's right-hand segment, not a button beside it: the bar is the row's whole
                    width and its word stands on the arch's centre line (newLook.css .k-d6-launch-seg) */}
                <div className="k-d6-launch-seg">
                  <Menu
                    label={t("newLook.playOptions")}
                    icon={<MoreHorizontal aria-hidden />}
                    buttonClass="k-d6-launch-more"
                    items={launchMenuItems}
                  />
                </div>
              </div>

              {rt?.installed && !ctl.running && !starting && (
                <PlayMemoryNote gameId={game.id} profileId={mods.profileId ?? null} />
              )}

              {s?.otherFolderProfile ? (
                <Link className="k-d6-profiles-warn" to="/settings#profiles" title={otherFolderTitle(s.otherFolderProfile)}>
                  {otherFolderProfile()}
                </Link>
              ) : rt?.installed && visibleProfiles.length > 0 ? (
                <ProfileSegments shown={visibleProfiles} all={list} activeId={mods.profileId ?? null} blocked={profileBlocked}
                  onLoad={(p, swap) => loadProfile.mutate({ id: p.id, swap, previous: cur?.name ?? null })}
                  onManage={() => nav("/profiles")} />
              ) : rt?.installed && !mods.profileId && !profiles.isLoading && (
                <Link className="k-d6-profiles-warn" to="/profiles">
                  {t("play.noProfileLoaded")}
                </Link>
              )}

              {setup && <Button variant="ghost" disabled={!ctl.canPlay || kilnInstall.installing} onClick={() => setVanillaOpen(true)}>{t("play.playVanilla")}</Button>}
              {!card && <div className="k-d6-stats">
                <button
                  type="button"
                  className="k-d6-stat-btn"
                  title={kilnNote?.title ?? (kiln ? kilnLabel(kiln) : undefined)}
                  onClick={() => (stat === "missing" && !ctl.running ? askInstall() : nav("/runtime"))}
                >
                  <i className={`k-d6-dot ${runtimeDotTone}`} aria-hidden />
                  <span className="k-d6-stat-label">
                    {t("newLook.runtimeLabel")}
                    {kiln && <code className="k-mono k-d6-stat-ver" data-menu-copy={kiln}>{kiln.split("+")[0]}</code>}
                  </span>
                  <span className={`k-d6-stat-val k-tone-${runtimeDotTone}`}>
                    {stat === "checking" ? t("play.checking") : stat === "unread" ? "-" : stat === "missing" ? t("play.notInstalled")
                      : kilnNote ? kilnNote.text : t("newLook.runtimeReady")}
                  </span>
                </button>

                {/* (33.12 owner review) the build's features: one row here, its list in a popover, never a strip above */}
                {showBuildFeatures && <BuildFeatures key={game.id} view={buildView} compact />}

                <div className="k-d6-stat">
                  <i className={`k-d6-dot ${healthDotTone}`} aria-hidden />
                  <span className="k-d6-stat-label">{t("newLook.modHealth")}</span>
                  <span className="k-d6-stat-val k-d6-stat-health">
                    <button
                      type="button"
                      className={"k-d6-stat-inline k-d6-stat-clip" + (healthDotTone === "err" ? " err" : "")}
                      title={healthTitle}
                      aria-label={healthTitle}
                      // (kiln#344) its issues open Logs on them (Mod Health's view); without any, what Kiln Doctor found
                      // at its last scan opens Doctor (33.12)
                      onClick={() => nav(issues.length ? "/logs?show=health" : doctorFindings ? "/doctor" : warnings.length ? "/mods/order" : "/conflicts")}
                    >
                      {issues.length ? t("newLook.issuesCount", { count: issues.length })
                        : warnings.length ? t("newLook.warningsCount", { count: warnings.length })
                        : t("newLook.noIssues")}
                    </button>
                    <span className="k-d6-stat-sep" aria-hidden>·</span>
                    <button
                      type="button"
                      className={"k-d6-stat-inline" + (updateCount > 0 ? " hot" : "")}
                      data-testid="play-updates-stat"
                      disabled={checkingUpdates}
                      title={updateCount > 0 ? undefined : t("mods.list.checkUpdatesHint")}
                      onClick={() => {
                        // with updates offered: the list shows only those (its "Updates · N" filter); else a check
                        if (updateCount > 0) { nav("/?show=updates", { replace: true }); return; }
                        setCheckingUpdates(true);
                        void checkNow(qc).finally(() => setCheckingUpdates(false));
                      }}
                    >
                      {checkingUpdates ? t("mods.list.checking") : t("newLook.updatesCount", { count: updateCount })}
                    </button>
                  </span>
                </div>

                {crucible ? (
                  <ShareDock game={game} profileId={rt?.installed ? mods.profileId : null} profileName={cur?.name ?? mods.profileId ?? ""} variant="row" />
                ) : (
                  <button type="button" className="k-d6-stat-btn" title={game.path} onClick={() => void api.appOpenPath(game.path).catch((e) => toast.error(e))}>
                    <i className="k-d6-dot ok" aria-hidden />
                    <span className="k-d6-stat-label">{build}</span>
                    <span className="k-d6-stat-val k-d6-stat-gold">{t("common.open")} <ArrowRight size={14} aria-hidden /></span>
                  </button>
                )}

                {rt?.installed && <PlayMemoryStat gameId={game.id} profileId={mods.profileId ?? null} variant="d6" />}
              </div>}
            </section>

            {!card && <section className="k-d6-card k-d6-load" aria-label={t("newLook.modsTitle")}>
              {ctl.timeline ? (
                <div className="k-d6-start-pane">
                  <h2>{t("shell.gameState.starting")}</h2>
                  <StartProgress t={ctl.timeline} prep={prep} action={ctl.waitingForGame && <StopWaiting ctl={ctl} />} />
                </div>
              ) : showList ? (
                <MainList game={game} mods={mods} running={ctl.running} />
              ) : (
                <div className="k-d6-empty-pane">
                  <div className="k-d6-empty-in">
                    <h2>{t("newLook.modsTitle")}</h2>
                    <p>{say}</p>
                  </div>
                </div>
              )}
            </section>}
          </div>
        </div>

        <VanillaOnceModal open={vanillaOpen} onClose={() => setVanillaOpen(false)} onPlay={() => { setVanillaOpen(false); ctl.play("vanilla"); }} />
        <AddGameModal open={adding} onClose={() => setAdding(false)} onAdded={onAdded} />
        <StartModal game={game} open={startOpen} onClose={() => setStartOpen(false)} />
        {pending.data && offerOpen && (ModpackOffer ? (
          <Suspense fallback={null}><ModpackOffer gameId={game.id} lastServer={pending.data} open={offerOpen} onClose={() => setOfferOpen(false)} /></Suspense>
        ) : (
          <Modal open onClose={() => setOfferOpen(false)} title={t("play.modpack.title")} footer={<Button onClick={() => setOfferOpen(false)}>{t("common.close")}</Button>}>
            <KeyValue rows={[[t("play.modpack.server"), pending.data.server.name ?? pending.data.server.id], [t("play.modpack.missing"), pending.data.missing.join(", ") || "-"], [t("play.modpack.url"), <span className="k-mono">{pending.data.modpack?.url}</span>]]} />
            <span className="k-hint">{t("play.modpack.notAvailable")}</span>
          </Modal>
        ))}
      </>
    );
  }

  return (
    <>
      <section className={"k-hero" + (showList ? " with-mods" : "")} aria-label={t("play.label")}>
        <div className="k-hero-kicker">
          <span data-testid="game-build" title={buildTip(cb)}>Enshrouded · {build}</span>
          {clients.length > 1 && (
            <select className="k-kicker-select" aria-label={t("play.game")} value={game.id} onChange={(e) => setGameId(e.target.value)}>
              {clients.map((g) => <option key={g.id} value={g.id}>{g.path.split(/[\\/]/).filter(Boolean).slice(-3).join("/")} · {sourceWord(g)}</option>)}
            </select>
          )}
          {s?.otherFolderProfile ? (
            <Link className="k-link k-hero-profile k-tone-warn" to="/settings#profiles" title={otherFolderTitle(s.otherFolderProfile)}>{otherFolderProfile()}</Link>
          ) : other ? (
            <Link className="k-link k-hero-profile" to="/settings#profiles" title={t("play.profileTip")}>{t("play.profile", { name: other.name })}</Link>
          ) : rt?.installed && !mods.profileId && list.length > 0 && !profiles.isLoading && (
            <Link className="k-link k-hero-profile" to="/settings#profiles">{t("play.noProfileLoaded")}</Link>
          )}
        </div>
        <StoppedStartNotice ctl={ctl} />
        <CrashSkipNotice target={{ game: game.id }} />
        <Banners game={game} ctl={ctl} pending={pending.data ?? null} onOffer={() => setOfferOpen(true)} boot={fresh ? boot : null}
          state={state.data} nameOf={(f) => mods.rows.find((r) => r.kind === f.source && r.id === f.id)?.name} />
        {crucible && rt?.installed && mods.profileId && <CrucibleUpdateBanner game={game} profileId={mods.profileId} />}
        <h1 className="k-hero-name"><span className="k-title static">Enshrouded</span></h1>
        {ctl.timeline ? (
          <div className="k-hero-state k-hero-start" key="progress">
            <StartProgress t={ctl.timeline} prep={prep} action={ctl.waitingForGame && <StopWaiting ctl={ctl} />} />
          </div>
        ) : starting ? (
          <div className="k-hero-state" key="start">
            <p className="k-hero-say" role="status">{prep ? preStartLine(prep) : t("play.waiting")}</p>
            <ol className="k-boot" aria-label={t("play.bootStages")}>
              {stages.map((stage, i) => (
                <li key={stage.id} aria-current={i === stageAt ? "step" : undefined}>
                  <StepTrack step={i < stageAt ? 1 : i === stageAt ? 0 : -1} count={1} />
                  <span className="k-sc" style={{ color: i <= stageAt ? "var(--k-text-0)" : "var(--k-text-2)" }}>{stage.label}</span>
                </li>
              ))}
            </ol>
            {ctl.waitingForGame && <div className="k-hero-stop"><StopWaiting ctl={ctl} /></div>}
          </div>
        ) : ctl.running ? (
          <div className="k-hero-state" key="run">
            <p className="k-hero-say">{runLine}</p>
            {ctl.startedAt !== null && <span className="k-muted"><ElapsedClock since={ctl.startedAt} format={(sec) =>
              v.detail && !(v.detailKiln ?? v.detail.startsWith("Kiln"))
                ? t("play.startedAgoDetail", { time: clock(sec), detail: v.detail })
                : t("play.startedAgo", { time: clock(sec) })
            } /></span>}
          </div>
        ) : (
          <div className="k-hero-state" key="stop">
            <p className="k-hero-say">{say}</p>
            {rt?.installed ? (
              <div className="k-hero-once">
                <span className="k-sc k-muted" style={{ fontSize: 17 }}>{t("play.justOnce")}</span>
                <button type="button" className="k-link" disabled={!ctl.canPlay} title={!ctl.canPlay ? v.label : undefined} onClick={() => setVanillaOpen(true)}>{t("play.vanilla")}</button>
                <button type="button" className="k-link" disabled={!ctl.canPlay} title={withoutModsLines(t).join(" ")} onClick={() => ctl.play("no-mods")}>{t("play.withoutMods")}</button>
              </div>
            ) : installTask ? (
              <div className="k-hero-task"><TaskProgress taskId={installTask} cancel={false} /></div>
            ) : s && (
              <div className="k-hero-once">
                <button type="button" className="k-link" disabled={!ctl.canPlay || kilnInstall.installing} onClick={askInstall}>{t("play.installKiln")}</button>
                <button type="button" className="k-link" disabled={!ctl.canPlay} title={!ctl.canPlay ? v.label : undefined} onClick={() => setVanillaOpen(true)}>{t("play.playVanilla")}</button>
              </div>
            )}
          </div>
        )}
        {buildView && <BuildFeatures key={game.id} view={buildView} />}
        {rt?.installed && !ctl.running && !starting && (
          <div style={{ width: "100%", maxWidth: 680 }}>
            <PlayMemoryNote gameId={game.id} profileId={mods.profileId ?? null} />
          </div>
        )}
        {showList && !ctl.timeline && <MainList game={game} mods={mods} running={ctl.running} />}
        <dl className="k-hero-facts">
          <div>
            <dt>Kiln{kilnNote && <> · <button type="button" className={`k-link k-tone-${kilnNote.tone}`} title={kilnNote.title} onClick={() => nav("/runtime")}>{kilnNote.text}</button></>}</dt>
            {/* (33.17) not "Not installed" while the game's status loads (or could not be read): not known yet */}
            <dd data-menu-copy={kiln ?? undefined} title={kiln ?? undefined}>{kiln ? kilnLabel(kiln) : s ? t("play.notInstalled") : status.error ? "-" : t("play.checking")}</dd>
          </div>
          <div><dt>{t("play.proxyLabel")}</dt><dd>{rt?.proxy ? proxyName(rt.proxy.kind) ?? rt.proxy.kind : "-"}</dd></div>
          <div><dt>{t("play.runsOn")}</dt><dd>{platform(game)}</dd></div>
          <div><dt>{t("play.lastBootLabel")}</dt><dd>{boot && problems.count ? (
            <button type="button" className="k-link" style={{ color: "var(--k-err)" }} title={problems.detail} aria-label={t("play.lastBootOpen", { text: lastBoot })} onClick={() => nav("/logs?show=health")}>{lastBoot}</button>
          ) : <span title={lastBoot}>{lastBoot}</span>}</dd></div>
        </dl>
        {rt?.installed && <PlayMemoryStat gameId={game.id} profileId={mods.profileId ?? null} variant="classic" />}
      </section>
      {crucible && <ShareDock game={game} profileId={rt?.installed ? mods.profileId : null} profileName={cur?.name ?? mods.profileId ?? ""} />}

      <div className="k-foot">
        <span className="k-mono" title={game.path}>{shortPath(game.path)}</span>
        <button type="button" className="k-link" onClick={() => api.appOpenPath(game.path).catch((e) => toast.error(e))}>{t("common.open")}</button>
        <button type="button" className="k-link" disabled={detect.isPending} onClick={() => detect.mutate()}>{t("play.detect")}</button>
        <button type="button" className="k-link" onClick={() => setAdding(true)} title={t("play.addGame.title")}>{t("common.add")}</button>
        {s?.start && (
          <button type="button" className="k-link" data-testid="start-mode" onClick={() => setStartOpen(true)}
            title={direct ? t("gameStart.directHint") : t("gameStart.steamHint")}>{t("play.startsVia", { how: startWord(s.start) })}</button>
        )}
        <button type="button" className="k-look-pill" data-testid="try-new-look" onClick={() => void setNewLook(qc, true)}>
          <Sparkles aria-hidden /><span>{t("newLook.tryButton")}</span>
        </button>
      </div>

      <VanillaOnceModal open={vanillaOpen} onClose={() => setVanillaOpen(false)} onPlay={() => { setVanillaOpen(false); ctl.play("vanilla"); }} />
      <AddGameModal open={adding} onClose={() => setAdding(false)} onAdded={onAdded} />
      <StartModal game={game} open={startOpen} onClose={() => setStartOpen(false)} />
      {pending.data && offerOpen && (ModpackOffer ? (
        <Suspense fallback={null}><ModpackOffer gameId={game.id} lastServer={pending.data} open={offerOpen} onClose={() => setOfferOpen(false)} /></Suspense>
      ) : (
        <Modal open onClose={() => setOfferOpen(false)} title={t("play.modpack.title")} footer={<Button onClick={() => setOfferOpen(false)}>{t("common.close")}</Button>}>
          <KeyValue rows={[[t("play.modpack.server"), pending.data.server.name ?? pending.data.server.id], [t("play.modpack.missing"), pending.data.missing.join(", ") || "-"], [t("play.modpack.url"), <span className="k-mono">{pending.data.modpack?.url}</span>]]} />
          <span className="k-hint">{t("play.modpack.notAvailable")}</span>
        </Modal>
      ))}
    </>
  );
}

/** (33.12 R12/O4) Hearth Dusk's profile segments: a radio group (the arrow keys, Home and End move between them; Enter
 *  or Space loads one), "All profiles" for the rest and Manage profiles. A load that swaps worlds and characters (a
 *  profile with its own saves, or back to the shared ones) asks once, right here, before it runs: the backend backs the
 *  outgoing saves up first, and the notice after it says what moved (HadToRegister 12-16). */
function ProfileSegments({ shown, all, activeId, blocked, onLoad, onManage }: {
  shown: ProfileSummary[]; all: ProfileSummary[]; activeId: string | null; blocked: string | null;
  onLoad: (p: ProfileSummary, swap: SavesSwap) => void; onManage: () => void;
}) {
  const t = useT();
  const [ask, setAsk] = useState<{ p: ProfileSummary; swap: Exclude<SavesSwap, null> } | null>(null);
  const group = useRef<HTMLDivElement>(null);
  const askEl = useRef<HTMLDivElement>(null);
  const titleId = useId(), textId = useId();
  const current = all.find((p) => p.id === activeId) ?? null;
  const pick = (p: ProfileSummary) => {
    if (p.id === activeId || blocked) return;
    const swap = savesSwap(p, current);
    if (swap) setAsk({ p, swap });
    else onLoad(p, null);
  };
  useEffect(() => { if (ask) askEl.current?.querySelector<HTMLButtonElement>("[data-ask-load]")?.focus(); }, [ask]);
  // the game started meanwhile, or another load runs: the question goes
  useEffect(() => { if (blocked) setAsk(null); }, [blocked]);
  const backTo = (id: string) => requestAnimationFrame(() => {
    const seg = [...(group.current?.querySelectorAll<HTMLElement>("[data-profile-id]") ?? [])].find((b) => b.dataset.profileId === id);
    (seg ?? group.current?.querySelector<HTMLElement>(".k-d6-profile-seg.on") ?? group.current?.parentElement?.querySelector<HTMLElement>(".k-d6-profile-more"))?.focus();
  });
  const cancel = () => { if (!ask) return; const id = ask.p.id; setAsk(null); backTo(id); };
  const onKey = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    if (e.altKey || e.ctrlKey || e.metaKey || !["ArrowRight", "ArrowLeft", "ArrowDown", "ArrowUp", "Home", "End"].includes(e.key)) return;
    const segs = [...(group.current?.querySelectorAll<HTMLButtonElement>("button.k-d6-profile-seg:not(:disabled)") ?? [])];
    const at = segs.indexOf(document.activeElement as HTMLButtonElement);
    if (at < 0) return;
    e.preventDefault();
    const next = e.key === "Home" ? 0 : e.key === "End" ? segs.length - 1
      : (at + (e.key === "ArrowRight" || e.key === "ArrowDown" ? 1 : -1) + segs.length) % segs.length;
    segs[next]?.focus();
  };
  const activeShown = shown.some((p) => p.id === activeId);
  return (
    <>
      <div className="k-d6-profiles" data-menu-row="">
        <div ref={group} className="k-d6-profiles-radios" role="radiogroup" aria-label={t("profilesSettings.title")} onKeyDown={onKey}>
        {shown.map((p, i) => {
          const active = p.id === activeId;
          return (
            <button
              key={p.id}
              type="button"
              role="radio"
              aria-checked={active}
              data-profile-id={p.id}
              tabIndex={active || (!activeShown && i === 0) ? 0 : -1}
              className={"k-d6-profile-seg" + (active ? " on" : "")}
              disabled={!active && !!blocked}
              title={!active && blocked ? blocked : p.isolatedSaves ? `${p.name} · ${t("profilesSettings.ownSaves")}` : p.name}
              onClick={() => pick(p)}
            >
              <span>{p.name}</span>
            </button>
          );
        })}
        </div>
        {all.length > 3 && (
          <Menu
            label={t("newLook.allProfiles")}
            icon={<ChevronDown size={14} aria-hidden />}
            buttonClass="k-d6-profile-more"
            items={[
              ...all.map((p): MenuItem => ({ label: p.name, disabled: p.id === activeId || !!blocked, title: p.id === activeId ? t("contextMenu.loaded") : blocked ?? undefined, onSelect: () => pick(p) })),
              { label: t("newLook.manageProfiles"), sep: true, onSelect: onManage },
            ]}
          />
        )}
      </div>
      {ask && (
        <div ref={askEl} className="k-d6-profile-ask" role="alertdialog" aria-modal="false" aria-labelledby={titleId} aria-describedby={textId}
          data-testid="profile-swap-ask" onKeyDown={(e) => { if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); cancel(); } }}>
          <strong id={titleId}>{t("newLook.profiles.askTitle", { name: ask.p.name })}</strong>
          <p id={textId}>{swapQuestion(t, ask.swap, current?.name ?? null)}</p>
          <div className="k-d6-profile-ask-acts">
            <Button size="s" variant="primary" data-ask-load="" onClick={() => { const a = ask; setAsk(null); onLoad(a.p, a.swap); }}>
              {t("profilesSettings.load")}
            </Button>
            <Button size="s" variant="ghost" onClick={cancel}>{t("common.cancel")}</Button>
          </div>
        </div>
      )}
    </>
  );
}

/** (29.18) While Play waits for a game Steam has not started (a launch cancelled in Steam): Play again at once, and the
 *  launcher forgets the start (PlayControl.stopWaiting). Never shown once the game runs. */
function StopWaiting({ ctl }: { ctl: PlayControl }) {
  const t = useT();
  return <button type="button" className="k-link" title={t("shell.play.stopWaitingTip")} onClick={ctl.stopWaiting}>{t("shell.play.stopWaiting")}</button>;
}

/** Refusal, Kiln did not start, the Steam launch option, Steam updating, safe idle, mods that did not start: flat strips
 *  above the name. */
function Banners({ game, ctl, pending, onOffer, boot, state, nameOf }: { game: GameInstall; ctl: PlayControl; pending: LastServer | null; onOffer: () => void; boot: api.BootJson | null;
  state: BootState | undefined; nameOf: (f: StartFailure) => string | null | undefined }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const status = useGameStatus(game.id);
  const change = useRuntimeChanges((x) => x.last[game.id]);
  const update = useUpdate();
  const s = status.data;
  const direct = s?.start === "direct";
  const setup = useStartSetup(game.id, direct);
  // (0.2.0-dev.32.9) the mods that did not start at the last start, while it runs and after it ends (shell/startFailures.ts)
  const dismissedStart = useDismissedStart(game.id);
  const modStartKey = startKey(game.id, state);
  const modsFailed = noticeFailures(state, { starting: ctl.starting, running: ctl.running, dismissed: dismissedStart, key: modStartKey });
  const out = [];
  // the game closed and Kiln wrote a crash report in that run (community/crash.ts): the report first, then support
  const crash = useCrashNotice(game.id);
  if (crash && !ctl.running) {
    out.push(
      <Banner key="crash" tone="err" title={t("community.banner.crashTitle")} actions={<>
        <Button size="s" onClick={() => nav("/logs")}>{t("community.banner.crashReport")}</Button>
        <SendToSupport from="crash" target={{ game: game.id }} kind="crash" />
        <button type="button" className="k-link" onClick={() => useCrash.getState().dismiss(game.id)}>{t("common.dismiss")}</button>
      </>}><span data-testid="crash-notice">{crashLine(crash)}</span></Banner>,
    );
  }
  // (dev.29.17) the exe's build is one Kiln has no verified record of: Kiln starts with the game and stays idle
  const build = featureRead(status).data?.build;
  if (build && !build.known) out.push(<UnknownBuild key="build" build={build} />);
  // (0.2.0-dev.32.15) a build pack stands in for Kiln's data of this build, or Kiln withdrew one at the last index read
  if (build?.pack) out.push(<BuildPackNote key="build-pack" pack={build.pack} />);
  if (direct && setup.data?.problem && !ctl.running) {
    out.push(<Banner key="start-problem" tone="err" title={t("gameStart.cannotStart")}>{setup.data.problem}</Banner>);
  }
  if (pending?.outcome === "rejected") {
    // (0.2.0-dev.33.41) mods that are installed, but were off after errors: the server's own words call them missing, and
    // neither the launcher nor a modpack has anything to add for them
    const server = pending.server.name ?? t("play.banner.aServer");
    const off = pending.switchedOff?.length ? t("play.banner.refusedOff", { mods: pending.switchedOff.join(", ") }) : null;
    out.push(
      <Banner key="refused" tone="err" title={t("play.banner.refused")} actions={<>
        {pending.modpack && (!off || pending.missing.length > 0) && <Button size="s" onClick={onOffer}>{t("play.banner.getModpack")}</Button>}
        <button type="button" className="k-link" onClick={() => api.modpackDismiss(game.id, pending.server.id ?? "").then(() => qc.invalidateQueries({ queryKey: qk.pending(game.id) })).catch((e) => toast.error(e))}>{t("common.dismiss")}</button>
      </>}>
        {off && !pending.missing.length ? t("play.banner.refusedReason", { server, reason: off })
          : pending.reason != null && !off ? t("play.banner.refusedReason", { server, reason: pending.reason })
          : pending.missing.length ? rich("play.banner.refusedMissing", { server, mods: <span className="k-mono">{pending.missing.join(", ")}</span> })
          : t("play.banner.refusedNeeds", { server })}
        {off && pending.missing.length > 0 && <> {off}</>}
      </Banner>,
    );
  }
  // (0.2.0-dev.31.12) the game's Kiln is older than the launcher's: said in full with Update game (HTR's feedback on
  // 31.9: after a launcher update only the small "update ready" next to the Kiln fact said so). A failure of that very
  // install is said on it, not in a second strip; a test build of the launcher keeps its channel notice instead.
  const channel = channelNotice(s?.runtime, update?.buildChannel === "beta", kilnLabel);
  const behind = gameBehind(s, { channel: !!channel, starting: ctl.starting, change });
  if (behind) out.push(<GameBehindBanner key="behind" game={game} behind={behind} />);
  if (change?.state === "failed" && !behind?.failed) {
    const has = s?.runtime.receipt?.runtime.version;
    out.push(
      <Banner key="rt" tone="err" title={t("play.banner.changeFailed", { what: change.what })} actions={<>
        <Button size="s" onClick={() => nav("/runtime")}>{t("play.banner.runtime")}</Button>
        <SendToSupport from="banner" target={{ game: game.id }} kind="noload" />
        <button type="button" className="k-link" onClick={() => useRuntimeChanges.getState().clear(game.id)}>{t("common.dismiss")}</button>
      </>}>
        <RuntimeFailure error={change.error} platform={game.platform} fallback={t("play.banner.noReason")} game={game} version={change.version}>
          {has ? rich("play.banner.stillHas", { version: <span className="k-mono">{has}</span> }) : t("play.banner.notInGame")}
        </RuntimeFailure>
      </Banner>,
    );
  }
  // an install stopped and could not put every file back, or the launcher closed during one (InstallState.halfInstalled):
  // said from the game's own state as well, so also after a restart, before Play is pressed (Play refuses it)
  if (s?.runtime.halfInstalled && change?.state !== "running" && !(change?.state === "failed" && halfInstalled(change.error))) {
    out.push(
      <Banner key="half" tone="err" title={t("runtime.repair")} actions={
        <Button size="s" onClick={() => nav(`/runtime?${new URLSearchParams({ repair: "1", game: game.id })}`)}>{t("runtime.repair")}</Button>
      }><span data-testid="play-half-status">{t("shell.runtimeHalf")}</span></Banner>,
    );
  }
  if (s?.steamUpdating) out.push(<Banner key="upd" tone="warn" title={t("play.banner.updating")}>{t("play.banner.steamUpdating")}</Banner>);
  // only queued (StateFlags 6): nothing waits; Steam installs it before it next starts the game (not on a direct start)
  else if (s?.steamUpdateQueued) out.push(<Banner key="upd-queued" tone="info" title={t("play.banner.updateQueued")}><span data-testid="steam-update-queued">{t("play.banner.steamUpdateQueued")}</span></Banner>);
  // (dev.29) the game's Kiln and the launcher's channel differ: Kiln from a test build after a switch back (Play puts the
  // launcher's own in first: shell/play.ts), or a test build of the launcher with the release's Kiln in the game
  if (channel) {
    out.push(
      <Banner key="channel" tone="warn" title={s?.runtime.switchBack ? t("play.banner.fromBeta") : t("play.banner.fromRelease")} actions={!s?.runtime.switchBack ? <Button size="s" onClick={() => nav("/runtime")}>{t("play.banner.runtime")}</Button> : undefined}>
        <span data-testid="channel-notice">{channel}</span>
      </Banner>,
    );
  }
  // a mod built against a newer Kiln may use something this game's Kiln doesn't have yet: it fails to load until Kiln is updated
  const newer = s?.runtime.installed ? s.newerMods ?? [] : [];
  if (newer.length) {
    out.push(
      <Banner key="newer" tone="warn" title={t("play.banner.updateKiln")} actions={<Button size="s" onClick={() => nav("/runtime")}>{t("common.update")}</Button>}>
        {t("play.banner.needsNewer", { count: newer.length, names: names(newer.map((m) => m.id)) })}
      </Banner>,
    );
  }
  const options = s?.launchOptions;
  // Suppress routine advice for known-native runners, but restore the explicit fix
  // if Kiln actually failed to start (including GE-Proton 11-11+).
  const advice = s?.runtime.installed && ctl.view.phase !== "vanilla"
    ? ((ctl.kilnMissing || ctl.stuck) ? options?.advice ?? options?.fallbackAdvice : options?.advice) : null;
  if (ctl.preferSystem32 && s?.runtime.installed && ctl.view.phase !== "vanilla") {
    out.push(<PreferSystem32Notice key="prefer-system32" gameId={game.id} prefer={ctl.preferSystem32} />);
  } else if (advice && (!s?.launchOptions?.hasDllOverride || s.launchOptions.chainedOverrideMissing)) {
    out.push(
      <Banner key="adv" tone="warn" title={s?.launchOptions?.hasDllOverride && s.launchOptions.chainedOverrideMissing ? t("play.banner.settingAsi") : ctl.kilnMissing ? t("play.banner.notLoading") : ctl.stuck ? t("play.banner.didNotStart") : t("play.banner.setting")}
        actions={<><Button size="s" onClick={async () => {
          try {
            if (!navigator.clipboard) throw new Error(t("play.banner.noClipboard"));
            await navigator.clipboard.writeText(advice);
            toast.ok(t("play.banner.copied"), t("play.banner.copiedDetail"));
          } catch (e) { toast.error(e, t("play.banner.copyFailed")); }
        }}>{t("common.copy")}</Button>{(ctl.kilnMissing || ctl.stuck) && <SendToSupport from="banner" target={{ game: game.id }} kind="noload" />}</>}>
        {!s?.launchOptions?.hasDllOverride && ctl.stuck ? rich("play.banner.adviceStuck", { option: <span className="k-mono">{advice}</span> })
          : s?.launchOptions?.hasDllOverride && s.launchOptions.chainedOverrideMissing ? rich("play.banner.adviceAsi", { option: <span className="k-mono">{advice}</span> })
          : rich("play.banner.advice", { option: <span className="k-mono">{advice}</span> })}
      </Banner>,
    );
  } else if (ctl.stuck && s?.runtime.installed) {
    // the launch option is set (or not needed here) and Kiln still did not load: say so, never "Starting" forever
    out.push(
      <Banner key="nokiln" tone="warn" title={ctl.kilnMissing ? t("play.banner.notLoading") : t("play.banner.didNotStart")} actions={<><Button size="s" onClick={() => nav("/logs")}>{t("play.banner.supportReport")}</Button><SendToSupport from="banner" target={{ game: game.id }} kind="noload" /></>}>
        {t("play.banner.noKiln")}
      </Banner>,
    );
  }
  // (dev.29.18) a graphics tool next to the game that changes what Kiln's overlay does (OptiScaler): what to expect.
  // (0.2.0-dev.31.25) NVIDIA Streamline too (GameStatus.graphicsStepAside: Kiln's overlay always steps aside for it), and
  // under the first banner whose tool makes Kiln's overlay step aside, the player's switch to draw it anyway
  // (components/OverlayAnyway: kiln.json ui.overlay "on"), once.
  const tools = s?.runtime.installed ? s.graphicsTools ?? [] : [];
  const streamline = s?.runtime.installed ? s.graphicsStepAside?.find((a) => a.kind === "streamline") : undefined;
  const overlayTools = s?.runtime.installed ? overlayAsideTools(s.graphicsStepAside ?? [], tools) : [];
  const overlayFg = overlayFrameGen(tools);
  let anyway = overlayTools.length > 0;
  if (streamline) {
    out.push(
      <Banner key="gfx-streamline" tone="info" fold={`graphics-tool:streamline:${streamline.file}`} title={t("play.banner.graphicsTool", { name: "NVIDIA Streamline", file: streamline.file })}>
        <span data-testid="graphics-tool-note">{t("play.banner.streamlineNote")}</span>
        {anyway && <OverlayAnyway gameId={game.id} tools={overlayTools} frameGen={overlayFg} />}
      </Banner>,
    );
    anyway = false;
  }
  for (const g of tools) {
    const here = anyway && g.engine === "optiscaler" && !g.kilnOverlay;
    if (here) anyway = false;
    out.push(
      <Banner key={`gfx-${g.engine}`} tone="info" fold={`graphics-tool:${g.engine}:${g.file}`} title={t("play.banner.graphicsTool", { name: g.engine === "optiscaler" ? "OptiScaler" : g.engine, file: g.file })}>
        <span data-testid="graphics-tool-note">{g.text}</span>
        {here && <OverlayAnyway gameId={game.id} tools={overlayTools} frameGen={overlayFg} />}
      </Banner>,
    );
  }
  if (boot?.safeIdle) out.push(<Banner key="safe" tone="warn" title={t("play.banner.safeIdle")}>{boot.safeIdle}</Banner>);
  else if (boot?.profile.mode === "invalid") out.push(<Banner key="inv" tone="err" title={t("play.banner.noModsLoaded")} actions={<SendToSupport from="banner" target={{ game: game.id }} kind="mod" />}>{boot.profile.error ?? t("play.banner.profileInvalid")}</Banner>);
  if (modsFailed.length && modStartKey) out.push(<ModStartNotice key="mod-start" gameId={game.id} startKey={modStartKey} failed={modsFailed} nameOf={nameOf} />);
  if (!out.length) return null;
  return <div className="k-stack k-hero-banner" style={{ gap: 6 }}>{out}</div>;
}

/** (0.2.0-dev.31.12) "This game has Kiln <x>; this launcher has Kiln <y>." with Update game: the update notice's own
 *  install (shell/runtimeChange.ts updateGame), held while the game runs or starts, Steam updates it or a change runs. */
function GameBehindBanner({ game, behind }: { game: GameInstall; behind: GameBehind }) {
  const t = useT();
  const qc = useQueryClient();
  const update = useUpdate();
  const change = useRuntimeChanges((x) => x.last[game.id]);
  const { has, next, hold } = behind;
  // this banner's own install is running (its spinner), or why Update game is held: a sentence after the banner's (and
  // the button's description). Steam's update has its own strip right here: only the button says it then.
  const mine = hold === "applying" && change?.version === next;
  const why = hold === "running" ? t("play.banner.behindRunning") : hold === "starting" ? t("play.banner.behindStarting")
    : hold === "steam" ? t("play.banner.behindSteam") : hold === "applying" && !mine ? t("play.banner.behindChange") : null;
  const failed = behind.failed && hold !== "applying";
  const go = async () => {
    // a click counts as this update's try: no install by itself follows a failed one (shell/UpdateNotice.tsx)
    const to = update?.justUpdated?.to;
    if (to) autoTried.add(applyKey(to, game.id));
    if (await updateGame(qc, game, next) && to) api.updateAck().catch(() => {});
  };
  return (
    <Banner tone="warn" title={t("play.banner.behindTitle")}
      actions={<>
        <Button variant="primary" size="s" data-testid="game-behind-update" loading={mine} disabled={!!hold} title={why ?? undefined} onClick={go}>{t("shell.updateNotice.updateGame")}</Button>
        {/* the "<change> failed" strip's Send to support, which this banner stands in for */}
        {failed && <SendToSupport from="banner" target={{ game: game.id }} kind="noload" />}
      </>}>
      <span data-testid="game-behind">{t("play.banner.behind", { has: kilnLabel(has), next: kilnLabel(next) })}</span>
      {mine && <> <span data-testid="game-behind-why">{t("shell.updateNotice.applying", { version: kilnLabel(next) })}</span></>}
      {why && hold !== "steam" && <> <span data-testid="game-behind-why">{why}</span></>}
      {/* the Kiln the game keeps is the first sentence: the failure says only its reason */}
      {failed && (
        <div data-testid="game-behind-failed">
          {t("play.banner.behindFailed")}{" "}
          <RuntimeFailure error={change?.error} platform={game.platform} fallback={t("play.banner.noReason")} game={game} version={change?.version} />
        </div>
      )}
    </Banner>
  );
}

function VanillaOnceModal({ open, onClose, onPlay }: { open: boolean; onClose: () => void; onPlay: () => void }) {
  const t = useT();
  return (
    <Modal arch open={open} onClose={onClose} title={t("play.vanillaOnce.title")}
      footer={<><Button onClick={onClose}>{t("common.cancel")}</Button><Button variant="primary" onClick={onPlay}>{t("play.playVanilla")}</Button></>}>
      <ArchText>{t("play.vanillaOnce.text")}</ArchText>
      <ArchText><WithoutModsNote /></ArchText>
    </Modal>
  );
}

/** "0.2.0-dev (20261104)": the version and the build date of a `<semver>+<yyyymmdd>.<git>` runtime. */
function kilnLabel(v: string): string {
  const [base, build] = v.split("+");
  const date = build?.split(".")[0];
  return date ? `${base} (${date})` : base;
}

/** What went wrong in the last boot (Classic's Last boot): the last start's issues as Mod Health counts them
 *  (shell/modHealth.ts: a failed mod and the kiln.log line that says so are one issue, a repeated line is one issue), and
 *  `issues`, which falls back to the mods that will not run when that start had none (Hearth Dusk's Mod Health). */
function bootProblems(st: BootState | undefined, rows: readonly HealthRow[]): { count: number; text: string; detail: string; issues: HealthIssue[] } {
  const issues = healthIssues(st, rows);
  const start = issues.filter((i) => i.kind !== "blocked");
  return { count: start.length, text: lastBootText(start, !!st?.log), detail: start.map(issueLine).join("\n"), issues };
}

function platform(g: GameInstall): string {
  const p = g.platform === "proton" ? "Proton" : g.platform === "wine" ? "Wine" : g.platform === "windows" ? "Windows" : String(g.platform);
  return g.pathMode === "copy" ? t("play.copyMode", { platform: p }) : p;
}
/** Where an install came from, for the game picker: a folder no Steam library knows says "custom". */
function sourceWord(g: GameInstall): string {
  if (g.source === "manual" && !g.library) return t("play.source.custom");
  return g.source === "steam" ? "Steam" : g.source;
}
function shortPath(p: string): string {
  const parts = p.split(/[\\/]/).filter(Boolean);
  return parts.length > 3 ? `…/${parts.slice(-3).join("/")}` : p;
}
function names(ids: string[]): string {
  if (ids.length <= 1) return ids.join("");
  return ids.length === 2 ? t("play.names.pair", ids[0], ids[1]) : t("play.names.more", { a: ids[0], b: ids[1], count: ids.length - 2 });
}
