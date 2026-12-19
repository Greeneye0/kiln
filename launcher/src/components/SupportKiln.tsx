// About's "Support Kiln": one sentence and one button that opens Kiln's Ko-fi page in the browser (app_open_url, like
// every other link in the launcher; nothing is fetched). Kiln is free and open source and this is the only place the
// launcher mentions supporting it: no pop-up, no reminder, no badge elsewhere.
import * as api from "../api/commands";
import { useT } from "../i18n";
import { Button, toast } from "../ui";

/** Kiln's Ko-fi page (the same link as frostdev.io, the README and GitHub's Sponsor button). */
export const KOFI_PAGE = "https://ko-fi.com/frostdev_ops";

export function SupportKiln() {
  const t = useT();
  return (
    <div data-testid="support-kiln" style={{ display: "flex", flexWrap: "wrap", alignItems: "center", gap: "8px 14px", marginTop: 12 }}>
      <p className="k-hint" style={{ margin: 0, maxWidth: "52ch" }}>{t("about.supportText")}</p>
      <Button size="s" data-testid="support-kiln-link" title={KOFI_PAGE} data-menu-link={KOFI_PAGE} onClick={() => void api.appOpenUrl(KOFI_PAGE).catch((e) => toast.error(e))}>
        {t("about.supportKiln")}
      </Button>
    </div>
  );
}
