// The start's bar on the Play page (and the bar alone on the Deck's Home): the running step's line (a status), the bar
// (a progressbar with the step and the time left as its text), the time left or the first start's sentence (where the
// number comes from on hover), and, where there is room, every step: the done ones with what they took, the running
// one, the ones to come with what they usually take. shell/startProgress.ts has the words. `action` sits after the time
// left, on its line when there is room (Play's "Stop waiting" while Steam has not started the game).
import type { ReactNode } from "react";
import type { PreStart, StartTimeline } from "../api/commands";
import { displayStepLabel, isDataDecodeStep, startWords, stepTime } from "./startProgress";
import { useT } from "../i18n";

export function StartBar({ t: tl, words, className = "k-start-bar" }: { t: StartTimeline; words: ReturnType<typeof startWords>; className?: string }) {
  const t = useT();
  return (
    <div className={className + (words.first ? " by-steps" : "")} role="progressbar" aria-label={t("shell.startPanel.barAria")} aria-valuemin={0} aria-valuemax={100}
      aria-valuenow={words.pct} aria-valuetext={words.valueText} data-phase={tl.phase}>
      <i style={{ width: `${Math.max(1.5, words.pct)}%` }} />
    </div>
  );
}

export function StartProgress({ t: tl, prep, action }: { t: StartTimeline; prep?: PreStart | null; action?: ReactNode }) {
  const t = useT();
  const words = startWords(tl, prep);
  const steps = tl.steps.filter((s) => s.state !== "skipped");
  return (
    <div className="k-start" data-testid="start-progress">
      <p className="k-hero-say k-start-line" role="status" title={words.line}>{words.line}</p>
      <StartBar t={tl} words={words} />
      <div className="k-start-leftrow">
        <p className={"k-start-left" + (tl.estimate.slow ? " k-tone-warn" : "")} title={words.basis ?? undefined} data-testid="start-left">
          {words.left}
          {words.basis && <span className="k-start-basis"> {words.basis}.</span>}
        </p>
        {action}
      </div>
      <ol className="k-start-steps" aria-label={t("shell.startPanel.stepsAria")}>
        {steps.map((s) => (
          <li key={s.id} className={`k-start-step is-${s.state}`} aria-current={s.state === "running" ? "step" : undefined}>
            <span className="k-start-dot" aria-hidden />
            <span className="k-start-name">{
              s.state === "running"
                ? displayStepLabel(s)
                : s.state === "done" && s.id === "cook"
                  ? t("shell.startPanel.cookingMods")
                  : isDataDecodeStep(s)
                    ? t("shell.startProgress.dataDecodeStep")
                    : s.label
            }</span>
            <span className="k-start-time">{stepTime(s)}</span>
          </li>
        ))}
      </ol>
    </div>
  );
}
