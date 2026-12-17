import type { ReactNode } from "react";
import { Link, useInRouterContext, useLocation } from "react-router-dom";
import type { FoundReport, Profile } from "../api/commands";
import { sfSelfHostedFile, sfSelfHostedText } from "../shell/sfSelfHosted";
import { useT } from "../i18n";
import { Banner } from "../ui";

function DeckRouteFlag({ children }: { children: (deck: boolean) => ReactNode }) {
  const { pathname } = useLocation();
  return <>{children(pathname.startsWith("/deck"))}</>;
}

export function SfSelfHostedNotice({ profile, found }: { profile: Profile | null; found?: FoundReport }) {
  const t = useT();
  const inRouter = useInRouterContext();
  const file = sfSelfHostedFile(profile, found);
  if (!file) return null;
  const render = (deck: boolean) => (
    <div className={deck ? "deck-banner-wrap" : undefined} style={{ flexShrink: 0, overflowWrap: "anywhere" }}>
      <Banner
        tone="warn"
        title={t("sfSelfHostedNotice.title")}
        fold={`sf-self-hosted:${file.toLowerCase()}`}
        actions={
          file.toLowerCase() === "dinput8.dll" ? (
            <Link className="k-link" to={deck ? "/deck/kiln" : "/runtime"} data-deck-id={deck ? "sf-self-hosted-manage" : undefined}>
              {t("sfSelfHostedNotice.manage")}
            </Link>
          ) : undefined
        }
      >
        {sfSelfHostedText(file)}
      </Banner>
    </div>
  );
  return inRouter ? <DeckRouteFlag>{render}</DeckRouteFlag> : render(false);
}
