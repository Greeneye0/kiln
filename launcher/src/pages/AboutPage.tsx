// /about: the lockup, a quiet Support Kiln line (Ko-fi), versions, the credits (CREDITS.md) and the launcher's own third-party pieces.
// (33.12 Round 4 E5) Hearth Dusk's maker's mark: the launcher's version, activated 5 times within 3 s (or palette
// `smith`), turns into a brass seal "Forged {date} · {version}"; a click on it, or leaving About, turns it back.
import { useEffect, useLayoutEffect, useRef } from "react";
import * as api from "../api/commands";
import { useAppInfo, useDistribution } from "../api/hooks";
import { SupportKiln } from "../components/SupportKiln";
import { NexusVersionsLink, UpdateAboutLine } from "../components/UpdateSettings";
import { formatLocale, useT, type TFunction } from "../i18n";
import { KeyValue, Lockup, Page, SplitPage } from "../ui";
import { EASE_OUT, animateGated, motionAllowed } from "../ui/motion";
import { forgeFlecks, ring } from "../ui/forgeFx";
import { buildDateOf, makerClick, useMakersMark } from "../shell/forgeEggs";
import credits from "../../../CREDITS.md?raw";

export interface Credit { project: string; url: string | null; who: string; what: string }

/** The table rows of CREDITS.md, markdown links reduced to text (+ the first https URL). */
export function parseCredits(md: string): { rows: Credit[]; notes: string[] } {
  const rows: Credit[] = [];
  const notes: string[] = [];
  const text = (s: string) => s.replace(/\[([^\]]+)\]\([^)]+\)/g, "$1").replace(/`([^`]+)`/g, "$1").trim();
  const lines = md.split("\n");
  for (let i = 0; i < lines.length; i++) {
    const ln = lines[i].trim();
    const next = (lines[i + 1] ?? "").trim();
    if (ln.startsWith("|")) {
      if (/^\|\s*-/.test(ln) || /^\|\s*-/.test(next)) continue;
      const cells = ln.split("|").slice(1, -1);
      if (cells.length >= 3) rows.push({ project: text(cells[0]), url: /\((https:[^)]+)\)/.exec(cells[0])?.[1] ?? null, who: text(cells[1]), what: text(cells[2]) });
    } else if (ln && !ln.startsWith("#") && !ln.startsWith("Kiln builds on")) notes.push(text(ln));
  }
  return { rows, notes };
}

/** The launcher's own third-party pieces and their licences (names stay as they are). */
const launcherPieces = (t: TFunction): [string, string][] => [
  ["Fraunces, Grenze Gotisch, Alegreya Sans, Alegreya Sans SC, Inconsolata", "SIL Open Font License 1.1"],
  [t("about.lucideIcons"), "ISC"],
  ["React, TanStack Query, TanStack Virtual, zustand", "MIT"],
  ["Tauri", t("about.mitOrApache")],
];

/** A layout effect in the window (the flip starts with the mark's first frame), an effect elsewhere (unit tests render
 *  About on the server). */
const useIsoLayoutEffect = typeof window !== "undefined" ? useLayoutEffect : useEffect;

/** The launcher's version, and E5's maker's mark in its place. A plain button: the version reads as before (Classic too;
 *  the clicks do something in Hearth Dusk only). The flip and the stamp run where ui/motion.ts allows motion; elsewhere
 *  the mark simply shows (newLook-eggs.css: a 120 ms crossfade at most). */
function MakersVersion({ version, kiln }: { version?: string; kiln?: string }) {
  const t = useT();
  const mark = useMakersMark();
  const el = useRef<HTMLButtonElement>(null);
  const shown = useRef(false);
  useIsoLayoutEffect(() => {
    const b = el.current;
    const was = shown.current;
    shown.current = mark;
    if (!b || mark === was || !motionAllowed(b)) return;
    animateGated(b, [{ transform: "perspective(420px) rotateX(-90deg)" }, { transform: "perspective(420px) rotateX(0deg)" }], { duration: 300, easing: EASE_OUT });
    if (!mark) return;
    const seal = b.querySelector<HTMLElement>(".k-maker-seal");
    if (!seal) return;
    animateGated(seal, [{ transform: "scale(1.35)" }, { transform: "scale(1)" }], { duration: 220, delay: 280, easing: EASE_OUT, fill: "backwards" });
    const r = seal.getBoundingClientRect();
    forgeFlecks(ring(r.left + r.width / 2, r.top + r.height / 2, 6, r.width * .75).map((f) => ({ ...f, delay: 420 })), seal);
  }, [mark]);
  const v = version ?? "-";
  const date = buildDateOf(version, kiln);
  const forged = date
    ? t("newLook.egg.forged", { date: date.toLocaleDateString(formatLocale(), { year: "numeric", month: "long", day: "numeric" }), version: v })
    : t("newLook.egg.forgedUndated", { version: v });
  return (
    <button ref={el} type="button" className="k-egg-ver" data-mark={mark ? "" : undefined} data-testid="about-version" onClick={makerClick}>
      {mark ? (
        <span className="k-maker-mark" data-testid="maker-mark">
          <span className="k-maker-seal" aria-hidden="true"><i /></span>
          <span className="k-maker-words">{forged}</span>
        </span>
      ) : <span className="k-mono">{v}</span>}
    </button>
  );
}

export default function AboutPage() {
  const t = useT();
  const info = useAppInfo();
  const dist = useDistribution();
  const { rows, notes } = parseCredits(credits);
  const i = info.data;
  return (
    <Page fill>
      <SplitPage aside={<>
        <span className="k-label" style={{ fontSize: 16 }}>{t("about.version")}</span>
        <KeyValue rows={[
          [t("about.launcher"), <MakersVersion version={i?.version} kiln={i?.kiln} />],
          ["Kiln", <span className="k-mono">{i?.kiln ?? "-"}</span>],
          i?.commit && [t("about.commit"), <span className="k-mono">{i.commit}</span>],
          [t("about.platform"), i ? `${i.platform} ${i.arch}` : "-"],
          // the Nexus Mods build does not update itself: where new versions are, nothing else (api/distribution.ts)
          dist === "nexus" ? [t("about.newVersions"), <NexusVersionsLink />] : [t("about.updates"), dist === "direct" ? <UpdateAboutLine /> : "-"],
          i?.mock && [t("about.backend"), t("about.browserMock")],
        ]} />
        {i?.dataDir && <><span className="k-label" style={{ fontSize: 16, marginTop: 6 }}>{t("about.data")}</span><span className="k-mono" style={{ fontSize: 14.5, overflowWrap: "anywhere" }}>{i.dataDir}</span></>}
        <span className="k-label" style={{ fontSize: 16, marginTop: 6 }}>{t("about.launcherUses")}</span>
        {launcherPieces(t).map(([a, b]) => <div key={a}><div style={{ fontSize: 16 }}>{a}</div><div className="k-hint">{b}</div></div>)}
      </>}>
        <header className="k-page-head">
          <div>
            <h1 className="k-page-title" style={{ lineHeight: 0, padding: "6px 0 10px" }}><Lockup height={56} title="Kiln" /></h1>
            <p className="k-page-sub">{t("about.tagline")}</p>
            <SupportKiln />
          </div>
        </header>
        <section className="k-card" style={{ flex: 1, minHeight: 0 }}>
          <header className="k-card-head"><div className="k-card-titles"><h2 className="k-card-title">{t("about.credits")}</h2><span className="k-card-sub">{t("about.creditsFrom")}</span>
            {/* (33.12 Round 4 E5) a dim hint for the curious, Hearth Dusk only (newLook-eggs.css) */}
            <span className="k-egg-hint" data-testid="about-egg-hint">{t("newLook.egg.hint")}</span></div></header>
          <div className="k-scroll" style={{ paddingBottom: 16 }}>
            <div className="k-list">
              {rows.map((r) => (
                <div key={r.project} className="k-list-item" style={{ alignItems: "baseline", flexWrap: "wrap", rowGap: 0, padding: "8px 0" }}>
                  {r.url ? <button type="button" className="k-link" style={{ fontSize: 17 }} data-menu-link={r.url} onClick={() => api.appOpenUrl(r.url!).catch(() => {})}>{r.project}</button> : <span className="k-item-title">{r.project}</span>}
                  <span className="k-muted" style={{ fontSize: 15 }}>{r.who}</span>
                  <span className="k-hint" style={{ flexBasis: "100%" }}>{r.what}</span>
                </div>
              ))}
            </div>
            {notes.map((n) => <p key={n} className="k-hint" style={{ marginTop: 10 }}>{n}</p>)}
          </div>
        </section>
      </SplitPage>
    </Page>
  );
}
