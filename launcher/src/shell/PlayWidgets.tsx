// (0.2.0-dev.33.17, owner request) Play's widget slot above the arch: a small carousel the live status feed drives
// (status_feed.rs `widgets`), so its slides change without a launcher update. Data only, never remote code: `news` (the
// latest release on the player's channel, "What's new" to its notes), `lastPlayed` (the world played last and the server
// joined last, from this PC), `card` (plain text and at most one https link, opened in the system browser), `sponsored`
// (owner, 33.17: the slot also holds an ad spot; a card always labelled "Sponsored" with its link's domain, at most one).
// Without a `widgets` key, offline or before the first fetch: news, then last played (api/statusFeed.ts
// DEFAULT_WIDGET_SLIDES); no sponsored slide in the feed: none, and no empty box for one.
//
// Layout: absolute at the top of Play's card, never in the hearth's flow, so it can't shrink, move or cover the arch.
// It shows only where the card has room above the arch's crown (measured: full with its line of text, compact without,
// else not at all; the line's whole text is its tooltip). Every slide but last played has that size's fixed height; last
// played is one line in a box of its own height (LastPlayedLine). The box is out of the flow, so a change shifts nothing. One slide at a time;
// it turns every `rotateSeconds` while motion is allowed (ui/motion.ts: not under reduced motion, not while a game runs or
// the window is in the background), pauses on hover and focus, and its dots (arrow keys too) pick a slide.
import { useQuery } from "@tanstack/react-query";
import { ExternalLink } from "lucide-react";
import { Component, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type ReactNode, type RefObject } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import type { LastServer, LogicalSaveSlot, ReleaseEntry, WidgetSlide } from "../api/commands";
import { qk, useAppInfo, useDistribution, useSettings, useWindowActive } from "../api/hooks";
import {
  channelFeedEntry,
  currentBuildVersion,
  isSafeHttpsUrl,
  isSponsoredImageUrl,
  nextWidgetChangeMs,
  resolveWidgets,
  useStatusFeedSnapshot,
} from "../api/statusFeed";
import { useUpdate } from "../api/update";
import { rich, useT } from "../i18n";
import { fmtAgo } from "../ui";
import { motionAllowed } from "../ui/motion";
import "./playWidgets.css";

/** Fixed slide heights (playWidgets.css) and the room each needs above the arch's crown: its top inset, itself, a gap. */
export const WIDGET_SIZES = { full: 80, compact: 54 } as const;
const TOP = 10;
const GAP = 2;
/** The arch's frame (ui/KilnArch .k-arch-frame) draws its outer ring from about 4% below the top of its box. */
const CROWN = 0.04;
export type WidgetSize = "full" | "compact" | "none";

/** Which size fits `room` px between the card's top and the arch's crown. */
export function widgetSizeFor(room: number): WidgetSize {
  if (room >= TOP + WIDGET_SIZES.full + GAP) return "full";
  if (room >= TOP + WIDGET_SIZES.compact + GAP) return "compact";
  return "none";
}

/** The world played last (newest world slot) and the server joined last when it was someone else's (not this game's
 *  own hosted world, not a refused join). */
export function lastPlayedFrom(slots: readonly LogicalSaveSlot[] | null | undefined, server: LastServer | null | undefined) {
  let world: LogicalSaveSlot | null = null;
  for (const s of slots ?? []) {
    if (s.kind !== "world" || !Number.isFinite(Date.parse(s.modified))) continue;
    if (!world || Date.parse(s.modified) > Date.parse(world.modified)) world = s;
  }
  const joined = server && server.outcome !== "rejected" && !server.hosted && Number.isFinite(Date.parse(server.written))
    && (server.server.name?.trim() || server.server.address?.trim()) ? server : null;
  return { world, server: joined };
}

/** A release's summary as one plain line, for a feed without a headline (every release before 33.17): the summary is
 *  the first line of the release's Markdown notes, so links keep their words and `**` and backticks go. */
export function plainSummary(text: string | null | undefined): string | null {
  const line = (text ?? "").replace(/\[([^\]]*)\]\([^)]*\)/g, "$1").replace(/\*\*|__|`/g, "").replace(/\s+/g, " ").trim();
  return line || null;
}

type Shown =
  | { slide: WidgetSlide; kind: "news"; entry: ReleaseEntry }
  | { slide: WidgetSlide; kind: "lastPlayed"; world: LogicalSaveSlot | null; server: LastServer | null }
  | { slide: WidgetSlide; kind: "card" }
  | { slide: WidgetSlide; kind: "sponsored" };

/** The feed's channel, distribution and version for this launcher (the same as the live notices' LiveNoticeDock). */
function useTargetContext(nowMs: number) {
  const info = useAppInfo();
  const settings = useSettings();
  const distribution = useDistribution();
  const update = useUpdate();
  const snapshot = useStatusFeedSnapshot();
  const version = currentBuildVersion(info.data?.version, distribution === "direct" ? update?.beta : null);
  const fromSetting = distribution === "direct" ? settings.data?.updateChannel : null;
  const channel = (fromSetting === "stable" || fromSetting === "dev" || fromSetting === "beta" ? fromSetting : null)
    ?? snapshot?.effectiveChannel ?? (version.includes("-") ? "dev" : "stable");
  return { snapshot, ctx: { nowMs, channel, distribution, version } };
}

/** Nothing a feed carries may take Play down: a slot that fails to draw is left out (and tried again with the next
 *  feed snapshot), never the page's error screen. */
class QuietBoundary extends Component<{ children: ReactNode; resetKey: unknown }, { failed: boolean }> {
  state = { failed: false };
  static getDerivedStateFromError() {
    return { failed: true };
  }
  componentDidCatch(error: unknown) {
    console.warn("play widgets failed:", error);
  }
  componentDidUpdate(prev: { resetKey: unknown }) {
    if (this.state.failed && prev.resetKey !== this.props.resetKey) this.setState({ failed: false });
  }
  render() {
    return this.state.failed ? null : this.props.children;
  }
}

export function PlayWidgets({ gameId }: { gameId: string }) {
  const snapshot = useStatusFeedSnapshot();
  return <QuietBoundary resetKey={snapshot}><PlayWidgetsSlot gameId={gameId} /></QuietBoundary>;
}

function PlayWidgetsSlot({ gameId }: { gameId: string }) {
  const t = useT();
  const nav = useNavigate();
  const rootRef = useRef<HTMLElement>(null);
  const [nowMs, setNowMs] = useState(() => Date.now());
  const { snapshot, ctx } = useTargetContext(nowMs);
  const resolved = useMemo(() => resolveWidgets(snapshot?.feed, ctx), [snapshot, ctx.nowMs, ctx.channel, ctx.distribution, ctx.version]);
  const wantsLast = resolved.slides.some((s) => s.type === "lastPlayed");
  const slots = useQuery({ queryKey: qk.saveSlots(gameId), queryFn: () => api.savesSlots(gameId), enabled: wantsLast, staleTime: 60_000, retry: false });
  const server = useQuery({ queryKey: qk.lastServer(gameId), queryFn: () => api.lastServerGet(gameId), enabled: wantsLast, staleTime: 60_000, retry: false });
  const last = useMemo(() => lastPlayedFrom(slots.data, server.data), [slots.data, server.data]);

  // a slide's start or end while the launcher stays open, and "2 h ago" ageing: a fresh look each minute (and at the
  // next date the feed names), only while the window is in front
  const windowActive = useWindowActive((s) => s.active);
  useEffect(() => {
    if (!windowActive) return;
    setNowMs(Date.now());
    const id = setInterval(() => setNowMs(Date.now()), 60_000);
    const next = nextWidgetChangeMs(snapshot?.feed, Date.now());
    const soon = next !== null && next - Date.now() < 60_000 ? setTimeout(() => setNowMs(Date.now()), next - Date.now() + 50) : undefined;
    return () => { clearInterval(id); if (soon) clearTimeout(soon); };
  }, [windowActive, snapshot]);

  // each slide that has something to say, in order (news without a release on this channel, last played without a world
  // or a server, hide themselves)
  const shown = useMemo<Shown[]>(() => {
    const out: Shown[] = [];
    for (const slide of resolved.slides) {
      if (slide.type === "news") {
        const entry = channelFeedEntry(snapshot, ctx.channel);
        if (entry?.version) out.push({ slide, kind: "news", entry });
      } else if (slide.type === "lastPlayed") {
        if (last.world || last.server) out.push({ slide, kind: "lastPlayed", world: last.world, server: last.server });
      } else if (slide.type === "card" && slide.title?.trim()) {
        out.push({ slide, kind: "card" });
      } else if (slide.type === "sponsored" && slide.title?.trim()) {
        out.push({ slide, kind: "sponsored" });
      }
    }
    return out;
  }, [resolved.slides, snapshot, ctx.channel, last]);

  const size = useFitSize(rootRef, shown.length > 0);
  const [at, setAt] = useState(0);
  const index = shown.length ? at % shown.length : 0;
  const [hover, setHover] = useState(false);
  const [focus, setFocus] = useState(false);
  const paused = hover || focus;
  const rotating = shown.length > 1 && size !== "none" && !paused;

  // keep the same slide when the list changes under it (a slide that ends, the feed's next poll)
  const currentId = shown[index]?.slide.id;
  const lastId = useRef<string | undefined>(currentId);
  useEffect(() => {
    if (lastId.current && currentId !== lastId.current) {
      const keep = shown.findIndex((s) => s.slide.id === lastId.current);
      if (keep >= 0) { setAt(keep); return; }
    }
    lastId.current = currentId;
  }, [shown, currentId]);

  // one turn every rotateSeconds, timed from the slide that came last (a pick restarts it). Keyed by the slides' ids, not
  // the list: the list is new on every minute tick and feed snapshot, and restarting on those meant a 60 s rotation never
  // turned and a 31-59 s one turned late
  const shownKey = shown.map((s) => s.slide.id).join("\n");
  const shownRef = useRef(shown);
  shownRef.current = shown;
  useEffect(() => {
    if (!rotating) return;
    const id = setInterval(() => {
      if (!motionAllowed(rootRef.current)) return;
      setAt((i) => {
        const list = shownRef.current;
        if (!list.length) return i;
        const next = ((i % list.length) + 1) % list.length;
        lastId.current = list[next]?.slide.id;
        return next;
      });
    }, resolved.rotateSeconds * 1000);
    return () => clearInterval(id);
  }, [rotating, shownKey, index, resolved.rotateSeconds]);

  const dotsRef = useRef<HTMLDivElement>(null);
  const go = (i: number, focusDot = false) => {
    const n = (i + shown.length) % shown.length;
    lastId.current = shown[n]?.slide.id;
    setAt(n);
    if (focusDot) dotsRef.current?.querySelectorAll<HTMLButtonElement>("button")[n]?.focus();
  };
  const onKey = (e: ReactKeyboardEvent) => {
    if (e.key === "ArrowRight" || e.key === "ArrowLeft") {
      e.preventDefault();
      go(index + (e.key === "ArrowRight" ? 1 : -1), true);
    }
  };

  const baseId = useId();
  if (!shown.length) return null;
  const open = (url: string | null | undefined) => {
    if (isSafeHttpsUrl(url)) void api.appOpenUrl(url).catch(() => {});
  };

  return (
    <section
      ref={rootRef}
      className="k-pw"
      data-size={size}
      data-current={shown[index]?.kind}
      data-testid="play-widgets"
      hidden={size === "none"}
      aria-roledescription={t("playWidgets.roledescription")}
      aria-label={t("playWidgets.label")}
      onMouseEnter={() => setHover(true)}
      onMouseLeave={() => setHover(false)}
      onFocus={() => setFocus(true)}
      onBlur={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setFocus(false); }}
    >
      {/* polite only while it stands still: a turning carousel never talks over the page (APG carousel) */}
      <div className="k-pw-track" aria-live={rotating ? "off" : "polite"} aria-atomic="false">
        {shown.map((s, i) => (
          <div
            key={s.slide.id}
            id={`${baseId}-${i}`}
            className="k-pw-slide"
            role="group"
            aria-roledescription={t("playWidgets.slide")}
            aria-label={t("playWidgets.position", { n: i + 1, total: shown.length })}
            aria-hidden={i !== index || undefined}
            data-on={i === index || undefined}
            data-kind={s.kind}
            data-testid={`play-widget-${s.kind}`}
          >
            {s.kind === "news" ? (
              <SlideBody
                kicker={t("playWidgets.news.kicker")}
                title={t("playWidgets.news.title", { version: s.entry.version })}
                body={s.entry.headline?.trim() || plainSummary(s.entry.summary)}
                action={isSafeHttpsUrl(s.entry.notesUrl) ? { label: t("playWidgets.news.whatsNew"), external: true, url: s.entry.notesUrl, run: () => open(s.entry.notesUrl) } : null}
              />
            ) : s.kind === "lastPlayed" ? (
              <LastPlayedLine
                name={s.world ? worldName(s.world, t) : serverName(s.server!)}
                date={fmtAgo(s.world ? s.world.modified : s.server!.written, nowMs)}
                more={lastLine(s.world, s.server, t, nowMs)}
                dots={shown.length}
                saves={s.world ? { label: t("playWidgets.last.saves"), run: () => nav("/saves") } : null}
              />
            ) : s.kind === "sponsored" ? (
              <SponsoredSlide slide={s.slide} label={t("playWidgets.sponsored.label")} open={open} />
            ) : (
              <SlideBody
                kicker={s.slide.kicker?.trim() || null}
                title={s.slide.title!.trim()}
                body={s.slide.body?.trim() || null}
                action={s.slide.actionLabel?.trim() && isSafeHttpsUrl(s.slide.actionUrl)
                  ? { label: s.slide.actionLabel.trim(), external: true, url: s.slide.actionUrl, run: () => open(s.slide.actionUrl) }
                  : null}
              />
            )}
          </div>
        ))}
      </div>
      {shown.length > 1 && (
        <div className="k-pw-dots" ref={dotsRef} role="group" aria-label={t("playWidgets.pick")} onKeyDown={onKey}>
          {shown.map((s, i) => (
            <button
              key={s.slide.id}
              type="button"
              className="k-pw-dot"
              aria-label={t("playWidgets.show", { n: i + 1, total: shown.length })}
              aria-controls={`${baseId}-${i}`}
              aria-current={i === index || undefined}
              tabIndex={i === index ? 0 : -1}
              onClick={() => go(i)}
            />
          ))}
        </div>
      )}
    </section>
  );
}

function SlideBody({ kicker, title, body, action }: {
  kicker: ReactNode | null;
  title: string;
  body: ReactNode | null;
  action: { label: string; run: () => void; external?: boolean; title?: string; url?: string } | null;
}) {
  return (
    <>
      {kicker && <p className="k-pw-kicker">{kicker}</p>}
      <div className="k-pw-head">
        <p className="k-pw-title" title={title}>{title}</p>
        {action && (
          <button type="button" className="k-pw-action" data-menu-link={action.url} title={action.title} onClick={action.run}>
            <span>{action.label}</span>
            {action.external && <ExternalLink size={12} aria-hidden />}
          </button>
        )}
      </div>
      {body && <p className="k-pw-body" title={typeof body === "string" ? body : undefined}>{body}</p>}
    </>
  );
}

/** The least of a long name that still says which world it is: with less room than this the date goes. */
const NAME_LEAST = 84;

/** Last played in one line: "Last played: <world> - <date>" and Saves at the right. The name gives way first ("…", whole
 *  in the tooltip, with the server joined last); the date goes when the name is whole without it, or would be shorter than
 *  NAME_LEAST beside it. Label and Saves are never cut.
 *  Both texts are in the page and CSS shows one, so the languages order the parts as they need. */
function LastPlayedLine({ name, date, more, dots, saves }: {
  name: string;
  date: string;
  more: string;
  dots: number;
  saves: { label: string; run: () => void } | null;
}) {
  const ref = useRef<HTMLParagraphElement>(null);
  useIsoLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const fit = () => {
      // measured with the date in place; the line's own width never depends on which text shows (flex: 1 1 0)
      el.removeAttribute("data-short");
      const cut = (n: HTMLElement | null) => !!n && n.scrollWidth > n.clientWidth + 1;
      const beside = el.querySelector<HTMLElement>(".k-pw-line-dated .k-pw-line-name");
      if (!beside || el.clientWidth <= 0 || !cut(beside)) return;
      const least = beside.clientWidth < NAME_LEAST;
      el.setAttribute("data-short", "");
      if (!least && cut(el.querySelector(".k-pw-line-short .k-pw-line-name"))) el.removeAttribute("data-short");
    };
    fit();
    const ro = typeof ResizeObserver === "function" ? new ResizeObserver(fit) : null;
    ro?.observe(el);
    // a font that arrives late changes the words' width, not the line's
    let live = true;
    void document.fonts?.ready.then(() => { if (live) fit(); });
    return () => { live = false; ro?.disconnect(); };
  });
  const world = <span className="k-pw-line-name">{name}</span>;
  return (
    <div className="k-pw-one" style={dots > 1 ? { paddingInlineEnd: dots * 18 + 4 } : undefined}>
      <p className="k-pw-line" ref={ref} title={`${name}\n${more}`}>
        <span className="k-pw-line-dated">{rich("playWidgets.last.line", { world, date: <span className="k-pw-line-date">{date}</span> })}</span>
        <span className="k-pw-line-short">{rich("playWidgets.last.lineShort", { world })}</span>
      </p>
      {saves && <button type="button" className="k-pw-action" onClick={saves.run}><span>{saves.label}</span></button>}
    </div>
  );
}

/** A sponsored slide (owner, 33.17: "that widget slot should also be reserved for an ad spot"): the launcher's own
 *  "Sponsored" label and the link's domain on the kicker line, the feed's plain text and link, and a picture only from
 *  Frostdev's hosts (isSponsoredImageUrl; the CSP's img-src allows no other remote host but Nexus's).
 *
 *  No tracking: the launcher never reports that a sponsored slide was shown or clicked, and opens its link exactly as the
 *  feed gives it, with no ids or parameters added. Its picture loads with the carousel (every slide is in the page; only
 *  the shown one is visible), not when the slide turns up or is clicked, and without a referrer. */
function SponsoredSlide({ slide, label, open }: { slide: WidgetSlide; label: string; open: (url: string) => void }) {
  const [failed, setFailed] = useState<string | null>(null);
  const url = slide.actionLabel?.trim() && isSafeHttpsUrl(slide.actionUrl) ? slide.actionUrl : null;
  const domain = url ? new URL(url).hostname : null;
  const image = isSponsoredImageUrl(slide.imageUrl) && slide.imageUrl !== failed ? slide.imageUrl : null;
  return (
    <>
      {image && (
        <img className="k-pw-sp-img" src={image} alt="" width={52} height={52} decoding="async" referrerPolicy="no-referrer"
          draggable={false} onError={() => setFailed(image)} data-testid="play-widget-sponsored-image" />
      )}
      <div className="k-pw-sp-text">
        <SlideBody
          kicker={<><span className="k-pw-sp-label">{label}</span>{domain && <span className="k-pw-sp-domain">{domain}</span>}</>}
          title={slide.title?.trim() ?? ""}
          body={slide.body?.trim() || null}
          action={url ? { label: slide.actionLabel!.trim(), external: true, title: url, url, run: () => open(url) } : null}
        />
      </div>
    </>
  );
}

type TFn = ReturnType<typeof useT>;

function worldName(w: LogicalSaveSlot, t: TFn): string {
  const name = w.displayName?.trim();
  if (name) return name;
  return typeof w.slotIndex === "number" ? t("playWidgets.last.world", { n: w.slotIndex + 1 }) : w.primaryFile;
}

function serverName(s: LastServer): string {
  return s.server.name?.trim() || s.server.address?.trim() || "";
}

/** "Played 2 h ago · Joined Ember Isles yesterday" (whichever the slide knows). */
function lastLine(world: LogicalSaveSlot | null, server: LastServer | null, t: TFn, nowMs: number): string {
  const parts: string[] = [];
  if (world) parts.push(t("playWidgets.last.played", { ago: fmtAgo(world.modified, nowMs) }));
  if (server) {
    parts.push(world
      ? t("playWidgets.last.joinedServer", { server: serverName(server), ago: fmtAgo(server.written, nowMs) })
      : t("playWidgets.last.joined", { ago: fmtAgo(server.written, nowMs) }));
  }
  return parts.join(" · ");
}

const useIsoLayoutEffect = typeof window !== "undefined" ? useLayoutEffect : useEffect;

/** The size that fits between Play's card top and the arch's crown (and a game picker over it), measured on every
 *  change of the card, the hearth or the arch. */
function useFitSize(rootRef: RefObject<HTMLElement>, active: boolean): WidgetSize {
  const [size, setSize] = useState<WidgetSize>("none");
  useIsoLayoutEffect(() => {
    if (!active) return;
    const el = rootRef.current;
    const card = el?.parentElement;
    if (!el || !card) return;
    const measure = () => {
      const top = card.getBoundingClientRect().top;
      const marks: number[] = [];
      card.querySelectorAll<HTMLElement>(".k-d6-arch").forEach((arch) => {
        const frame = arch.querySelector(".k-arch-frame");
        const r = (frame ?? arch).getBoundingClientRect();
        // the arch grows in from 94%, on its foot (newLook-motion.css k-arch-reveal): its layout height, not the moment's,
        // or a page just opened would find more room than there is
        const height = (frame?.parentElement ?? arch).offsetHeight;
        if (r.height > 0) marks.push(r.bottom - height * (1 - CROWN));
      });
      card.querySelectorAll<HTMLElement>(".k-d6-install-pick").forEach((pick) => {
        const r = pick.getBoundingClientRect();
        if (r.height > 0) marks.push(r.top);
      });
      // no arch drawn (yet): nothing to stand above, so the slot waits
      setSize(marks.length ? widgetSizeFor(Math.min(...marks) - top) : "none");
    };
    measure();
    const ro = typeof ResizeObserver === "function" ? new ResizeObserver(measure) : null;
    ro?.observe(card);
    card.querySelectorAll(".k-d6-hero, .k-d6-arch, .k-arch-frame").forEach((n) => ro?.observe(n));
    // the blocks under the hearth too: a row that comes late (Memory, read after the page shows) moves the arch up
    // without changing its size
    const seen = new Set<Element>([el]);
    const watchBlocks = () => { for (const n of card.children) if (!seen.has(n)) { seen.add(n); ro?.observe(n); } };
    watchBlocks();
    // the game picker comes and goes inside the hero without resizing anything (a second install added from Play's own
    // menu): look again then, or the plaque (above the hero) would cover the picker until the next resize
    const mo = typeof MutationObserver === "function" ? new MutationObserver(measure) : null;
    card.querySelectorAll(".k-d6-hero").forEach((n) => mo?.observe(n, { childList: true }));
    const blocks = typeof MutationObserver === "function" ? new MutationObserver(() => { watchBlocks(); measure(); }) : null;
    blocks?.observe(card, { childList: true });
    window.addEventListener("resize", measure);
    return () => { ro?.disconnect(); mo?.disconnect(); blocks?.disconnect(); window.removeEventListener("resize", measure); };
  }, [active]);
  return size;
}
