// The Steam Deck UI (docs/kiln/launcher/deck.md): one fullscreen frame at 1280×800 (scaled to other sizes), the tab
// bar (L1/R1), the current screen, the hint bar (the top layer's buttons), dialogs and toasts. Every input source
// (native gamepad, keyboard, browser Gamepad API, touch) ends in the same dispatcher:
//   D-pad / left stick: move focus (focus.ts) · A: click the focused control (hold for a HoldButton) · B: the top
//   layer's back, else Home · X / Y: the top layer's actions · L1 / R1: tabs · Start: the menu · View: Help ·
//   right stick: scroll.
import { lazy, Suspense, useEffect, useLayoutEffect, useRef, useState } from "react";
import { Navigate, Route, Routes, useLocation, useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Flame } from "lucide-react";
import { useAppInfo, useBackendEvents, useDistribution, useNexusEnabled, useWindowActive } from "../api/hooks";
import type { UpdateStatus } from "../api/commands";
import { useTaskFeed, Lockup, Mark, stopMotion } from "../ui";
import { useAutoDetect } from "../shell/firstRun";
import { ElapsedClock, PlayControlProvider, clock, usePlayControl, usePlayControlSource } from "../shell/play";
import { useFireEnabled, useNewLook } from "../shell/newLook";
import { flatDrawing } from "../shell/Stage";
import { useGameActive } from "../shell/gameActive";
import { DeckUpdatesWatcher } from "../modInstall";
import { startWords } from "../shell/startProgress";
import { cancelForgeEggs, deckPadPress, quenchMasterwork, useForgeEggs } from "../shell/forgeEggs";
import { QuitDialog } from "./dialogs";
import { DeckFire, deckFire, wakeDeckFire } from "./Fire";
import { menuPress } from "../ui/Menu";
import { focusable, focusRest, move } from "./focus";
import { createFocusRing, KEEP_FOCUS_OBSERVE, ringMode, type FocusRing } from "./focusRing";
import { flashGlyph, inactive, pillPlace, pressButton, pressDown, refuse, slideFor, tabSlide, type Held, type SlideAsk } from "./deckMotion";
import { Glyph, useGlyphStyle } from "./glyphs";
import { isDir, nativeReaderOff, nativeReaderOn, useDeckInput, usePads, type Press } from "./input";
import { useSettle } from "./settle";
import { topLayer, useInertBelowTop, useLayers, type DeckAction } from "./layers";
import { DeckToaster, Dialog, Row } from "./ui";
import { DeckDataFolderNotice } from "./DataFolder";
import { NexusRoute } from "../components/NexusGate";
import Home from "./screens/Home";
import Mods from "./screens/Mods";
import AddMods from "./screens/AddMods";
import Catalog, { DeckNxm } from "./screens/Catalog";
import Kiln from "./screens/Kiln";
import Help from "./screens/Help";
import Settings from "./screens/Settings";
import { t, useT } from "../i18n";
import DeckCommunity from "../community/DeckCommunity";
import { CommunityDeckHost } from "../community/Host";
import { NavCount } from "../community/parts";
import { useShown } from "../community/state";
import { watchCrashes } from "../community/crash";
import { DeckCrucibleHost } from "../crucible/DeckCrucible";
// the warning before Play
import { DeckSfiWarningHost } from "../components/SfiWarningDialog";
import { DeckMcpConfirmHost } from "../components/McpConfirmDialog";
import { useCookAheadFeed } from "../shell/cookAhead";
import "./deck.css";

// the save editor carries its item data (about 2 MB): loaded on the first visit to its tab, as on the desktop
const DeckEditor = lazy(() => import("../editor/deck/DeckEditor"));

export const TABS = [
  { to: "/deck" },
  { to: "/deck/mods" },
  { to: "/deck/add" },
  { to: "/deck/catalog" },
  { to: "/deck/kiln" },
  { to: "/deck/editor" },
  // Kiln's Discord (src/community/): hidden with Settings' "Show the Community page" off
  { to: "/deck/community" },
  { to: "/deck/help" },
  { to: "/deck/settings" },
] as const;

type Tab = typeof TABS[number];
/** A tab's word, in the current language. */
export function tabLabel(tab: Tab, newLook = false): string {
  switch (tab.to) {
    case "/deck": return t(newLook ? "newLook.deck.tabPlay" : "deck.app.tabs.home");
    case "/deck/mods": return t("deck.app.tabs.mods");
    case "/deck/add": return t("deck.app.tabs.addMods");
    case "/deck/catalog": return t("deck.app.tabs.catalog");
    case "/deck/kiln": return t(newLook ? "newLook.deck.tabRuntime" : "deck.app.tabs.kiln");
    case "/deck/editor": return t("deck.app.tabs.editor");
    case "/deck/community": return t("community.deck.tab");
    case "/deck/help": return t("deck.app.tabs.help");
    case "/deck/settings": return t("deck.app.tabs.settings");
  }
}
/** Routes hidden from the streamlined New Look top tab bar (still routable; reachable via Mods, Select/View and Start Menu). */
const NEW_LOOK_HIDDEN = new Set<Tab["to"]>(["/deck/add", "/deck/catalog", "/deck/help"]);
const normPath = (path: string) => path.replace(/\/+$/, "");

/** The tabs this launcher shows: Catalog only with Nexus, Community only while it is shown.
 *  When `newLook` is active, Add mods, Catalog and Help leave the top LB/RB bar for a crisp 5-6 tab strip. */
const tabsFor = (nexus: boolean, community: boolean, newLook = false): readonly Tab[] =>
  TABS.filter((x) =>
    (nexus || x.to !== "/deck/catalog")
    && (community || x.to !== "/deck/community")
    && (!newLook || !NEW_LOOK_HIDDEN.has(x.to)));
const activeTabOf = (path: string, tabs: readonly Tab[], newLook: boolean) => {
  const p = normPath(path);
  const direct = tabs.findIndex((x) => x.to === p);
  if (direct >= 0) return direct;
  if (newLook && (p === "/deck/add" || p === "/deck/catalog")) return tabs.findIndex((x) => x.to === "/deck/mods");
  return newLook ? -1 : 0;
};

/** 1 rem = 16 px at 1280×800; other window sizes scale the whole frame. */
function useScale() {
  useEffect(() => {
    const html = document.documentElement;
    const before = html.style.fontSize;
    const fit = () => {
      const s = Math.min(window.innerWidth / 1280, window.innerHeight / 800);
      html.style.fontSize = `${(16 * Math.min(2.5, Math.max(0.6, s))).toFixed(2)}px`;
    };
    fit();
    window.addEventListener("resize", fit);
    return () => { window.removeEventListener("resize", fit); html.style.fontSize = before; };
  }, []);
}

/** Fullscreen and the native gamepad reader while the Deck UI is up (the Tauri app only). */
function useNative() {
  useEffect(() => {
    if (!api.isTauri()) return;
    let live = true;
    api.deckFullscreen(true).catch(() => {});
    // input.ts nativeReaderOn: taken over from the start's screens (deck/gatePad.ts) without a gap
    nativeReaderOn().then((st) => {
      if (!live || !st) return;
      usePads.setState({ native: Object.fromEntries(st.devices.map((d) => [d.device, { name: d.name, vendor: d.vendor, product: d.product }])) });
    }).catch(() => {});
    return () => {
      live = false;
      usePads.setState({ native: {}, nativeSeen: false });
      nativeReaderOff().catch(() => {});
      api.deckFullscreen(false).catch(() => {});
    };
  }, []);
}

/** Focus is never left on nothing: event-driven recovery when focus leaves or the active DOM node vanishes,
 *  avoiding continuous 200ms layout polling while idle. */
function useKeepFocus(root: React.RefObject<HTMLDivElement | null>) {
  const stackLen = useLayers((s) => s.stack.length);
  const { pathname } = useLocation();
  useEffect(() => {
    let raf = 0;
    let last: string | null = null;
    const onIn = (e: FocusEvent) => { last = (e.target as HTMLElement).dataset?.deckId ?? null; };
    const ensure = () => {
      raf = 0;
      const a = document.activeElement;
      const scope = topLayer()?.el.current ?? root.current;
      if (!scope || scope.hasAttribute("inert") || scope.closest("[inert]")) return;
      if (a?.closest(".k-action-menu")) return;
      if (a instanceof HTMLElement && scope.contains(a) && focusable(a)) return;
      focusRest(scope, last);
    };
    const schedule = () => { if (!raf) raf = requestAnimationFrame(ensure); };
    const onOut = () => setTimeout(schedule, 0);
    const mo = new MutationObserver(() => {
      const a = document.activeElement;
      if (!a || a === document.body || !a.isConnected) schedule();
    });
    // nodes only: the running game's clock (ElapsedClock) changes its text in place, characterData, and schedules nothing
    if (root.current) mo.observe(root.current, KEEP_FOCUS_OBSERVE);
    document.addEventListener("focusin", onIn);
    document.addEventListener("focusout", onOut);
    window.addEventListener("focus", schedule);
    schedule();
    return () => {
      cancelAnimationFrame(raf);
      mo.disconnect();
      document.removeEventListener("focusin", onIn);
      document.removeEventListener("focusout", onOut);
      window.removeEventListener("focus", schedule);
    };
  }, [root, stackLen, pathname]);
}

/** Hearth Dusk's traveling focus ring (focusRing.ts) while `on`: the ring element `ring` follows the focus inside
 *  `root`; a new route makes it appear in place rather than travel from the last screen. */
function useFocusRing(root: React.RefObject<HTMLDivElement | null>, ring: React.RefObject<HTMLDivElement | null>, on: boolean, path: string) {
  const ctl = useRef<FocusRing | null>(null);
  useEffect(() => {
    if (!on || !root.current || !ring.current) return;
    const r = createFocusRing(root.current, ring.current);
    ctl.current = r;
    return () => { r.dispose(); ctl.current = null; };
  }, [on, root, ring]);
  useEffect(() => { ctl.current?.routeChanged(); }, [path]);
}

/** The focused control's word for A ("Play", "Turn off"), or null when nothing is focused. */
function useALabel(): string | null {
  const [label, setLabel] = useState<string | null>(null);
  useEffect(() => {
    const on = () => {
      const el = document.activeElement as HTMLElement | null;
      if (!el || el === document.body || !el.closest(".deck")) { setLabel(null); return; }
      const w = el.dataset.deckA;
      setLabel(w === "-" ? null : w ?? t("deck.app.select"));
    };
    const out = () => setTimeout(on, 0);
    // the focused control's word can change under it (a mod turned off: "Turn on")
    const mo = new MutationObserver(on);
    mo.observe(document.body, { subtree: true, attributes: true, attributeFilter: ["data-deck-a", "disabled"] });
    document.addEventListener("focusin", on);
    document.addEventListener("focusout", out);
    return () => { mo.disconnect(); document.removeEventListener("focusin", on); document.removeEventListener("focusout", out); };
  }, []);
  return label;
}

/** (dev.29) A test build is running: "Beta <n>" under the logo (Settings > Channel switches back). The Nexus build has
 *  no self-update and calls no update command. */
function DeckBetaMark() {
  const t = useT();
  const qc = useQueryClient();
  const direct = useDistribution() === "direct";
  const up = useQuery({ queryKey: ["update_status"], queryFn: api.updateStatus, retry: false, enabled: direct });
  useEffect(() => {
    if (!direct) return;
    let off: (() => void) | undefined, live = true;
    api.onKilnEvent("kiln://update", (s: UpdateStatus) => qc.setQueryData(["update_status"], s)).then((f) => (live ? (off = f) : f()));
    return () => { live = false; off?.(); };
  }, [qc, direct]);
  const s = up.data;
  if (!direct || s?.buildChannel !== "beta") return null;
  return <span className="deck-beta deck-word warn" data-testid="deck-beta-mark" title={t("deck.shared.testBuild", { beta: s.beta ?? "", current: s.current })}>{t("deck.shared.beta", { beta: s.beta ?? "" })}</span>;
}

export default function DeckApp() {
  const t = useT();
  // the crash notice follows every run from the launcher's start, whichever tab is open (community/crash.ts)
  useEffect(() => watchCrashes(), []);
  useTaskFeed();
  useCookAheadFeed();
  useBackendEvents();
  useAutoDetect();
  useScale();
  useNative();
  useInertBelowTop();
  useSettle();
  const nav = useNavigate();
  const loc = useLocation();
  const root = useRef<HTMLDivElement>(null);
  const holding = useRef<HTMLElement | null>(null);
  useKeepFocus(root);
  const [menu, setMenu] = useState(false);
  const info = useAppInfo();
  const newLook = useNewLook();
  // the Hearth fire, as on the desktop. Classic: on unless Settings' Animated fire is off or KILN_LAUNCHER_NO_WEBGL=1.
  // New look: off unless the player opted in (newLookWebgl). Either way never while a client game is starting/running
  // (shell/gameActive.ts, KR-PQ84).
  const fire = useFireEnabled(newLook);
  const gameActive = useGameActive();
  const fireNow = fire && !gameActive;
  // the new look's ember glimmers and entrances stop with the fire (ui/motion.ts; its CSS: theme/newLook.css)
  // (33.12 Round 4) the forge eggs stop with them, in the same frame (shell/forgeEggs.ts)
  useLayoutEffect(() => { if (gameActive) { stopMotion(); cancelForgeEggs(); } }, [gameActive]);
  const tabs = tabsFor(useNexusEnabled(), useShown(), newLook);
  const tab = activeTabOf(loc.pathname, tabs, newLook);
  const tabRef = useRef(tab);
  tabRef.current = tab;
  const pathRef = useRef(loc.pathname);
  pathRef.current = loc.pathname;
  const newLookRef = useRef(newLook);
  newLookRef.current = newLook;
  // the tab L1/R1 has asked for and the router has not shown yet: the next press counts from it, so a tab that takes
  // long to draw (the save editor's inventory) does not swallow a press. Forgotten once shown, or after a moment (a
  // route that sends the player elsewhere).
  const asked = useRef<{ tab: number; at: number } | null>(null);
  if (asked.current?.tab === tab) asked.current = null;
  const routeTab = TABS.find((x) => x.to === normPath(loc.pathname)) ?? tabs[Math.max(0, tab)] ?? TABS[0];
  useEffect(() => { document.title = t("deck.app.docTitle", { tab: tabLabel(routeTab, newLook) }); }, [routeTab, newLook, t]);
  // (33.12 Round 3) L1/R1 slide the next screen in from the side of the shoulder pressed (deckMotion.ts slideFor): the
  // slide lasts while that screen is up, and any other way there (B, the Start menu) gets none
  const slideAsk = useRef<SlideAsk | null>(null);
  const slid = slideFor(slideAsk.current, normPath(loc.pathname));
  slideAsk.current = slid.ask;

  const goTab = (i: number) => {
    if (i >= 0 && i < tabs.length && (i !== tabRef.current || normPath(pathRef.current) !== tabs[i].to)) {
      const slide = tabSlide(tabRef.current, i);
      slideAsk.current = slide ? { from: normPath(pathRef.current), to: tabs[i].to, slide } : null;
      nav(tabs[i].to);
    }
  };
  const stepTab = (d: number) => {
    const from = asked.current && performance.now() - asked.current.at < 1500 ? asked.current.tab : tabRef.current;
    const i = from < 0 ? (d > 0 ? 0 : tabs.length - 1) : from + d;
    if (i < 0 || i >= tabs.length) return;
    asked.current = { tab: i, at: performance.now() };
    slideAsk.current = { from: normPath(pathRef.current), to: tabs[i].to, slide: d > 0 ? "next" : "prev" };
    nav(tabs[i].to);
  };
  const back = () => {
    const top = topLayer();
    const p = normPath(pathRef.current);
    if (top?.back) top.back();
    else if (!top?.modal && p !== "/deck") {
      asked.current = null;
      nav(newLookRef.current && (p === "/deck/add" || p === "/deck/catalog") ? "/deck/mods" : "/deck");
    }
  };
  // (33.12 Round 3) A / X / Y feel pressed: the control sinks while the button is down and its hint glyph flashes; an
  // action that is off shakes the control and dims its glyph (deckMotion.ts)
  const held = useRef<Partial<Record<Press["button"], Held>>>({});
  const letGo = (b: Press["button"]) => { held.current[b]?.release(); delete held.current[b]; };
  const feel = (b: Press["button"], el: HTMLElement | null) => {
    letGo(b);
    const h = pressDown(el);
    if (h) held.current[b] = h;
    flashGlyph(root.current, b);
  };
  const focusedIn = (): HTMLElement | null => {
    const a = document.activeElement;
    return a instanceof HTMLElement && a !== root.current && !!root.current?.contains(a) && !a.closest("[data-deck-skip]") ? a : null;
  };
  const runAction = (b: Press["button"]): boolean => {
    const act = topLayer()?.actions.find((a) => a.button === b);
    if (!act) return false;
    if (act.disabled) {
      refuse(focusedIn() ?? root.current?.querySelector<HTMLElement>(`.deck-hints [data-hint="${b}"]`), root.current, b);
      return true;
    }
    if (pressButton(b)) feel(b, focusedIn());
    act.run();
    return true;
  };

  const press = (p: Press) => {
    // Releases still end held controls. A popup consumes presses before the layer below it.
    if (p.pressed && menuPress(p.button === "up" ? "ArrowUp" : p.button === "down" ? "ArrowDown"
      : p.button === "a" ? "Enter" : p.button === "b" ? "Escape" : "")) return;
    const top = topLayer();
    const scope = top?.el.current ?? root.current;
    if (!scope) return;
    // (33.12 Round 4 E6) L3 + R3 together on Home stoke the hearth: the sticks' clicks have no other use on the Deck, so
    // the chord only listens (shell/forgeEggs.ts deckPadPress)
    if (p.button === "ls" || p.button === "rs") {
      if (!p.pressed) deckPadPress(p.button, false);
      else if (!p.repeat && !top?.modal && normPath(pathRef.current) === "/deck" && deckPadPress(p.button, true)) return;
    }
    if (!p.pressed) {
      if (pressButton(p.button)) letGo(p.button);
      if (p.button === "a" && holding.current) { holding.current.dispatchEvent(new CustomEvent("deck-hold", { detail: false })); holding.current = null; }
      return;
    }
    if (isDir(p.button)) { move(scope, p.button); return; }
    if (p.repeat) return;
    switch (p.button) {
      case "a": {
        const el = document.activeElement as HTMLElement | null;
        if (!el || !scope.contains(el) || el === scope || !focusable(el)) { focusRest(scope); return; }
        // parked (aria-disabled: Play while the game starts, a profile that cannot load mid-game): it shakes; its own
        // click still runs (some say why they wait)
        if (inactive(el)) { refuse(el, root.current, "a"); el.click(); return; }
        if (el.hasAttribute("data-deck-hold")) { feel("a", el); holding.current = el; el.dispatchEvent(new CustomEvent("deck-hold", { detail: true })); return; }
        feel("a", el);
        el.click();
        return;
      }
      case "b":
        // (33.12 Round 4 E6) B quenches the Masterwork Flame on Home first
        if (!top?.modal && normPath(pathRef.current) === "/deck" && quenchMasterwork()) return;
        back();
        return;
      case "lb": case "rb": if (!top?.modal) stepTab(p.button === "rb" ? 1 : -1); return;
      case "start": if (!runAction("start") && !top?.modal) setMenu(true); return;
      case "select": if (!runAction("select") && !top?.modal) nav("/deck/help"); return;
      default: runAction(p.button);
    }
  };

  const ctl = usePlayControlSource();
  const [flat] = useState(flatDrawing);
  const render = info.data?.render?.mode === "software" ? "software" : flat ? "flat" : undefined;
  // nothing decorative moves while the window is in the background (deck.css guards, focusRing.ts deckMotionAllowed)
  const windowActive = useWindowActive((s) => s.active);
  // Hearth Dusk's traveling focus ring; software/flat drawing keeps the plain outline and has no ring element
  const ringOn = ringMode(newLook, render) === "ring";
  const ringRef = useRef<HTMLDivElement>(null);
  useFocusRing(root, ringRef, ringOn, normPath(loc.pathname));
  const lastScrollAt = useRef(0);
  useDeckInput({
    press,
    scroll: (axis, value) => {
      if (axis !== "ry" || !value) return;
      const now = performance.now();
      const dt = lastScrollAt.current ? Math.min(80, Math.max(8, now - lastScrollAt.current)) : 40;
      lastScrollAt.current = now;
      const scope = topLayer()?.el.current ?? root.current;
      const el = (document.activeElement?.closest(".deck-scroll") as HTMLElement | null) ?? scope?.querySelector<HTMLElement>(".deck-scroll");
      // Normalize against 40ms baseline so 25Hz native evdev and 60Hz browser Gamepad API scroll at the same speed.
      el?.scrollBy({ top: value * 36 * (dt / 40) });
    },
  });

  return (
    <PlayControlProvider value={ctl}>
    <div ref={root} className="deck" data-deck-root="" data-look={newLook ? "new" : undefined} data-render={render} data-game-active={gameActive ? "1" : undefined}
      data-window-blurred={windowActive ? undefined : "1"} data-focus-ring={ringOn ? "" : undefined}>
      {fireNow && <DeckFire root={root} key="fire" enabled />}
      <div className="deck-glow" aria-hidden />
      <TopBar tab={tab} tabs={tabs} goTab={goTab} stepTab={stepTab} newLook={newLook} />
      <main className="deck-main" data-slide={newLook && slid.slide ? slid.slide : undefined}>
        <Routes>
          <Route index element={<Home />} />
          <Route path="mods" element={<Mods />} />
          <Route path="add" element={<AddMods />} />
          <Route path="catalog" element={<NexusRoute home="/deck"><Catalog /></NexusRoute>} />
          <Route path="kiln" element={<Kiln />} />
          <Route path="editor" element={<Suspense fallback={<p className="deck-note">{t("deck.app.openingEditor")}</p>}><DeckEditor /></Suspense>} />
          <Route path="community" element={<DeckCommunity />} />
          <Route path="help" element={<Help />} />
          <Route path="settings" element={<Settings />} />
          <Route path="*" element={<Navigate to="/deck" replace />} />
        </Routes>
      </main>
      <HintBar press={press} newLook={newLook} />
      {menu && <MenuDialog onClose={() => setMenu(false)} />}
      <div className="deck-overlays" />
      {/* the daily check of mod updates and what installs by itself after it, as in the desktop shell; only in a build that
          installs them */}
      <DeckUpdatesWatcher />
      <CommunityDeckHost />
      <DeckNxm />
      <DeckCrucibleHost />
      <DeckSfiWarningHost />
      <DeckMcpConfirmHost />
      <DeckToaster />
      <DeckDataFolderNotice />
      {ringOn && <div ref={ringRef} className="deck-focus-ring" aria-hidden />}
    </div>
    </PlayControlProvider>
  );
}

function TopBar({ tab, tabs, goTab, stepTab, newLook }: { tab: number; tabs: readonly Tab[]; goTab: (i: number) => void; stepTab: (d: number) => void; newLook: boolean }) {
  const t = useT();
  const style = useGlyphStyle();
  const ctl = usePlayControl();
  const v = ctl.view;
  // a start that says what it does: "Starting · about 40 s left" ("Starting · 42%" while it is being timed)
  const tw = ctl.timeline ? startWords(ctl.timeline) : null;
  const word = tw ? (tw.first ? t("deck.app.startingPct", { pct: tw.pct }) : t("deck.app.startingLeft", { left: tw.short })) : ctl.starting ? t("deck.shared.starting")
    : ctl.running ? (ctl.startedAt !== null ? <ElapsedClock since={ctl.startedAt} format={(sec) => t("deck.app.stateTime", { state: v.label, time: clock(sec) })} /> : v.label) : v.label;
  const tone = ctl.kilnMissing || v.tone === "warn" ? "warn" : ctl.starting || v.phase === "running" ? "ember" : v.phase === "vanilla" ? "info" : "idle";
  // the fire's heat from the game's state, on every tab (Home's own, deckFire.home, wins while Home is up: Fire.tsx fireHeat)
  deckFire.game = ctl.running && !ctl.starting;
  deckFire.heat = !ctl.game ? "unlit" : v.phase === "updating" ? "low" : ctl.starting ? "flare" : ctl.running ? (v.word === "safeIdle" ? "low" : "embers") : "idle";
  useEffect(() => wakeDeckFire());
  // the gold diamond slides under the current tab (both Classic and New Look capsule); in Hearth Dusk the capsule's pill
  // slides behind it too (33.12 Round 3: deck.css .deck-tab-pill, 260 ms). Only a tab change travels: the first layout,
  // a resize, the fonts arriving, a badge widening a tab and coming back from no tab jump (data-snap).
  const nav = useRef<HTMLElement>(null);
  const placed = useRef<string | null>(null);
  const placedTab = useRef<number | null>(null);
  useLayoutEffect(() => {
    const moved = placedTab.current !== null && placedTab.current >= 0 && placedTab.current !== tab;
    placedTab.current = tab;
    const place = (travel: boolean) => {
      const n = nav.current;
      if (!n) return;
      const b = n.querySelector<HTMLElement>(".deck-tab.on");
      if (b && n.scrollWidth > n.clientWidth) b.scrollIntoView({ block: "nearest", inline: "nearest" });
      const p = b ? pillPlace({ left: n.getBoundingClientRect().left, clientLeft: n.clientLeft, scrollLeft: n.scrollLeft }, b.getBoundingClientRect()) : null;
      const key = p ? `${p.x.toFixed(1)}:${p.w.toFixed(1)}` : "off";
      if (key === placed.current) return;
      const snap = !travel || placed.current === null || placed.current === "off";
      placed.current = key;
      if (snap) n.setAttribute("data-snap", "");
      n.style.setProperty("--dx", p ? `${p.dx.toFixed(1)}px` : "-40px");
      if (p) {
        n.style.setProperty("--px", `${p.x.toFixed(1)}px`);
        n.style.setProperty("--pw", `${p.w.toFixed(1)}px`);
      }
      n.setAttribute("data-pill", p ? "on" : "off");
      if (snap) {
        void n.offsetWidth; // the jump lands before the transition comes back
        n.removeAttribute("data-snap");
      }
    };
    place(moved);
    // after every resize listener (useScale sets the root font in its own) and whenever the strip's size changes
    let timer = 0;
    const onResize = () => { clearTimeout(timer); timer = window.setTimeout(() => place(false), 0); };
    window.addEventListener("resize", onResize);
    const ro = typeof ResizeObserver === "function" && nav.current ? new ResizeObserver(() => place(false)) : null;
    if (ro && nav.current) ro.observe(nav.current);
    document.fonts?.ready.then(() => place(false)).catch(() => {});
    return () => { clearTimeout(timer); window.removeEventListener("resize", onResize); ro?.disconnect(); };
  }, [tab, tabs, newLook]);
  const showState = !newLook || ctl.starting || ctl.running || tone === "warn";
  return (
    <header className="deck-top">
      <div className="deck-logo">
        {newLook ? <><Mark size={32} /><span className="deck-nl-wordmark">Kiln</span><DeckBetaMark /></> : <><Lockup height={30} /><DeckBetaMark /></>}
      </div>
      <div className="deck-tabs-shell" data-deck-skip="">
        <button type="button" tabIndex={-1} className="deck-tab-glyph" aria-label={t("deck.app.previousTab")} onClick={() => stepTab(-1)}><Glyph button="lb" style={style} size={1.6} /></button>
        <nav ref={nav} className="deck-tabs" aria-label={t("deck.app.tabsAria")}>
          {newLook && <span className="deck-tab-pill" aria-hidden />}
          {tabs.map((x, i) => (
            <button key={x.to} type="button" tabIndex={-1} className={"deck-tab" + (i === tab ? " on" : "")} aria-current={i === tab ? "page" : undefined} onClick={() => goTab(i)}>{tabLabel(x, newLook)}{x.to === "/deck/community" && <NavCount />}</button>
          ))}
          {tab >= 0 && <span className="deck-tab-dia" aria-hidden><i /></span>}
        </nav>
        <button type="button" tabIndex={-1} className="deck-tab-glyph" aria-label={t("deck.app.nextTab")} onClick={() => stepTab(1)}><Glyph button="rb" style={style} size={1.6} /></button>
      </div>
      <span className={`deck-state deck-word ${tone}` + (!showState ? " deck-state-quiet" : "")} role="status" aria-live={tw ? "off" : undefined} data-testid="deck-state">{word}</span>
    </header>
  );
}

function HintBar({ press, newLook }: { press: (p: Press) => void; newLook: boolean }) {
  const t = useT();
  const style = useGlyphStyle();
  const stack = useLayers((s) => s.stack);
  const a = useALabel();
  const top = stack.at(-1) ?? null;
  const loc = useLocation();
  const p = normPath(loc.pathname);
  const atHome = p === "/deck";
  const backToMods = newLook && (p === "/deck/add" || p === "/deck/catalog");
  // (33.12 Round 4 E6) the forge on Home: B says Quench while the Masterwork Flame burns, the forge's word shows a moment
  // after each L3 + R3 chord
  const masterwork = useForgeEggs((s) => s.masterwork) && atHome && !top?.modal;
  const stoked = useForgeEggs((s) => s.deckHint) === "stoke" && atHome && !top?.modal;
  const bLabel = top?.back ? top.backLabel ?? t("common.back") : top?.modal ? null : atHome ? (masterwork ? t("newLook.egg.deckQuench") : null) : backToMods ? t("deck.app.tabs.mods") : t("deck.shared.home");
  const acts: DeckAction[] = top?.actions ?? [];
  const tap = (button: Press["button"]) => () => { press({ button, pressed: true, repeat: false, source: "key" }); press({ button, pressed: false, repeat: false, source: "key" }); };
  const hint = (button: Press["button"], label: string, disabled = false) => (
    <button key={button + label} type="button" tabIndex={-1} className={"deck-hint" + (disabled ? " off" : "")} data-hint={button}
      disabled={disabled} onPointerDown={(e) => e.preventDefault()} onClick={tap(button)}>
      <Glyph button={button} style={style} size={1.75} /><span>{label}</span>
    </button>
  );
  return (
    <footer className="deck-hints" data-deck-skip="" aria-label={t("deck.app.buttonsAria")}>
      <div className="deck-hints-left">
        <span className="deck-hint static"><Glyph button="dpad" style={style} size={1.6} /><span>{t("deck.app.move")}</span></span>
        {stoked && <span className="deck-hint static deck-forge-hint" data-testid="deck-forge-hint"><Flame aria-hidden /><span>{t("newLook.egg.deckStoke")}</span></span>}
      </div>
      <div className="deck-hints-right">
        {a && hint("a", a)}
        {acts.map((x) => hint(x.button, x.label, x.disabled))}
        {bLabel && hint("b", bLabel)}
        {!top?.modal && hint("start", t("deck.app.menu"))}
      </div>
    </footer>
  );
}

function MenuDialog({ onClose }: { onClose: () => void }) {
  const t = useT();
  const nav = useNavigate();
  const loc = useLocation();
  const [quit, setQuit] = useState(false);
  const newLook = useNewLook();
  // Start Menu always lists every available Deck screen (including Help, Add mods, Catalog) in both Classic and New Look.
  // Hearth Dusk took Help off the LB/RB bar: "Help & support" heads the menu instead (33.12; the Deck tester's and every
  // player's path to support)
  const tabs = tabsFor(useNexusEnabled(), useShown(), false).filter((x) => !newLook || x.to !== "/deck/help");
  const path = normPath(loc.pathname);
  const cur = tabs.findIndex((x) => x.to === path);
  if (quit) return <QuitDialog onClose={() => { setQuit(false); onClose(); }} />;
  return (
    <Dialog name="menu" title={t("deck.app.menu")} onClose={onClose} backLabel={t("common.close")} actions={[{ button: "start", label: t("common.close"), run: onClose }]}>
      <div className="deck-list">
        {newLook && (
          <Row id="menu-help" title={t("newLook.toolsHelp")} a={t("common.open")} end={path === "/deck/help" ? <span className="deck-dim">{t("deck.app.here")}</span> : undefined}
            onClick={() => { onClose(); nav("/deck/help"); }} />
        )}
        {tabs.map((x, i) => <Row key={x.to} id={`menu-${i}`} title={tabLabel(x)} a={t("common.open")} end={i === cur ? <span className="deck-dim">{t("deck.app.here")}</span> : undefined} onClick={() => { onClose(); nav(x.to); }} />)}
        <Row id="menu-quit" title={t("deck.app.quitKiln")} a={t("deck.dialogs.quit")} onClick={() => setQuit(true)} />
      </div>
    </Dialog>
  );
}
