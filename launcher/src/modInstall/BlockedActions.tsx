// The one button a mod without Update can have, in the windows.
import { useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import * as commands from "../api/commands";
import { useT } from "../i18n";
import { safeExternalUrl } from "../pages/mods/details";
import { checkNow } from "../shell/modUpdates";
import { Button, toast } from "../ui";
import type { Blocked } from "./api";
import { closeWindow, manage, type Target } from "./flows";

export function BlockedActions({ at, blocked: b, onChecked }: { at: Target; blocked: Blocked; onChecked?: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const page = b.pageUrl ? safeExternalUrl(b.pageUrl) : null;
  const go = (to: string) => { closeWindow(); navigate(to); };
  const button =
    b.why === "not-checked" ? <Button size="s" onClick={() => void checkNow(qc).then(onChecked)}>{t("modInstall.checkAgain")}</Button>
    : b.why === "needs-newer-kiln" && b.kiln ? <Button size="s" onClick={() => go(b.kiln === "game" ? "/runtime" : "/settings#updates")}>{t("modInstall.updateKiln")}</Button>
    : b.why === "pinned" ? <Button size="s" onClick={() => void manage(qc, at.profile, b, true).then(onChecked)}>{t("modInstall.manageMyself")}</Button>
    : page && (b.why === "no-checksum" || b.why === "not-premium" || b.why === "unavailable")
      ? <Button size="s" onClick={() => void commands.appOpenUrl(page).catch((e) => toast.error(e))}>{t("modInstall.openPage")}</Button>
      : null;
  return button && <div className="k-mi-actions">{button}</div>;
}
