// Deck Settings' two rows for the usage counts (src-tauri/src/usage_counts.rs): the switch, and what was last sent with
// what it holds, in a screen of its own (the desktop's are in pages/settings/sections/Online.tsx; the words are the
// same).
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import * as api from "../api/commands";
import { useSettings } from "../api/hooks";
import { useT } from "../i18n";
import { saveSettings } from "./mode";
import { DeckButton, Dialog, Row, Word } from "./ui";

export function DeckUsageRows() {
  const t = useT();
  const qc = useQueryClient();
  const settings = useSettings();
  const [open, setOpen] = useState(false);
  const on = settings.data?.usageCounts !== false;
  const last = useQuery({ queryKey: ["usageLast", on], queryFn: api.appUsageLast, enabled: open && on, gcTime: 0, retry: false });
  const close = () => setOpen(false);
  return (
    <>
      <Row id="set-usage" title={t("settings.usage.send")} a={t("deck.shared.change")} disabled={!settings.data}
        sub={<span className="deck-wrap">{t("settings.usage.sendHint")}</span>}
        end={<Word tone={on ? "ember" : "idle"}>{on ? t("deck.shared.on") : t("deck.shared.off")}</Word>}
        onClick={() => void saveSettings(qc, (cur) => ({ usageCounts: cur.usageCounts === false }))} />
      <Row id="set-usage-last" title={t("settings.usage.last")} a={t("deck.shared.read")} sub={t("settings.usage.lastHint")} onClick={() => setOpen(true)} />
      {open && (
        <Dialog name="usage-last" title={t("settings.usage.last")} wide onClose={close} backLabel={t("common.close")}
          buttons={<DeckButton primary onClick={close}>{t("common.ok")}</DeckButton>}>
          <div className="deck-scroll" tabIndex={0} data-deck-a="-" data-deck-id="usage-last-text" style={{ overflowWrap: "anywhere" }}>
            <p className="deck-note">{t("settings.usage.sendMore")}</p>
            {(!on || !last.isPending) && (last.data
              ? <pre className="deck-mono" data-testid="deck-usage-last" style={{ whiteSpace: "pre-wrap" }}>{last.data}</pre>
              : <p className="deck-note" data-testid="deck-usage-last">{t(last.isError ? "settings.usage.lastFailed" : "settings.usage.lastNone")}</p>)}
          </div>
        </Dialog>
      )}
    </>
  );
}
