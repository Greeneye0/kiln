// (0.2.0-dev.33.12) "Kiln has a new look." The one-time card on Play for a player who never chose a look and now sees
// Hearth Dusk, the release default: Keep it (answered; no choice is written, so the look keeps following the default)
// or Use Classic (an explicit Classic Hearth, kept across releases). Either answer hides it for good
// (LauncherSettings.newLookIntroSeen). Self-contained: PlayPage's Hearth Dusk banner stack renders <NewLookWelcome />;
// it renders nothing for anyone else (a chosen look, a `?look=` preview, Classic, settings not loaded yet).
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { useT } from "../i18n";
import { Button } from "../ui";
import { dismissNewLookIntro, setNewLook, useNewLookIntro } from "../shell/newLook";

export function NewLookWelcome() {
  const t = useT();
  const qc = useQueryClient();
  const show = useNewLookIntro();
  const [busy, setBusy] = useState(false);
  if (!show) return null;
  const answer = (classic: boolean) => {
    setBusy(true);
    void (classic ? setNewLook(qc, false) : dismissNewLookIntro(qc)).finally(() => setBusy(false));
  };
  return (
    <section className="k-nl-welcome" role="region" aria-labelledby="k-nl-welcome-title" data-testid="new-look-welcome">
      <span className="k-nl-welcome-mark" aria-hidden="true">
        <svg viewBox="0 0 20 20" focusable="false"><path d="M10 2l6 8-6 8-6-8z" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinejoin="round" /><path d="M10 6.5l3 3.5-3 3.5-3-3.5z" fill="currentColor" /></svg>
      </span>
      <div className="k-nl-welcome-text">
        <h2 id="k-nl-welcome-title" className="k-nl-welcome-title">{t("newLook.welcome.title")}</h2>
        <p className="k-nl-welcome-body">{t("newLook.welcome.body")}</p>
      </div>
      <div className="k-nl-welcome-actions">
        <Button variant="primary" size="s" disabled={busy} onClick={() => answer(false)} data-testid="new-look-keep">
          {t("newLook.welcome.keep")}
        </Button>
        <Button size="s" disabled={busy} onClick={() => answer(true)} data-testid="new-look-classic">
          {t("newLook.welcome.classic")}
        </Button>
      </div>
    </section>
  );
}
