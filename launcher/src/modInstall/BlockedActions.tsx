// The one button a mod without Update can have, in the windows.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useLocation, useNavigate } from "react-router-dom";
import * as commands from "../api/commands";
import { useT } from "../i18n";
import { safeExternalUrl } from "../pages/mods/details";
import { checkNow } from "../shell/modUpdates";
import { Button, toast } from "../ui";
import { keyOf, serverOf, type Blocked } from "./api";
import { askPage, closeWindow, detailsOf, manage, type Target } from "./flows";
import { useOnDeck } from "./Frame";

/** `all`: every mod the button is for, when one line stands for many. `first`: the Deck's page starts on the button.
 *  `moved`: its update source moved, which another check does not change: the mod's details have the button that
 *  confirms the new one (the Deck: its page). */
export function BlockedActions({ at, blocked: b, all = [b], onChecked, first, moved }: {
  at: Target; blocked: Blocked; all?: Blocked[]; onChecked?: () => void; first?: boolean; moved?: boolean;
}) {
  const t = useT();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const deck = useOnDeck();
  const { pathname } = useLocation();
  const [busy, setBusy] = useState(false);
  const open = useRef(true);
  useEffect(() => { open.current = true; return () => { open.current = false; }; }, []);
  /** Then the window looks again, unless it was closed meanwhile. */
  const then = (work: Promise<void>) => {
    setBusy(true);
    void work.finally(() => { if (open.current) { setBusy(false); onChecked?.(); } });
  };
  const page = b.pageUrl ? safeExternalUrl(b.pageUrl) : null;
  const server = serverOf(at.profile);
  const go = (to: string) => { closeWindow(); navigate(to); };
  const start = first ? { "data-deck-autofocus": "" } : {};
  const button =
    moved ? <Button size="s" onClick={() => {
      if (!deck) return go(detailsOf(keyOf(b)));
      if (!/^\/deck(\/mods)?\/?$/.test(pathname)) navigate("/deck/mods");
      askPage(keyOf(b));
    }}>{t("newLook.deck.modDetails")}</Button>
    : b.why === "not-checked" ? <Button {...start} size="s" loading={busy} onClick={() => then(checkNow(qc, all.map(keyOf)))}>{t("modInstall.checkAgain")}</Button>
    // (a server's Kiln is updated on the server's own page; only a launcher update is the same for both)
    : b.why === "needs-newer-kiln" && b.kiln ? <Button {...start} size="s" onClick={() => go(b.kiln === "game" ? (server ? `/servers/${encodeURIComponent(server)}` : deck ? "/deck/kiln" : "/runtime") : deck ? "/deck/settings" : "/settings#updates")}>{t("modInstall.updateKiln")}</Button>
    : b.why === "pinned" ? <Button {...start} size="s" loading={busy} onClick={() => then(manage(qc, at.profile, b, true))}>{t("modInstall.manageMyself")}</Button>
    : page && (b.why === "no-checksum" || b.why === "not-premium" || b.why === "unavailable")
      ? <Button {...start} size="s" onClick={() => void commands.appOpenUrl(page).catch((e) => toast.error(e))}>{t("modInstall.openPage")}</Button>
      : null;
  return button && <div className="k-mi-actions">{button}</div>;
}
