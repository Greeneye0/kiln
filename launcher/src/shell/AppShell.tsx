// The launcher frame ("Hearth"): the stage behind everything, the header (logo, nav, tasks, Settings, About, the game's
// state word), the Play page in front of the stage, the sheet that rises over it for every other page, the mouth (the
// Play button, which shrinks to a pilot light in the corner while a sheet is up), toasts and the splash.
// Mounts the backend event feeds once, the first run's game detection, the window-wide mod drop, the rows' right click
// (ui/Menu.tsx) and the Install Kiln confirm.
import { lazy, Suspense, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type CSSProperties, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { NavLink, useLocation, useNavigate, useNavigationType, useOutlet } from "react-router-dom";
import { useQueryClient } from "@tanstack/react-query";
import { Activity, BookOpen, ChevronDown, Compass, FileText, Gamepad2, Info, Layers, Search, Settings as SettingsIcon, ShieldAlert, Sparkles, Stethoscope, Users, UsersRound } from "lucide-react";
import { useAppInfo, useBackendEvents, useNexusEnabled, useSettings, useWindowActive } from "../api/hooks";
import { isTauri } from "../api/commands";
import { mockFallbackActive, useMockFallback } from "../api/fallback";
import { Lockup, Mark, PlayGlyph, Skeleton, Splash, TaskTray, Toaster, useTaskFeed } from "../ui";
import { EASE_SPRING, animateGated, glimmerProps, staggerStyle, stopMotion, useExitGhost } from "../ui/motion";
import { GameArtAuto } from "../components/GameArt";
import { switchUi } from "../deck/mode";
import { CommandPalette, PALETTE_MOD, useCommandPalette } from "./CommandPalette";
import { setNewLook, useFireEnabled, useNewLook } from "./newLook";
import { UpdateTray } from "./UpdateNotice";
import { LiveNoticeDock } from "./LiveNoticeDock";
import { BetaMark, ChannelSwitchDialog } from "./ChannelSwitch";
import { RouteErrorBoundary } from "./ErrorBoundary";
import { DataFolderNotice } from "./DataFolderGate";
import { OwnFilesNotice } from "./OwnFilesNotice";
import { NAV_MAIN, NAV_SIDE, navFor } from "./nav";
import { headerTabs } from "./navTabs";
import { DropAnywhere, ModpackDropOffer, useAddMods } from "./drop";
import { ImportDetails, PickProfile } from "./importResult";
import { NxmListener } from "./catalogInstall";
import { ModUpdatesWatcher } from "./modUpdates";
// the tray icon's menu and what it asks, the desktop notifications
import { TrayHost } from "./TrayHost";
import { InstallKilnModal, detectGames, useAutoDetect, useDetect, useInstallPrompt, useKilnInstall } from "./firstRun";
import { ElapsedClock, PlayControlProvider, clock, usePlayControlSource, type PlayControl } from "./play";
import { useDoctorAttention } from "./doctorAttention";
import { isGameActive, useGameActive } from "./gameActive";
import { pageHidden, subscribePageHidden } from "./pageHidden";
import { applyingWord } from "./applying";
import { Stage, flatDrawing, stageInput, wakeStage, type Heat } from "./Stage";
import { useSeason } from "./season";
import { cancelForgeEggs, useForgeChord, useForgeEggs } from "./forgeEggs";
const FestiveHearth = lazy(() => import("./Festive").then((m) => ({ default: m.FestiveHearth })));
const FestiveMantel = lazy(() => import("./Festive").then((m) => ({ default: m.FestiveMantel })));
const FestiveRim = lazy(() => import("./Festive").then((m) => ({ default: m.FestiveRim })));
import { reportFacts, reportFrames } from "./renderReport";
import { startWords } from "./startProgress";
import { mouthKind } from "./playWord";
import { useT } from "../i18n";
import { CommunityDesktopHost } from "../community/Host";
import { NavCount } from "../community/parts";
import { useCommunity, useShown } from "../community/state";
import { watchCrashes } from "../community/crash";
import { CrucibleHost } from "../crucible/Host";
import { useCrucibleOn } from "../crucible/state";
// the warning before Play
import { SfiWarningHost } from "../components/SfiWarningDialog";
import { McpConfirmHost } from "../components/McpConfirmDialog";
// unsaved work on a page asks before the page is left
import { LeaveGuardHost } from "./leaveGuard";
// the address a page sees while it lingers after it was left
import { PageLocation } from "./pageLocation";
import { useCookAheadFeed } from "./cookAhead";

const MOTION = "(prefers-reduced-motion: reduce)";
const reduced = () => typeof window !== "undefined" && !!window.matchMedia?.(MOTION).matches;

/** prefers-reduced-motion, followed while the launcher runs (KDE's animation speed "Instant" turns it on). */
function useReducedMotion(): boolean {
  return useSyncExternalStore((changed) => {
    const q = window.matchMedia?.(MOTION);
    q?.addEventListener?.("change", changed);
    return () => q?.removeEventListener?.("change", changed);
  }, reduced, () => false);
}

/** Keeps the last value shown for `ms` after `show` turns false (so a sheet can drop with its page still on it). */
function useLinger<T>(value: T, show: boolean, ms: number): T | null {
  const last = useRef<T | null>(show ? value : null);
  const [, bump] = useState(0);
  if (show) last.current = value;
  useEffect(() => {
    if (show) return;
    const timer = setTimeout(() => { last.current = null; bump((n) => n + 1); }, reduced() ? 0 : ms);
    return () => clearTimeout(timer);
  }, [show, ms]);
  return show ? value : last.current;
}

/** Streamlined core top-level tabs shown directly in the New Look capsule; diagnostics & secondary views sit inside Tools ▾.
 *  Profiles (33.10's optional tab, hidden by default) joins them in the capsule only when the player turned its tab on. */
const NEW_LOOK_TOOLS = new Set(["doctor", "logs", "runtime", "conflicts", "catalog", "community", "about", "profiles"]);

/** A gamepad the browser has seen (after its first press): the header's Deck-mode button shows (33.12). No polling. */
function usePadSeen(): boolean {
  const [seen, setSeen] = useState(() => typeof navigator !== "undefined" && !!navigator.getGamepads?.().some(Boolean));
  useEffect(() => {
    const check = () => setSeen(!!navigator.getGamepads?.().some(Boolean));
    window.addEventListener("gamepadconnected", check);
    window.addEventListener("gamepaddisconnected", check);
    return () => { window.removeEventListener("gamepadconnected", check); window.removeEventListener("gamepaddisconnected", check); };
  }, []);
  return seen;
}

/** (33.12 Round 4 E7) The festive season in Hearth Dusk: a thin ember-lit garland along the capsule's top edge, six warm
 *  bulbs on a sagging wire, drawn once. Where motion is allowed one glint visits the bulbs in turn (one every 2.4 s, one
 *  element, opacity and a stepped move only), for a minute, then it all stands still (theme/newLook-eggs.css). */
function NavGarland() {
  return (
    <span className="k-nl-garland" aria-hidden="true" data-testid="nav-garland">
      <svg viewBox="0 0 120 10" preserveAspectRatio="none" focusable="false">
        <path d="M0 1.5Q10 9.5 20 1.5T40 1.5T60 1.5T80 1.5T100 1.5T120 1.5" vectorEffect="non-scaling-stroke" />
      </svg>
      {[0, 1, 2, 3, 4, 5].map((n) => <b key={n} style={{ "--n": n } as CSSProperties} />)}
      <i />
    </span>
  );
}

/** (33.12 Round 4 E3) The forge chord's whisper, under the capsule for 3 s (no toast). Its own component: the header
 *  never re-renders for it. */
function HeadWhisper() {
  const t = useT();
  const on = useForgeEggs((s) => s.headWhisper);
  // its words stay while it fades out, then go (a screen reader never meets them hidden)
  const [gone, setGone] = useState(true);
  if (on && gone) setGone(false);
  return (
    <span className="k-head-whisper" aria-live="polite" data-testid="head-whisper" data-on={on || undefined}
      onTransitionEnd={() => { if (!on) setGone(true); }}>
      {gone ? "" : t("newLook.egg.oldSmiths")}
    </span>
  );
}

interface ToolItem { to?: string; run?: () => void; title: string; desc?: string; icon: ReactNode; extra?: ReactNode; dot?: boolean; testId?: string }

/** Hearth Dusk's Tools ▾ (33.12): two-line items in groups (Fix & inspect, Kiln, Profiles) and a footer (About, Classic
 *  look, and Steam Deck mode when the header has no button for it). A menu: the arrow keys, Home and End move, a letter
 *  goes to the next item starting with it, Escape (and a pick) give the focus back to the Tools button. A Doctor finding
 *  puts a dot on the button and on Doctor; Community's unread count rides along. */
function ToolsMenu({ nexusEnabled, community, unread, active, doctor, deckItem }: {
  nexusEnabled: boolean; community: boolean; unread: number; active: boolean; doctor: number; deckItem: (() => void) | null;
}) {
  const t = useT();
  const nav = useNavigate();
  const qc = useQueryClient();
  const loc = useLocation();
  const [open, setOpen] = useState(false);
  const [pos, setPos] = useState<CSSProperties>({});
  const wrapRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);
  const backToTrigger = () => requestAnimationFrame(() => triggerRef.current?.focus());

  useEffect(() => {
    if (!open) return;
    const onDown = (e: MouseEvent) => {
      const node = e.target as Node;
      if (!wrapRef.current?.contains(node) && !menuRef.current?.contains(node)) setOpen(false);
    };
    const items = () => [...(menuRef.current?.querySelectorAll<HTMLButtonElement>('[role="menuitem"]') ?? [])];
    items()[0]?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" || e.key === "Tab") {
        if (e.key === "Escape") e.preventDefault();
        setOpen(false);
        triggerRef.current?.focus();
        return;
      }
      const list = items();
      const at = list.findIndex((b) => b === document.activeElement);
      let next = -1;
      if (e.key === "ArrowDown" || e.key === "ArrowUp") next = (at + (e.key === "ArrowDown" ? 1 : -1) + list.length) % list.length;
      else if (e.key === "Home") next = 0;
      else if (e.key === "End") next = list.length - 1;
      else if (e.key.length === 1 && /\S/.test(e.key) && !e.ctrlKey && !e.metaKey && !e.altKey && !e.isComposing) {
        // type-ahead: the next item whose title starts with the letter, after the focused one
        const k = e.key.toLocaleLowerCase();
        const titleOf = (b: HTMLElement) => (b.querySelector(".k-nl-tools-item-title")?.textContent ?? b.textContent ?? "").trim().toLocaleLowerCase();
        for (let i = 1; i <= list.length; i++) {
          const j = (at + i + list.length) % list.length;
          if (titleOf(list[j]).startsWith(k)) { next = j; break; }
        }
        if (next < 0) return;
      } else return;
      e.preventDefault();
      list[next]?.focus();
    };
    const onResize = () => setOpen(false);
    document.addEventListener("mousedown", onDown);
    document.addEventListener("keydown", onKey);
    window.addEventListener("resize", onResize);
    return () => {
      document.removeEventListener("mousedown", onDown);
      document.removeEventListener("keydown", onKey);
      window.removeEventListener("resize", onResize);
    };
  }, [open]);

  // (33.12 R5) the menu never runs past the window's foot (1024x640 cut Profiles, About and Classic look off): at most
  // the room under the button, 12 px clear of the edge; it scrolls inside if it ever needs more
  const roomBelow = (r: DOMRect) => Math.max(160, Math.floor(window.innerHeight - r.bottom - 8 - 12));
  const toggle = () => {
    const r = wrapRef.current?.getBoundingClientRect();
    // right-aligned under the button, as wide as its words need (German and Russian run longer)
    if (r) setPos({ top: r.bottom + 8, right: Math.max(12, window.innerWidth - r.right), left: "auto", maxHeight: roomBelow(r) });
    setOpen((o) => !o);
  };
  // the menu is `width: max-content` (238-340 px), so its width is only known once drawn: measure it and keep it whole
  // inside the window, 12 px from either edge, right-aligned under the button where it fits (before the first paint)
  useLayoutEffect(() => {
    if (!open) return;
    const r = wrapRef.current?.getBoundingClientRect();
    // its layout width: the box, not its pop-in (getBoundingClientRect would read the scaled first frame)
    const w = menuRef.current?.offsetWidth;
    if (!r || !w) return;
    const left = Math.round(Math.max(12, Math.min(r.right - w, window.innerWidth - 12 - w)));
    setPos((p) => (p.left === left ? p : { top: r.bottom + 8, left, right: "auto", maxHeight: roomBelow(r) }));
  }, [open]);

  const pick = (it: ToolItem) => {
    setOpen(false);
    if (it.to) nav(it.to);
    else it.run?.();
    backToTrigger();
  };
  const groups: { id: string; label: string; items: ToolItem[] }[] = [
    { id: "fix", label: t("newLook.toolsGroups.fix"), items: [
      { to: "/doctor", title: t("nav.doctor"), desc: t("newLook.toolsDesc.health"), icon: <Stethoscope />, dot: doctor > 0 },
      { to: "/logs", title: t("nav.logs"), desc: t("newLook.toolsDesc.logs"), icon: <FileText /> },
      { to: "/conflicts", title: t("nav.conflicts"), desc: t("newLook.toolsDesc.conflicts"), icon: <ShieldAlert /> },
      { to: "/mods/order", title: t("mods.tabs.order"), desc: t("newLook.toolsDesc.order"), icon: <Activity /> },
      { to: "/mods/engines", title: t("mods.tabs.engines"), desc: t("newLook.toolsDesc.engines"), icon: <Compass /> },
    ] },
    { id: "kiln", label: t("newLook.toolsGroups.kiln"), items: [
      { to: "/runtime", title: t("nav.runtime"), desc: t("newLook.toolsDesc.runtime"), icon: <Layers /> },
      ...(nexusEnabled ? [{ to: "/catalog", title: t("nav.catalog"), desc: t("newLook.toolsDesc.catalog"), icon: <BookOpen /> }] : []),
      ...(community ? [{ to: "/community", title: t("community.nav"), desc: t("newLook.toolsDesc.community"), icon: <Users />, extra: <NavCount /> }] : []),
    ] },
    { id: "profiles", label: t("newLook.toolsGroups.profiles"), items: [
      { to: "/profiles", title: t("nav.profiles"), desc: t("newLook.toolsDesc.profiles"), icon: <UsersRound />, testId: "newlook-tools-profiles" },
    ] },
  ];
  const footer: ToolItem[] = [
    { to: "/about", title: t("nav.about"), icon: <Info /> },
    { run: () => void setNewLook(qc, false), title: t("newLook.classicButton"), icon: <Sparkles /> },
    ...(deckItem ? [{ run: deckItem, title: t("newLook.toolsDeckMode"), icon: <Gamepad2 />, testId: "newlook-tools-deck" }] : []),
  ];
  // the items enter one after another (33.12 R3: 14 ms apart, the first 8), in the order they are drawn
  let drawn = 0;
  const item = (it: ToolItem, foot = false) => {
    const on = !!it.to && (loc.pathname === it.to || loc.pathname.startsWith(it.to + "/"));
    return (
      <button key={it.to ?? it.title} type="button" role="menuitem" className={"k-nl-tools-item k-pop-item" + (on ? " on" : "") + (foot ? " foot" : "")}
        style={staggerStyle(drawn++)}
        aria-current={on ? "page" : undefined} data-testid={it.testId} title={foot ? it.title : undefined} onClick={() => pick(it)}>
        {it.icon}
        <span className="k-nl-tools-item-text">
          <span className="k-nl-tools-item-title">{it.title}{it.extra && <> {it.extra}</>}{it.dot && <><i className="k-nl-tools-dot" aria-hidden /><span className="k-sr-only">{t("newLook.toolsDoctorDot", { count: doctor })}</span></>}</span>
          {it.desc && <span className="k-nl-tools-item-desc">{it.desc}</span>}
        </span>
      </button>
    );
  };
  // one dot on the trigger: Doctor found something at its last scan, or Community has unread posts (their number is on
  // the Community item inside)
  const attention = doctor > 0 || (community && unread > 0);
  // closing: the menu goes at once (focus back on the trigger), its picture fades out over 110 ms
  useExitGhost(menuRef, open);

  return (
    <div ref={wrapRef} className="k-nl-tools-wrap">
      <button
        ref={triggerRef}
        type="button"
        className={"k-nl-tools-btn" + (open ? " open" : "") + (active ? " on" : "")}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={attention ? t("newLook.toolsAriaAttention") : t("newLook.toolsAria")}
        data-testid="newlook-tools-btn"
        data-attention={attention || undefined}
        onClick={toggle}
      >
        <span>{t("newLook.tools")}</span>
        {attention && <i className="k-nl-tools-dot" aria-hidden />}
        <ChevronDown aria-hidden />
      </button>
      {open && createPortal(
        <div ref={menuRef} className="k-nl-tools-menu" role="menu" aria-label={t("newLook.toolsAria")} style={pos} data-testid="newlook-tools-menu">
          {groups.filter((g) => g.items.length).map((g) => (
            <div key={g.id} role="group" aria-label={g.label} className="k-nl-tools-group">
              <div className="k-nl-tools-group-label" aria-hidden>{g.label}</div>
              {g.items.map((it) => item(it))}
            </div>
          ))}
          {/* the footer's own top border is the rule above it (a k-menu-sep here drew a second line) */}
          <div role="group" aria-label={t("newLook.toolsGroups.more")} className="k-nl-tools-foot">
            {footer.map((it) => item(it, true))}
          </div>
        </div>,
        document.body,
      )}
    </div>
  );
}

function Header({ isPlay, ctl, newLook, fire, festive }: { isPlay: boolean; ctl: PlayControl; newLook: boolean; fire: boolean; festive: boolean }) {
  const t = useT();
  const loc = useLocation();
  const navTo = useNavigate();
  const qc = useQueryClient();
  const info = useAppInfo();
  const fallback = useMockFallback();
  const nav = useRef<HTMLElement>(null);
  const active = navFor(loc.pathname);
  const nexusEnabled = useNexusEnabled();
  const community = useShown();
  const crucible = useCrucibleOn();
  const settings = useSettings();
  const kiln = useKilnInstall(ctl.game);
  // a new reply from Kiln support brings a hidden Community tab back, with its count, until it is read
  const unread = useCommunity().data?.unread ?? 0;
  // the player's tabs (Settings > General > Tabs: shell/navTabs.ts), and the open page's own while it is open
  const rawMain = headerTabs(NAV_MAIN, {
    choices: settings.data?.navTabs,
    available: (id) => (nexusEnabled || id !== "catalog") && (community || id !== "community") && (crucible || id !== "studio"),
    active: active?.id,
    calling: community && unread > 0 ? ["community"] : undefined,
  });
  // In the New Look, keep the top bar focused on core primary workspaces while diagnostics/power tools live under Tools ▾
  // (still showing any explicitly pinned tab so users never lose orientation).
  const main = newLook
    ? rawMain.filter((n) => !NEW_LOOK_TOOLS.has(n.id) || settings.data?.navTabs?.[n.id] === true)
    : rawMain;
  const shownKey = main.map((n) => n.id).join(" ");
  // a Doctor finding at its last scan: a dot on Tools and on its Doctor item
  const doctor = useDoctorAttention(newLook ? ctl.game?.id : null);
  // (33.12) the header's Deck-mode button is one click from switching the whole UI: there only on a Steam Deck (or
  // SteamOS / Game Mode) or with a gamepad seen; else it is an item of Tools
  const padSeen = usePadSeen();
  const deckHere = !!info.data?.deck?.detected || padSeen;
  // Position the sliding gold diamond under the active nav item (both Classic underline and New Look capsule), and in
  // the New Look the capsule's pill behind it (33.12 R3 §3.2: one element that slides, so the links keep only their
  // colour). The first layout, a resize and the fonts arriving place both without travel (data-still); a page change
  // slides them, the diamond with a one-frame squash.
  const placedOnce = useRef(false);
  useLayoutEffect(() => {
    const place = (still: boolean) => {
      const n = nav.current;
      const b = n?.querySelector<HTMLElement>(".k-navb.on, .k-nl-tools-btn.on");
      if (newLook && n) n.toggleAttribute("data-scroll", n.scrollWidth > n.clientWidth + 1);
      if (b && n && n.scrollWidth > n.clientWidth) {
        b.scrollIntoView({ block: "nearest", inline: "nearest" });
      }
      if (!n) return;
      const before = n.style.getPropertyValue("--dx");
      if (still) n.setAttribute("data-still", "");
      if (b) {
        const nr = n.getBoundingClientRect();
        // the Tools button's capsule is its wrapper's button; the pill sits behind the button itself
        const br = b.getBoundingClientRect();
        const left = br.left - nr.left + n.scrollLeft;
        const dx = left + br.width / 2;
        n.style.setProperty("--dx", `${dx.toFixed(1)}px`);
        if (newLook) {
          n.style.setProperty("--px", `${(left - n.clientLeft).toFixed(1)}px`);
          n.style.setProperty("--py", `${(br.top - nr.top - n.clientTop).toFixed(1)}px`);
          n.style.setProperty("--pw", `${br.width.toFixed(1)}px`);
          n.style.setProperty("--ph", `${br.height.toFixed(1)}px`);
        }
        n.dataset.hasActive = "1";
      } else {
        n.style.setProperty("--dx", "-40px");
        delete n.dataset.hasActive;
      }
      if (still) {
        // the new place is drawn without a transition, then travel is on again (one style flush, no frame wait)
        void n.offsetWidth;
        n.removeAttribute("data-still");
      } else if (newLook && b && before && before !== n.style.getPropertyValue("--dx")) {
        // the diamond's travel: squashed for its first frame, then it springs back as it slides
        animateGated(n.querySelector(".k-nav-dia .k-dia"), [{ scale: "1.25 1" }, { scale: "1.25 1", offset: .06 }, { scale: "1 1" }],
          { duration: 300, easing: EASE_SPRING });
      }
    };
    place(!placedOnce.current);
    placedOnce.current = true;
    const settle = () => place(true);
    window.addEventListener("resize", settle);
    document.fonts?.ready.then(settle).catch(() => {});
    const observer = newLook && typeof ResizeObserver !== "undefined" ? new ResizeObserver(settle) : null;
    if (nav.current) observer?.observe(nav.current);
    return () => { observer?.disconnect(); window.removeEventListener("resize", settle); };
  }, [active?.to, loc.pathname, shownKey, newLook]);
  const v = ctl.view;
  // a start that says what it does: its step, and the time left (else how far, in percent)
  const tl = ctl.timeline;
  const tw = tl ? startWords(tl) : null;
  const stepNow = tl?.running != null ? tl.steps[tl.running].label : t("shell.gameState.starting");
  const word: ReactNode = tl && tw ? t("shell.appShell.headStart", { progress: tw.first ? t("shell.appShell.pct", { pct: tw.pct }) : tw.short, step: stepNow })
    : ctl.starting ? t("shell.gameState.starting") : v.phase === "running" || v.phase === "vanilla"
    ? (ctl.startedAt !== null ? <ElapsedClock since={ctl.startedAt} format={(sec) => t("shell.appShell.labelTime", { label: v.label, time: clock(sec) })} /> : v.label)
    : v.label;
  const tone = ctl.starting ? "ember" : v.phase === "running" ? (v.tone === "warn" ? "warn" : "ember") : v.phase === "vanilla" ? "info" : v.phase === "updating" ? "warn" : "idle";
  // the state's words as a title, always: at 1100 px or less Hearth Dusk shows the state as a dot (newLook.css), and
  // hovering it says what it is (a running clock as its label), then the start's line or the detail
  const wordText = typeof word === "string" ? word : v.label;
  const stateMore = tw ? t("shell.appShell.lineLeft", { line: tw.line, left: tw.left }) : v.detail ?? "";
  const stateTitle = stateMore && stateMore !== wordText ? `${wordText}\n${stateMore}` : wordText;
  const mock = info.data?.mock || mockFallbackActive(fallback);

  // Compact header Play button on non-Play pages in the New Look (replaces the corner pilot light when WebGL fire is off)
  // (33.17) Install only once the game's status says Kiln is not in the game; while it loads, Play, disabled (as the mouth)
  const headInstall = ctl.known && !ctl.installed && !ctl.running;
  const headPlayAction = !ctl.game
    ? () => void detectGames(qc)
    : headInstall && !kiln.installing
      ? (kiln.shroudforge ? () => navTo("/runtime") : () => useInstallPrompt.getState().show())
      : ctl.canPlay
        ? () => ctl.play("profile")
        : null;
  const headPlayLabel = !ctl.game ? t("shell.appShell.addGame") : headInstall ? t("common.install") : ctl.starting ? t("shell.gameState.starting") : t("nav.play");

  const onSettings = loc.pathname === "/settings" || loc.pathname.startsWith("/settings/");
  const isToolActive = !!active && (NEW_LOOK_TOOLS.has(active.id) || loc.pathname.startsWith("/mods") || loc.pathname === "/about");

  return (
    <header className="k-head">
      <NavLink to="/" className="k-logo" aria-label={t("shell.appShell.logoAria")} title={info.data ? t("shell.appShell.logoTitle", { version: info.data.version }) : "Kiln"}>
        {newLook ? <><Mark size={42} /><span className="k-nl-wordmark">Kiln</span></> : <Lockup height={30} />}
      </NavLink>
      <nav ref={nav} className="k-nav" aria-label={t("shell.appShell.navAria")} data-pill={newLook || undefined}>
        {newLook && <span className="k-nav-pill" aria-hidden />}
        {newLook && festive && <NavGarland />}
        {main.map((n) => (
          <NavLink key={n.to} to={n.to} end={n.to === "/"} className={"k-navb" + (active?.to === n.to ? " on" : "")} aria-current={active?.to === n.to ? "page" : undefined}>
            <span>{newLook && n.id === "studio" ? t("studio.title") : n.label}</span>{n.to === "/community" && <NavCount />}
          </NavLink>
        ))}
        {newLook && <ToolsMenu active={isToolActive && !main.includes(active)} nexusEnabled={nexusEnabled} community={community} unread={unread}
          doctor={doctor} deckItem={deckHere ? null : () => switchUi(navTo, "deck")} />}
        {((!newLook && active && main.includes(active)) || (newLook && ((active && main.includes(active)) || isToolActive))) && (
          <span className="k-nav-dia" aria-hidden><i className="k-dia" /></span>
        )}
      </nav>
      <div className="k-head-right">
        <UpdateTray />
        <TaskTray />
        {!newLook && NAV_SIDE.map((n) => (
          <NavLink key={n.to} to={n.to} className={({ isActive }) => "k-head-link" + (isActive ? " on" : "")}>{n.label}</NavLink>
        ))}
        {mock && <span className="k-mock-flag" title={info.data?.mock ? t("shell.appShell.browserMock") : t("shell.appShell.mockFor", { list: fallback.join(", ") })}>{t("shell.appShell.mock")}</span>}
        {info.data?.distribution !== "nexus" && <BetaMark />}
        <span role="status" aria-live={tl ? "off" : undefined} data-quiet={newLook && v.phase === "stopped" && !tl || undefined} className={`k-head-state k-tone-${tone}${tl ? " k-head-start" : ""}`} style={{ opacity: isPlay ? 0 : 1 }}
          title={stateTitle || undefined} data-testid="head-state">{word}</span>
        {newLook && !isPlay && !fire && !ctl.running && (
          <button
            type="button"
            className="k-nl-head-play"
            disabled={!headPlayAction}
            onClick={() => headPlayAction?.()}
            {...glimmerProps(!!headPlayAction)}
          >
            <PlayGlyph />
            <span>{headPlayLabel}</span>
          </button>
        )}
        {newLook && (
          <>
            <button
              type="button"
              className="k-nl-find"
              aria-label={t("newLook.searchAria")}
              title={t("newLook.searchPlaceholder")}
              data-testid="command-palette-trigger"
              onClick={() => useCommandPalette.getState().setOpen(true)}
            >
              <Search aria-hidden />
              <kbd>{PALETTE_MOD}K</kbd>
            </button>
            <NavLink
              to="/settings"
              className={"k-nl-icon-btn" + (onSettings ? " on" : "")}
              aria-label={t("nav.settings")}
              title={t("nav.settings")}
            >
              <SettingsIcon aria-hidden />
            </NavLink>
            {deckHere && (
              <button
                type="button"
                className="k-nl-icon-btn"
                aria-label={t("newLook.deckMode")}
                title={t("newLook.deckMode")}
                data-testid="newlook-deck-btn"
                onClick={() => switchUi(navTo, "deck")}
              >
                <Gamepad2 aria-hidden />
              </button>
            )}
          </>
        )}
      </div>
      {newLook && <HeadWhisper />}
    </header>
  );
}

/** The mouth: the Play button on the Play page, the pilot light in the corner on every other page. */
function Mouth({ isPlay, ctl }: { isPlay: boolean; ctl: PlayControl }) {
  const t = useT();
  const nav = useNavigate();
  const qc = useQueryClient();
  const [hot, setHot] = useState(false);
  const looking = useDetect((s) => s.busy);
  const kiln = useKilnInstall(ctl.game);
  const v = ctl.view;
  const name = ctl.profileName ?? "Enshrouded";
  let word: ReactNode, wordLen = 0, sub: string, heat: Heat, act: (() => void) | null, aria: string;
  // (33.17) the state in the order it is decided (shell/playWord.ts): Install only once the game's status says Kiln is not
  // in the game, never while it loads
  const kind = mouthKind({ game: !!ctl.game, looking, phase: v.phase, known: ctl.known, installed: ctl.installed, running: ctl.running,
    installing: kiln.installing, timeline: !!ctl.timeline, starting: ctl.starting, applying: !!ctl.applying });
  if (kind === "looking") {
    word = t("shell.appShell.looking"); wordLen = String(word).length; sub = t("shell.appShell.lookingSub"); heat = "unlit"; act = null; aria = t("shell.appShell.lookingAria");
  } else if (kind === "addGame") {
    word = t("shell.appShell.addGame"); wordLen = String(word).length; sub = t("shell.appShell.addGameSub"); heat = "unlit"; act = () => void detectGames(qc); aria = t("shell.appShell.addGameAria");
  } else if (kind === "checking") {
    word = t("nav.play"); wordLen = String(word).length; sub = t("shell.appShell.checkingGame"); heat = "unlit"; act = null; aria = t("shell.appShell.checkingGame");
  } else if (kind === "updating") {
    word = t("shell.gameState.updating"); wordLen = String(word).length; sub = t("shell.gameState.steamUpdating"); heat = "low"; act = null; aria = t("shell.gameState.steamUpdating");
  } else if (kind === "installing") {
    word = t("shell.appShell.installing"); wordLen = String(word).length; sub = t("shell.appShell.installSub"); heat = "low"; act = null; aria = t("shell.appShell.installingAria");
  } else if (kind === "install") {
    // the main action of a first start: the install's confirm opens right here (ShroudForge's switch is typed, on Runtime)
    word = t("common.install"); wordLen = String(word).length; sub = t("shell.appShell.installSub"); heat = "idle"; aria = t("shell.appShell.installKiln");
    act = kiln.shroudforge ? () => nav("/runtime") : () => useInstallPrompt.getState().show();
  } else if (kind === "timeline" && ctl.timeline) {
    const tw = startWords(ctl.timeline);
    word = t("shell.gameState.starting"); wordLen = String(word).length; sub = tw.first ? tw.stepOf : tw.short; heat = "flare"; act = null;
    aria = t("shell.appShell.startingAria", { line: tw.line, left: tw.left });
  } else if (kind === "starting") {
    word = t("shell.gameState.starting"); wordLen = String(word).length; sub = t("shell.play.waitingForKiln"); heat = "flare"; act = null; aria = t("shell.gameState.starting");
  } else if (kind === "running") {
    // the shell no longer renders each second while the game runs (shell/play.ts ElapsedClock ticks alone): a time in
    // the label would be the one of the last render, read out as if it were now. The label says the state; the clock
    // on the button is its own text
    word = ctl.startedAt !== null ? <ElapsedClock since={ctl.startedAt} /> : v.label;
    wordLen = ctl.startedAt === null ? String(v.label).length : (ctl.elapsed ?? 0) >= 3600 ? 7 : 5;
    sub = v.label; heat = v.word === "safeIdle" ? "low" : "embers"; act = null;
    aria = v.label;
  } else if (kind === "applying" && ctl.applying) {
    // (29.18) a profile is being applied to the game, whatever started it: Play waits for it (shell/applying.ts)
    const what = applyingWord(ctl.applying);
    word = t("nav.play"); wordLen = String(word).length; sub = what; heat = "low"; act = null;
    aria = ctl.applying.title ? t("shell.play.applyingAria", { what, title: ctl.applying.title }) : what;
  } else {
    word = t("nav.play"); wordLen = String(word).length; sub = ""; heat = "idle"; act = ctl.canPlay ? () => ctl.play("profile") : null; aria = t("shell.appShell.playName", { name });
  }
  stageInput.heat = heat;
  stageInput.hover = hot && !!act;
  stageInput.game = !!ctl.running && !ctl.starting;
  // a still fire (reduced motion) draws only when told: after each render of the mouth (and so of the shell)
  useEffect(() => wakeStage());
  const subTone = v.phase === "vanilla" ? " k-tone-info" : v.phase === "updating" || v.word === "safeIdle" ? " k-tone-warn" : "";
  return (
    <button type="button" className={`k-door ${isPlay ? "play" : "pilot"} heat-${heat}${hot && act ? " hot" : ""}`} disabled={!act}
      onClick={() => act?.()} onMouseEnter={() => setHot(true)} onMouseLeave={() => setHot(false)} aria-label={aria} title={isPlay ? undefined : aria}>
      <span className="k-door-fire" aria-hidden />
      <span className="k-door-lab" aria-hidden>
        <span className={"k-door-word" + (wordLen > 6 ? " long" : "")}>{word}</span>
        {sub && <span className={"k-door-sub" + subTone}>{sub}</span>}
      </span>
    </button>
  );
}

export function AppShell() {
  const t = useT();
  // the crash notice follows every run from the launcher's start, whichever page is open (community/crash.ts)
  useEffect(() => watchCrashes(), []);
  const info = useAppInfo();
  const newLook = useNewLook();
  // the WebGL fire. Classic: on unless turned off (Settings, Appearance) or KILN_LAUNCHER_NO_WEBGL=1. New look: off unless
  // opted in (newLookWebgl). Decided once both are known (the splash covers that), so a machine set to the plain button
  // never starts the fire; and never while a client game is starting/running (shell/gameActive.ts, KR-PQ84)
  const fire = useFireEnabled(newLook);
  const gameActive = useGameActive();
  const fireNow = fire && !gameActive;
  // the new look's ember glimmers and entrances stop with the fire (ui/motion.ts; its CSS: theme/newLook.css)
  // (33.12 Round 4) and every forge egg stops with them, in the same frame (shell/forgeEggs.ts)
  useLayoutEffect(() => { if (gameActive) { stopMotion(); cancelForgeEggs(); } }, [gameActive]);
  // (33.12 Round 4 E3) the forge chord, Hearth Dusk only (it only listens: the keys keep their meaning)
  useForgeChord(newLook);
  // the seasons (season.ts), one at a time, looked at again every 10 minutes. Thanksgiving weekend: the fire roasts a
  // turkey; its greeting shows only while that fire burns (not with the fire off). The festive season (to 7 January): the
  // mantel over the mouth, snow in the fire, a garland on the sheets; the player can switch it off in Settings
  const season = useSeason();
  const turkey = !newLook && season === "turkey", festive = season === "festive";
  const loc = useLocation();
  const outlet = useOutlet();
  useTaskFeed();
  useCookAheadFeed();
  useBackendEvents();
  useAutoDetect();
  const addMods = useAddMods();
  const ctl = usePlayControlSource();
  // browser-mock mode only (never in the app): tests start the game through this control's own start path, the one
  // Play uses (Play once with another profile has no button of its own yet)
  useEffect(() => {
    if (isTauri()) return;
    const w = window as unknown as { __kilnPlay?: PlayControl["play"] };
    w.__kilnPlay = ctl.play;
    return () => { delete w.__kilnPlay; };
  }, [ctl.play]);
  // Drop the splash as soon as app_info resolves (no artificial 650ms floor).
  const ready = info.isSuccess || info.isError;
  const isPlay = loc.pathname === "/" || loc.pathname === "";
  stageInput.play = isPlay;
  // a new page starts over (an error in one does not stay); Settings' sections (/settings/<section>) are one page, whose
  // error still goes when the path changes (another section, or /settings from the main nav)
  const pageKey = loc.pathname.startsWith("/settings/") ? "/settings" : loc.pathname;
  // the page keeps the address it was opened at: while the sheet (or the hero) lingers with a page that was left, that
  // page must not see the new address. A server's admin pages are routes of their own (admin/index.tsx), which read "/"
  // as their index and sent Play back to the server's Players tab (netjunk, 2026-11-26): shell/pageLocation.tsx
  const navType = useNavigationType();
  const page = (
    <PageLocation location={loc} type={navType}>
      <RouteErrorBoundary key={pageKey} resetKey={loc.pathname}>
        <Suspense fallback={<div className="k-page"><Skeleton lines={4} /></div>}><div className="k-route">{outlet}</div></Suspense>
      </RouteErrorBoundary>
    </PageLocation>
  );
  const sheet = useLinger<ReactNode>(page, !isPlay, 480);
  const hero = useLinger<ReactNode>(page, isPlay, 360);
  // the torch: a soft warm light follows the pointer across the sheet (and the fire's camera leans after it). Only while
  // the fire burns (Stage's onLit: not with Animated fire off, without the GPU or without WebGL) and motion is not
  // reduced; the pointer listener exists only then, and goes (with its pending frame) as either turns off. The pointer
  // goes onto the light's own layer (.k-torch, no children) and moves it: on .k-app (inbox 94) every move restyled the
  // whole window and repainted the whole sheet.
  const root = useRef<HTMLDivElement>(null);
  const light = useRef<HTMLDivElement>(null);
  const [lit, setLit] = useState(false);
  const still = useReducedMotion();
  // WebKit without compositing (Stage.tsx flatDrawing): each move of the light repainted its 634 x 490 px of the page on
  // the CPU, about 24 ms a move in a 2560 x 1440 window; it stands still there, as without the GPU
  const [flat] = useState(flatDrawing);
  const litActive = fireNow && lit;
  const torchOn = litActive && !still && !flat;
  // the festive mantel and the threshold's diyas: not there while the fire burns (each of its frames would paint them
  // again on the CPU, about three times the Play page's own cost); with the fire off they are drawn once
  const mantel = !newLook && festive && !(flat && (litActive || (fire && gameActive)));
  // what the page sees of WebKit's drawing, into launcher.log (renderReport.ts): the facts once the splash is gone (the
  // fire decided by then), a frame sample on Play while the window is visible (tried again when it comes back)
  const litNow = useRef(litActive);
  litNow.current = litActive;
  const onPlay = useRef(isPlay && !gameActive);
  onPlay.current = isPlay && !gameActive;
  useEffect(() => {
    if (!ready || gameActive) return;
    const timer = setTimeout(() => {
      if (!isGameActive()) reportFacts(litNow.current);
    }, 1000);
    return () => clearTimeout(timer);
  }, [ready, gameActive]);
  useEffect(() => {
    if (!ready || !isPlay || gameActive) return;
    const canSample = () => onPlay.current && !isGameActive();
    let cancel = reportFrames(canSample);
    const shown = () => {
      if (pageHidden() || !canSample()) return;
      cancel();
      cancel = reportFrames(canSample);
    };
    const off = subscribePageHidden(shown);
    return () => { off(); cancel(); };
  }, [ready, isPlay, gameActive]);
  // (33.12 R3) the window in the background (the game in front, another app): data-window-blurred on the root, so no
  // infinite animation runs behind it (theme/newLook-motion.css's kill switch, ui/motion.ts motionAllowed). Set on the
  // element straight from the window-focus store: a focus change re-renders nothing.
  useLayoutEffect(() => {
    const app = root.current;
    if (!app) return;
    const mark = (active: boolean) => app.toggleAttribute("data-window-blurred", !active);
    mark(useWindowActive.getState().active);
    return useWindowActive.subscribe((st) => mark(st.active));
  }, []);
  useEffect(() => {
    const app = root.current, l = light.current;
    if (!torchOn || !app || !l) return;
    let frame = 0, x = 0, y = 0;
    let rect = app.getBoundingClientRect();
    const measure = () => { rect = app.getBoundingClientRect(); };
    const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver(measure) : null;
    ro?.observe(app);
    window.addEventListener("resize", measure);
    const show = () => {
      frame = 0;
      if (rect.width) { stageInput.mx = ((x - rect.left) / rect.width) * 2 - 1; stageInput.my = 1 - ((y - rect.top) / rect.height) * 2; }
      if (!onPlay.current) {
        l.style.setProperty("--mx", `${x}px`);
        l.style.setProperty("--my", `${y}px`);
        if (!l.dataset.at) l.dataset.at = "1";
      }
    };
    const move = (e: MouseEvent) => {
      x = e.clientX; y = e.clientY;
      if (!frame) frame = requestAnimationFrame(show);
    };
    app.addEventListener("mousemove", move, { passive: true });
    return () => {
      app.removeEventListener("mousemove", move);
      window.removeEventListener("resize", measure);
      ro?.disconnect();
      cancelAnimationFrame(frame);
    };
  }, [torchOn]);
  // `t` changes with the language: the title follows it
  useEffect(() => { document.title = isPlay ? "Kiln" : t("shell.appShell.docTitle", { page: navFor(loc.pathname)?.label ?? "Kiln" }); }, [isPlay, loc.pathname, t]);
  return (
    <PlayControlProvider value={ctl}>
    <div ref={root} className={"k-app" + (isPlay ? " is-play" : " is-sheet")} data-look={newLook ? "new" : undefined} data-theme={festive ? "festive" : undefined}
      data-game-active={gameActive ? "1" : undefined}
      data-render={info.data?.render?.mode === "software" ? "software" : flat ? "flat" : undefined}>
      <div className="k-stage" aria-hidden>{fireNow && <Stage root={root} key={turkey ? "turkey" : festive ? "festive" : "fire"} enabled turkey={turkey} festive={festive} onLit={setLit} />}<div className="k-fall" /></div>
      {mantel && <Suspense fallback={null}><FestiveMantel /></Suspense>}
      <Header isPlay={isPlay} ctl={ctl} newLook={newLook} fire={fire} festive={festive} />
      <LiveNoticeDock rootRef={root} />
      <div className={"k-hero-layer" + (isPlay ? " on" : "")} aria-hidden={!isPlay}>
        {/* Thanksgiving weekend: a greeting on the wall over the mouth, lit by the fire (--fire, FIRE_READERS); a leaf */}
        {turkey && litActive && <div className="k-thanks">{t("shell.appShell.thanksgiving")}</div>}
        {hero}
      </div>
      <main className={"k-sheet" + (isPlay ? " down" : " up")} id="main" aria-hidden={isPlay}>
        {/* leaves: the lit top edge (the flicker's --fire) and the torch (--mx, --my); nothing goes inside them */}
        <div className="k-sheet-rim" aria-hidden />
        <div ref={light} className="k-torch" aria-hidden />
        {!newLook && festive && <Suspense fallback={null}><FestiveRim /></Suspense>}
        <div className="k-sheet-in">{sheet}</div>
      </main>
      {(!newLook || fire) && <Mouth isPlay={isPlay} ctl={ctl} />}
      {mantel && <Suspense fallback={null}><FestiveHearth /></Suspense>}
      <CommandPalette />
      <GameArtAuto />
      <DropAnywhere add={(p) => void addMods(p)} />
      <InstallKilnModal onAdd={(p, g) => void addMods(p, g)} />
      <ChannelSwitchDialog />
      <ModpackDropOffer />
      <ImportDetails />
      <PickProfile />
      <NxmListener />
      <ModUpdatesWatcher />
      <TrayHost ctl={ctl} />
      <DataFolderNotice />
      <CommunityDesktopHost />
      <CrucibleHost />
      <OwnFilesNotice />
      <SfiWarningHost />
      <McpConfirmHost />
      <LeaveGuardHost />
      <Toaster />
      <Splash done={ready} />
    </div>
    </PlayControlProvider>
  );
}
