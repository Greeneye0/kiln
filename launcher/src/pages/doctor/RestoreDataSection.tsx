// Kiln Doctor's "Restore the game's data" (0.2.0-dev.33; it was on Logs > Engines before): the way out when another
// mod loader left archive files and backups in the game folder that Kiln's EML writer cannot prove it wrote. Not part
// of the Doctor's check or the quick check before Play: it looks only when the player presses "Check the game's data".
// The offer itself, its Steam confirmation, its move and its Undo are components/RestoreDataOffer.tsx, unchanged.
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { GameId } from "../../api/commands";
import { RestoreDataOffer } from "../../components/RestoreDataOffer";
import { useT } from "../../i18n";
import { Button, Card } from "../../ui";

export function RestoreDataSection({ gameId }: { gameId: GameId }) {
  const t = useT();
  const qc = useQueryClient();
  const [checked, setChecked] = useState(false);
  const again = () => {
    void qc.invalidateQueries({ queryKey: ["eml_data_plan", gameId] });
    void qc.invalidateQueries({ queryKey: ["eml_data_latest", gameId] });
  };
  return (
    <Card data-doctor-section="restore-data" title={t("restoreDataOffer.title")} sub={t("doctor.restore.sub")}
      actions={<Button onClick={checked ? again : () => setChecked(true)}>{checked ? t("doctor.restore.again") : t("doctor.restore.check")}</Button>}>
      {checked
        ? <div className="k-stack" style={{ gap: 10 }}>
            <RestoreDataOffer key={gameId} gameId={gameId}
              nothing={(why) => <p className="k-muted" data-restore-nothing style={{ margin: 0 }}>{why ?? t("doctor.restore.nothing")}</p>} />
          </div>
        : <p className="k-muted" style={{ margin: 0 }}>{t("doctor.restore.when")}</p>}
    </Card>
  );
}
