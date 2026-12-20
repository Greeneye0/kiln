// Current build + runtime availability, shared by Play and the dedicated server overview. Read-only.
// (0.2.0-dev.33.12 owner review) Hearth Dusk's Play shows it as one compact row of the command card's status stack
// (`compact`): the state and the count on the line, the same feature list in a popover above it (click or Enter; Escape,
// a click elsewhere or the button again close it). Classic and the server overview keep the panel.
import { useEffect, useId, useRef, useState } from "react";
import { ChevronDown } from "lucide-react";
import { useT } from "../i18n";
import type { CapabilityRow } from "../api/commands";
import { StatusPill } from "../ui";
import { featureDisplayName, type PartialMode } from "../shell/partialMode";
import "./build-features.css";

export function BuildFeatures({ view, compact = false }: { view: PartialMode; compact?: boolean }) {
  const t = useT();
  const label = view.state === "verified" ? t("buildFeatures.verified") : view.state === "unverified" ? t("buildFeatures.unverified")
    : view.state === "holds" ? t("buildFeatures.holds") : t("buildFeatures.unknown");
  if (compact) return <BuildFeaturesRow view={view} label={label} />;
  const count = view.off?.length;
  return <section className="k-build-features" aria-label={t("buildFeatures.title")}>
    <div className="k-build-features-head">
      <span>{t("buildFeatures.title")}</span>
      <StatusPill tone={view.state === "verified" ? "ok" : view.state === "unknown" ? "idle" : "warn"}>{label}</StatusPill>
      {count === 0 && <span>{t("buildFeatures.off", { count })}</span>}
      {view.side !== "server" && view.pending > 0 && <small>{t("buildFeatures.pending", { count: view.pending })}</small>}
    </div>
    <BuildFeaturesBody view={view} />
  </section>;
}

/** What the panel says under its head: safe idle, the off list (or why there is none), the features this version of
 *  Kiln does not build (0.2.0-dev.33.22, collapsed and apart from holds), the other side's features. */
function BuildFeaturesBody({ view, open = false }: { view: PartialMode; open?: boolean }) {
  const t = useT();
  const count = view.off?.length;
  return <>
    {view.safeIdle && <p>{t("buildFeatures.safeIdle", { reason: view.safeIdle })}</p>}
    {view.readError && <p>{view.readError}</p>}
    {view.off === null && !view.readError && <p>{view.live ? t("buildFeatures.missingRun") : t("buildFeatures.missing")}</p>}
    {view.off && !!count && <details open={open || undefined}>
      <summary>{t("buildFeatures.off", { count })} <span>{t("buildFeatures.details")}</span></summary>
      <p>{t("buildFeatures.scope")}</p>
      <FeatureRows rows={view.off} />
    </details>}
    {view.side === "server" && view.pending > 0 && <p>{t("buildFeatures.pending", { count: view.pending })}</p>}
    {view.notInVersion.length > 0 && <details>
      <summary>{t("buildFeatures.notInVersion")}
        <span>{t("buildFeatures.notInVersionCount", { count: view.notInVersion.length })}</span></summary>
      <p>{t("buildFeatures.notInVersionScope")}</p>
      <FeatureRows rows={view.notInVersion} />
    </details>}
    {view.otherSide.length > 0 && <details>
      <summary>{t(view.side === "server" ? "buildFeatures.clientFeatures" : "buildFeatures.serverFeatures")}
        <span>{t("buildFeatures.otherSideCount", { count: view.otherSide.length })}</span></summary>
      <FeatureRows rows={view.otherSide} />
    </details>}
  </>;
}

/** Hearth Dusk: one status row (a dot, "Build & features", the state, the count) whose button opens the panel's body above
 *  it. The region keeps its name, so the panel is found the same way in both looks. */
function BuildFeaturesRow({ view, label }: { view: PartialMode; label: string }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLElement>(null);
  const btn = useRef<HTMLButtonElement>(null);
  const popId = useId();
  const count = view.off?.length ?? null;
  const tone = view.safeIdle || view.readError != null ? "err" : view.state === "verified" && count === 0 ? "ok" : "warn";
  const value = count ? t("buildFeatures.off", { count })
    : view.off === null ? t("buildFeatures.notReported")
    : view.side !== "server" && view.pending > 0 ? t("buildFeatures.pending", { count: view.pending })
    : t("buildFeatures.off", { count: 0 });
  useEffect(() => {
    if (!open) return;
    const down = (e: PointerEvent) => { if (!root.current?.contains(e.target as Node)) setOpen(false); };
    const key = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.preventDefault();
      setOpen(false);
      btn.current?.focus({ preventScroll: true });
    };
    document.addEventListener("pointerdown", down, true);
    document.addEventListener("keydown", key);
    return () => { document.removeEventListener("pointerdown", down, true); document.removeEventListener("keydown", key); };
  }, [open]);
  return <section ref={root} className="k-build-features k-d6-build" aria-label={t("buildFeatures.title")} data-testid="play-build-features">
    <button ref={btn} type="button" className={"k-d6-stat-btn k-d6-build-btn" + (open ? " open" : "")} aria-expanded={open} aria-controls={popId}
      onClick={() => setOpen((o) => !o)}>
      <i className={`k-d6-dot ${tone}`} aria-hidden />
      <span className="k-d6-stat-label">{t("buildFeatures.title")}</span>
      <span className={`k-d6-build-state k-tone-${tone}`}>{label}</span>
      <span className="k-d6-stat-val k-d6-build-val">{value}<ChevronDown size={14} aria-hidden className="k-d6-build-chev" /></span>
    </button>
    <div id={popId} className="k-d6-build-pop" hidden={!open}>
      {open && <>
        <div className="k-build-features-head">
          <span>{t("buildFeatures.title")}</span>
          <StatusPill tone={view.state === "verified" ? "ok" : view.state === "unknown" ? "idle" : "warn"}>{label}</StatusPill>
          {view.side !== "server" && view.pending > 0 && <small>{t("buildFeatures.pending", { count: view.pending })}</small>}
        </div>
        <BuildFeaturesBody view={view} open />
      </>}
    </div>
  </section>;
}

function FeatureRows({ rows }: { rows: CapabilityRow[] }) {
  const t = useT();
  return <ul className="k-build-features-list">
    {rows.map((row) => <li key={row.name}>
      <div><b>{featureDisplayName(row.name)}</b><code>{row.name}</code></div>
      <p>{row.reasonText?.trim() ? row.reasonText : t("buildFeatures.noReason", { reason: row.reason })}</p>
    </li>)}
  </ul>;
}
