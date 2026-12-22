// (29.18, inbox 92) A runtime change's error as Runtime's and Play's banners say it. For a file Windows would not let
// Kiln write (kiln_manage::blocked: access denied or a sharing violation on a DLL or exe, `detail.blocked`): that an
// antivirus or another program may be blocking it, the file, what to do with a link to the docs' Antivirus section,
// and the raw error under it. Any other error: its message, as before. When every refused (or vanished) file is GreenEye
// support's (`detail.withoutPart`, kiln_manage::install::offer_without), it says so in plain words and, given the game,
// offers "Install without GreenEye support".
import { useQuery, useQueryClient } from "@tanstack/react-query";
import type { ReactNode } from "react";
import * as api from "../api/commands";
import type { GameInstall, KilnError, Platform } from "../api/commands";
import { qk, useGameStatus, useRuntimeChanges } from "../api/hooks";
import { rich, t as tr, useT } from "../i18n";
import { Button, toast } from "../ui";
import { GREENEYE_PART } from "./parts";
import { installWithout } from "./runtimeChange";
import { ANTIVIRUS_DOCS, blockedFile, gamePath, halfInstalled, withoutPart } from "./runtimeFiles";

/** `children`: what the banner says after the error (which Kiln the game keeps). `game` and `version` (the Kiln the
 *  change installed): the "Install without …" offer, when the error has one. */
export function RuntimeFailure({ error, platform, fallback, children, game, version }: {
  error: KilnError | null | undefined; platform: Platform | undefined; fallback: string; children?: ReactNode;
  game?: GameInstall; version?: string | null;
}) {
  const t = useT();
  const b = blockedFile(error);
  const part = withoutPart(error);
  const offer = part && <WithoutPart part={part} game={game} version={version ?? null} lead />;
  const half = halfInstalled(error) && <div data-testid="runtime-half">{t("shell.runtimeHalf")}</div>;
  if (!b || !error) {
    return <>{half}{offer}<span style={{ overflowWrap: "anywhere" }}>{error?.message ?? fallback}</span>{" "}{half ? null : children}</>;
  }
  return (
    <>
      {half}
      {offer}
      <div data-testid="runtime-blocked">
        {rich("shell.runtimeBlocked.file", { file: <span className="k-mono">{gamePath(b.path, platform)}</span> })} {t("shell.runtimeBlocked.why")}
      </div>
      <div>
        {t("shell.runtimeBlocked.fix")} {half ? null : children}{" "}
        <button type="button" className="k-link" data-menu-link={ANTIVIRUS_DOCS} onClick={() => void api.appOpenUrl(ANTIVIRUS_DOCS).catch((e) => toast.error(e))}>{t("runtime.antivirusHelp")}</button>
      </div>
      <div className="k-hint" data-testid="runtime-blocked-raw" style={{ overflowWrap: "anywhere" }}>{t("shell.runtimeBlocked.raw", { error: error.message })}</div>
    </>
  );
}

/** The plain words for leaving `part` out: GreenEye support's own (`missing`: the file is gone from the game folder,
 *  not refused during an install), else the part's name. */
export function withoutText(part: string, missing = false): string {
  return part === GREENEYE_PART ? tr(missing ? "shell.runtimeWithout.greeneyeMissing" : "shell.runtimeWithout.greeneye") : tr("shell.runtimeWithout.text", { part });
}

/** The button's words for leaving `part` out. */
export function withoutAction(part: string): string {
  return part === GREENEYE_PART ? tr("shell.runtimeWithout.greeneyeAction") : tr("shell.runtimeWithout.action", { part });
}

/** "Install without <part>": `version` (else the Kiln in the game) installed again with the game's parts less `part`,
 *  which stays turned off on later updates. `lead`: the sentence that says why goes first. Without a game, or before the
 *  bundle list names that version, only the sentence. */
export function WithoutPart({ part, game, version, lead, missing }: { part: string; game?: GameInstall; version: string | null; lead?: boolean; missing?: boolean }) {
  useT();
  const qc = useQueryClient();
  const status = useGameStatus(game?.id);
  const bundles = useQuery({ queryKey: qk.runtimeList, queryFn: api.runtimeList, enabled: !!game });
  const busy = useRuntimeChanges((s) => (game ? s.last[game.id]?.state === "running" : false));
  const receipt = status.data?.runtime.receipt ?? null;
  const want = version ?? receipt?.runtime.version ?? null;
  const b = bundles.data?.find((x) => x.version === want && (x.parts ?? []).some((p) => p.name === part)) ?? null;
  const run = game && b && (
    <Button size="s" data-testid="runtime-without" disabled={busy || !!status.data?.running || !!status.data?.steamUpdating}
      onClick={() => void installWithout(qc, game, b, bundles.data ?? [], receipt, part)}>{withoutAction(part)}</Button>
  );
  return (
    <div data-testid="runtime-without-part" data-part={part} className="k-row" style={{ gap: 10, flexWrap: "wrap", alignItems: "baseline" }}>
      {lead !== false && <span>{withoutText(part, missing)}</span>}
      {run}
    </div>
  );
}

/** The same in one plain line (a toast's title, the Deck's Kiln screen); null for any other error. */
export function blockedLine(error: KilnError | null | undefined, platform: Platform | undefined): string | null {
  const b = blockedFile(error);
  const line = b && `${tr("shell.runtimeBlocked.file", { file: gamePath(b.path, platform) })} ${tr("shell.runtimeBlocked.why")}`;
  return [halfInstalled(error) && tr("shell.runtimeHalf"), line].filter(Boolean).join(" ") || null;
}
