// A mod's update, in its row (both looks) and in the details panel.
import { useQueryClient } from "@tanstack/react-query";
import { Pin } from "lucide-react";
import { useLayoutEffect, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import * as commands from "../api/commands";
import type { ModKind } from "../api/commands";
import { useT } from "../i18n";
import { safeExternalUrl } from "../pages/mods/details";
import { checkNow, statusOf, useModUpdates } from "../shell/modUpdates";
import { Banner, Button, Segmented, Spinner, toast } from "../ui";
import type { ChoiceName, Offer } from "./api";
import { keyOf, serverOf } from "./api";
import { acceptSource, cancelWaiting, detailsOf, goBack, manage, openWindow, setChoice, updateOne } from "./flows";
import type { ModInstall, RowMod } from "./useModInstall";
import { blockedSentence, shortWhy, waitingSentence } from "./words";

const open = (url: string) => {
  const safe = safeExternalUrl(url);
  if (safe) void commands.appOpenUrl(safe).catch((e) => toast.error(e));
};

/** "Update 1.5.0", or the words for the same number uploaded again. */
export const updateLabel = (t: ReturnType<typeof useT>, offer: Offer) =>
  offer.version === offer.from.version ? t("modInstall.newUpload") : t("modInstall.update", { version: offer.version });

/** The Update button. It stays the same button while it works, so the keyboard and the row keep their place; when it goes
 *  (the mod is updated), the keyboard goes on at the mod's name, or at the panel's Close. */
function GoButton({ busy, label, onClick }: { busy: boolean; label: string; onClick: () => void }) {
  const ref = useRef<HTMLButtonElement>(null);
  useLayoutEffect(() => {
    const button = ref.current;
    return () => {
      if (!button || document.activeElement !== button) return;
      const key = button.closest("li")?.querySelector<HTMLElement>("button[data-mod-key]")?.dataset.modKey;
      const next = key ? `button[data-mod-key="${CSS.escape(key)}"]` : '[data-testid="mod-details-close"]';
      requestAnimationFrame(() => {
        if (document.activeElement === document.body) document.querySelector<HTMLElement>(next)?.focus({ preventScroll: true });
      });
    };
  }, []);
  return (
    <Button ref={ref} size="s" className="k-mi-go" data-testid="row-update" aria-disabled={busy || undefined} aria-busy={busy || undefined}
      onClick={() => { if (!busy) onClick(); }}>
      {busy && <Spinner size={13} />}{label}
    </Button>
  );
}

/** Where a mod's Update button goes: the button, or why there is none. `detail`: the panel, with room for a sentence. */
function UpdateLine({ mi, mod, detail }: { mi: ModInstall; mod: RowMod; detail?: boolean }) {
  const t = useT();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const state = mi.state(mod);
  if (!state) return null;
  const key = mod.kind ? keyOf({ kind: mod.kind, id: mod.id }) : "";

  if (state.is === "queued") {
    return (
      <span className="k-mi-note" data-testid="row-waiting">
        <span title={detail ? undefined : t("modInstall.waiting")}>{t("modInstall.waiting")}</span>
        <button type="button" className="k-link" onClick={() => void cancelWaiting(qc, mi.at.profile, state.ready.group)}>{t("common.cancel")}</button>
      </span>
    );
  }
  if (state.is === "offer" || state.is === "busy") {
    const busy = state.is === "busy";
    return (
      <span className="k-mi-offer">
        <GoButton busy={busy} onClick={() => void updateOne(qc, mi.at, key)}
          label={state.is === "offer" ? updateLabel(t, state.offer) : state.what === "checking" ? t("modInstall.checking") : t("modInstall.updating")} />
        <button type="button" className="k-link" data-testid="row-whatsnew" disabled={busy} onClick={() => openWindow({ kind: "update", at: mi.at, mods: [key] })}>{t("modInstall.whatsNew")}</button>
      </span>
    );
  }
  const b = state.blocked;
  const title = blockedSentence(t, b, mi.sourceMoved(mod));
  const words = detail ? title : shortWhy(t, b.why);
  const page = b.pageUrl && safeExternalUrl(b.pageUrl) ? b.pageUrl : null;
  switch (b.why) {
    case "not-checked":
      return (
        <span className="k-mi-note" data-testid="row-blocked" title={title}>
          <span>{words}</span>
          {/* (a moved source: another check answers the same; the details have the button that confirms it) */}
          {mi.sourceMoved(mod)
            ? <button type="button" className="k-link" onClick={() => navigate(detailsOf(key))}>{t("newLook.deck.modDetails")}</button>
            : <button type="button" className="k-link" onClick={() => void checkNow(qc, [key])}>{t("modInstall.checkAgain")}</button>}
        </span>
      );
    case "needs-newer-kiln":
      return (
        <span className="k-mi-offer" data-testid="row-blocked">
          <Button size="s" title={title} onClick={() => openWindow({ kind: "kiln", at: mi.at, blocked: b })}>{t("modInstall.updateKilnThenMod")}</Button>
        </span>
      );
    case "no-checksum":
    case "not-premium":
    case "unavailable":
      return (
        <span className="k-mi-note" data-testid="row-blocked" title={title}>
          <span>{words}</span>
          {page && <button type="button" className="k-link" onClick={() => open(page)}>{t("modInstall.openPage")}</button>}
        </span>
      );
    case "pinned": {
      const pack = mi.pack(mod);
      return <span className="k-mi-note" data-testid="row-blocked" title={title}>{pack ? t("modInstall.updatesWith", { pack: pack.pack }) : words}</span>;
    }
    default:
      return null;
  }
}

/** The pin of a mod the player keeps on its version. */
function StaysPin({ mi, mod }: { mi: ModInstall; mod: RowMod }) {
  const t = useT();
  if (mi.choice(mod) !== "stay" || !mod.entry) return null;
  const words = t("modInstall.staysOn", { version: mod.entry.version });
  return <span className="k-mi-pin" title={words} data-testid="row-pin"><Pin size={13} aria-hidden /><span>{words}</span></span>;
}

/** A mod's buttons stand apart from its words: the new look's rows have a column of their own for them. */
const isButton = (s: ReturnType<ModInstall["state"]>) => s?.is === "offer" || s?.is === "busy" || (s?.is === "blocked" && s.blocked.why === "needs-newer-kiln");

/** A row's part: nothing when the mod has nothing to say. `note`: the pin and the words; `side`: the buttons; neither:
 *  both (the classic look's one line). */
export function RowUpdate({ mi, mod, part }: { mi: ModInstall; mod: RowMod; part?: "note" | "side" }) {
  const button = isButton(mi.state(mod));
  if (part === "side") return button ? <UpdateLine mi={mi} mod={mod} /> : null;
  return <><StaysPin mi={mi} mod={mod} />{part === "note" && button ? null : <UpdateLine mi={mi} mod={mod} />}</>;
}

/** The mod has a button for the new look's own column. */
export const rowButton = (mi: ModInstall, mod: RowMod) => isButton(mi.state(mod));

/** True when [`RowUpdate`] draws anything. */
export function rowSays(mi: ModInstall, mod: RowMod): boolean {
  if (mi.choice(mod) === "stay" && mod.entry) return true;
  const s = mi.state(mod);
  return !!s && !(s.is === "blocked" && ["not-newer", "stays", "undone"].includes(s.blocked.why));
}

/** Beside "Failed at the last start": the way back to the version before this one, when an update brought it. */
export function BackAfterFailure({ mi, mod }: { mi: ModInstall | null; mod: RowMod }) {
  const t = useT();
  const qc = useQueryClient();
  const back = mod.failedLast ? mi?.back(mod) : undefined;
  if (!mi || !back) return null;
  return (
    <button type="button" className="k-link" data-testid="row-goback" onClick={() => void goBack(qc, mi.at, back.history, true)}>
      {t("modInstall.goBack", { version: back.version })}
    </button>
  );
}

/** The update source moved: its new place, and the button that says yes to it. */
function NewSource({ kind, id }: { kind: ModKind; id: string }) {
  const t = useT();
  const qc = useQueryClient();
  const source = statusOf(useModUpdates().data, kind, id)?.source;
  const [busy, setBusy] = useState(false);
  const accept = () => {
    setBusy(true);
    void acceptSource(qc, kind, id).finally(() => {
      setBusy(false);
      // the button goes with the notice: the keyboard goes on at the panel's Close
      requestAnimationFrame(() => {
        if (document.activeElement === document.body) document.querySelector<HTMLElement>('[data-testid="mod-details-close"]')?.focus({ preventScroll: true });
      });
    });
  };
  return source ? (
    <Banner tone="warn" title={t("shell.modUpdates.sourceChanged")} actions={<Button size="s" loading={busy} data-testid="details-new-source" onClick={accept}>{t("shell.modUpdates.useNewSource")}</Button>}>
      {t("shell.modUpdates.sourceChangedBody", { destination: source.destination })}
    </Banner>
  ) : null;
}

/** The details panel's part: the same, then the three choices, what an automatic update waits for, the modpack and Undo. */
export function DetailsUpdate({ mi, mod }: { mi: ModInstall; mod: RowMod }) {
  const t = useT();
  const qc = useQueryClient();
  if (!mod.kind) return null;
  const kind = mod.kind;
  const moved = mi.sourceMoved(mod) && <NewSource kind={kind} id={mod.id} />;
  // (a mod of the Library alone: nothing to update here, but its source can be confirmed)
  if (!mod.entry) return moved ? <section className="k-mi-details" data-testid="details-update">{moved}</section> : null;
  const pack = mi.pack(mod);
  const back = mi.back(mod);
  const waits = mi.waiting(mod);
  const choice = mi.choice(mod);
  const source = mi.hasSource(mod);
  const says = rowSays(mi, mod);
  const server = serverOf(mi.at.profile);
  if (!source && !pack && !back && !says) return null;
  // a mod no version of which ever installs itself says so as soon as Automatic is chosen, not after the first miss
  const never = mi.neverAutomatic(mod);
  const why = choice !== "automatic" ? "" : never ? waitingSentence(t, { rules: [never] }) : waits && mi.data.choices.automatic ? waitingSentence(t, waits) : "";
  return (
    <section className="k-mi-details" data-testid="details-update">
      {moved || (says && <div className="k-mi-details-line"><UpdateLine mi={mi} mod={mod} detail /></div>)}
      {why && <p className="k-mi-note" data-testid="details-waits">{t("modInstall.wait.prefix", { why })}</p>}
      {source && (
        <div className="k-mi-choice">
          <span className="k-mi-head">{t("modInstall.choice.label")}</span>
          <Segmented<ChoiceName> aria-label={t("modInstall.choice.label")} value={choice}
            options={[
              { id: "automatic", label: t("modInstall.choice.automatic") },
              { id: "ask", label: t("modInstall.choice.ask") },
              { id: "stay", label: t("modInstall.choice.stay", { version: mod.entry.version }) },
            ]}
            onChange={(c) => void setChoice(qc, { what: "mod", kind, id: mod.id, choice: c })} />
          {choice === "automatic" && !never && !mi.data.choices.automatic && (
            <p className="k-mi-note">
              <span>{t("modInstall.choice.mainOff")}</span>
              {/* (a server's page: its own switch) */}
              <button type="button" className="k-link" onClick={() => void setChoice(qc, server ? { what: "server", id: server, on: true } : { what: "automatic", on: true })}>{t("modInstall.choice.turnOn")}</button>
            </p>
          )}
        </div>
      )}
      {pack && !pack.managed && (
        <p className="k-mi-note">
          <span>{t("modInstall.updatesWith", { pack: pack.pack })}</span>
          <button type="button" className="k-link" onClick={() => void manage(qc, mi.at.profile, { kind, id: mod.id }, true)}>{t("modInstall.manageMyself")}</button>
        </p>
      )}
      {pack?.managed && (
        <p className="k-mi-note">
          <button type="button" className="k-link" onClick={() => void manage(qc, mi.at.profile, { kind, id: mod.id }, false)}>{t("modInstall.letPack", { pack: pack.pack })}</button>
        </p>
      )}
      {back && (
        <p className="k-mi-note">
          <button type="button" className="k-link" data-testid="details-goback" onClick={() => void goBack(qc, mi.at, back.history, true)}>{t("modInstall.goBack", { version: back.version })}</button>
        </p>
      )}
    </section>
  );
}
