// Undo with a question: what goes back, and for data that changed since the update, whether the old data comes back too.
// The names of the other profiles that share that data are said with that choice.
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { useT } from "../i18n";
import { Button } from "../ui";
import { keyOf, type PreviewMod } from "./api";
import { closeWindow, undoNow, type Win } from "./flows";
import { Frame } from "./Frame";

export function UndoWindow({ win }: { win: Extract<Win, { kind: "undo" }> }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, history, preview } = win;
  const [old, setOld] = useState<ReadonlySet<string>>(new Set());
  const [working, setWorking] = useState(false);
  const list = new Intl.ListFormat(document.documentElement.lang || undefined, { style: "long", type: "conjunction" });

  if (!preview.possible) {
    return (
      <Frame onClose={closeWindow} title={t("modInstall.undo.title")} footer={<Button onClick={closeWindow}>{t("common.close")}</Button>}>
        <div className="k-mi" data-testid="undo-window">
          <p>{t("modInstall.undo.no")}</p>
          {preview.whyNot && <p className="k-hint">{preview.whyNot}</p>}
        </div>
      </Frame>
    );
  }

  const go = async () => {
    setWorking(true);
    const done = await undoNow(qc, at, history, [...old]);
    setWorking(false);
    if (done) closeWindow();
  };

  const data = (m: PreviewMod) => {
    if (m.data === "noCopy") return <p className="k-mi-note">{t("modInstall.undo.noCopy")}</p>;
    if (m.data !== "changed") return null;
    const key = keyOf(m);
    const before = old.has(key);
    const pick = (on: boolean) => setOld((s) => { const n = new Set(s); if (on) n.add(key); else n.delete(key); return n; });
    return (
      <div className="k-mi-pick" role="radiogroup" aria-label={t("modInstall.undo.dataOf", { name: m.name })}>
        <button type="button" role="radio" aria-checked={!before} className={"k-mi-option" + (before ? "" : " on")} onClick={() => pick(false)}>
          <span>{t("modInstall.undo.keepData")}</span>
        </button>
        <button type="button" role="radio" aria-checked={before} className={"k-mi-option" + (before ? " on" : "")} onClick={() => pick(true)}>
          <span>{t("modInstall.undo.oldData")}</span>
          {m.dataAlso.length > 0 && <span className="k-hint">{t("modInstall.undo.alsoFor", { profiles: list.format(m.dataAlso) })}</span>}
        </button>
      </div>
    );
  };

  return (
    <Frame onClose={closeWindow} title={t("modInstall.undo.title")} width={560} backLabel={t("common.cancel")}
      footer={<>
        <Button variant="ghost" onClick={closeWindow}>{t("common.cancel")}</Button>
        <Button variant="primary" data-testid="undo-go" loading={working} onClick={() => void go()}>{t("modInstall.undo.action")}</Button>
      </>}>
      <div className="k-mi" data-testid="undo-window">
        <ul className="k-mi-list">
          {preview.mods.map((m) => (
            <li key={keyOf(m)} className="k-mi-item">
              {/* `from`: what it goes back to. The same number: the file was uploaded again, or it was switched on */}
              <p>{m.from !== m.to ? t("modInstall.undo.backTo", { name: m.name, version: m.from }) : t("modInstall.undo.asBefore", { name: m.name })}</p>
              {!m.settings && <p className="k-hint">{t("modInstall.undo.settingsGone")}</p>}
              {data(m)}
            </li>
          ))}
        </ul>
        {preview.leaves.length > 0 && <p className="k-mi-note">{t("modInstall.undo.leaves", { names: list.format(preview.leaves) })}</p>}
      </div>
    </Frame>
  );
}
