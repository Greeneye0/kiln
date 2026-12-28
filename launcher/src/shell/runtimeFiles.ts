// (29.18, inbox 85) Kiln's files in the game folder as Runtime shows them: the receipt files that are gone (an
// antivirus removed or quarantined one, or a hand delete) apart from those that are there with other bytes.
// install::status lists both in `modified` and the gone ones again in `missingFiles`. A missing file is put back by
// installing the same bundle again (Runtime's Repair); a changed file can be repaired too, with its old bytes kept.
import type { InstallState, KilnError, Platform } from "../api/commands";
import { REPOSITORY } from "../repository";

/** The player docs' Antivirus section (docs/kiln/launcher/app.md), linked from Runtime's banner. */
export const ANTIVIRUS_DOCS = `${REPOSITORY}/blob/main/docs/kiln/launcher/app.md#antivirus`;

export interface FileProblems {
  /** Receipt files not in the game folder. */
  missing: string[];
  /** Receipt files there with other bytes than the install wrote. */
  changed: string[];
  /** One of the missing files is a DLL: what antivirus tools remove. */
  dll: boolean;
  /** ShroudForge's Updater moved Kiln's dinput8.dll to its recycle bin ("Removed legacy ShroudForge DLLs"). */
  sfUpdater: boolean;
  /** Another missing DLL besides dinput8.dll (antivirus may still be involved). */
  otherDll: boolean;
}

/** Splits the status's changed files into missing and changed. An older backend sends no `missingFiles`: everything
 *  is "changed" then, as before. */
export function fileProblems(
  st: Pick<InstallState, "modified" | "missingFiles" | "dinput8RecycledByShroudforge"> | null | undefined,
): FileProblems {
  const missing = st?.missingFiles ?? [];
  const changed = (st?.modified ?? []).filter((f) => !missing.includes(f));
  const dll = missing.some((f) => /\.dll$/i.test(f));
  const sfUpdater = !!st?.dinput8RecycledByShroudforge && missing.some((f) => f.toLowerCase() === "dinput8.dll");
  const otherDll = missing.some((f) => /\.dll$/i.test(f) && f.toLowerCase() !== "dinput8.dll");
  return { missing, changed, dll, sfUpdater, otherDll };
}

/** A receipt path as the player's system writes it: `kiln\plugins\kiln-greeneye.dll` on Windows. */
export function gamePath(rel: string, platform: Platform | undefined): string {
  return platform === "windows" ? rel.replace(/\//g, "\\") : rel;
}

/** The first three paths, then " …" (a banner line stays short). */
export function fewPaths(files: string[], platform: Platform | undefined): string {
  return files.slice(0, 3).map((f) => gamePath(f, platform)).join(", ") + (files.length > 3 ? " …" : "");
}

/** (29.18, inbox 92) A file Windows would not let Kiln write during an install, update, Repair or rollback (access
 *  denied, os error 5, or a sharing violation, os error 32, on a DLL or exe): an antivirus or another program may be
 *  blocking it. kiln_manage::blocked puts it into the error's `detail.blocked`; the error's message keeps the raw words. */
export interface BlockedFile {
  /** Game-relative, "/" separators: `kiln/plugins/kiln-greeneye.dll`. */
  path: string;
  /** 5 (access denied) or 32 (sharing violation). */
  osError: number;
}

/** The file an error says Windows refused, or null (any other error, an older backend). */
export function blockedFile(e: Pick<KilnError, "detail"> | null | undefined): BlockedFile | null {
  const d = e?.detail;
  const b = d && typeof d === "object" && !Array.isArray(d) ? (d as { blocked?: unknown }).blocked : undefined;
  if (!b || typeof b !== "object") return null;
  const { path, osError } = b as Partial<BlockedFile>;
  return typeof path === "string" && path !== "" && typeof osError === "number" ? { path, osError } : null;
}

/** The install could not finish and could not put everything back either (kiln_manage::install::half_installed,
 *  `detail.halfInstalled`): the game has neither the Kiln it had nor the new one whole, and must not start with it. */
export function halfInstalled(e: Pick<KilnError, "detail"> | null | undefined): boolean {
  const d = e?.detail;
  return !!d && typeof d === "object" && !Array.isArray(d) && (d as { halfInstalled?: unknown }).halfInstalled === true;
}

/** `e` said as a half-installed Kiln (`detail.halfInstalled`), the way kiln_manage::install::half_installed says it: an
 *  install that failed or was canceled over a game an earlier one left half installed leaves it so (undone, it is as it
 *  was), also when the failure came before the install changed anything (a refused file, the download). */
export function asHalfInstalled(e: KilnError): KilnError {
  if (halfInstalled(e)) return e;
  const d = e.detail;
  return { ...e, detail: d && typeof d === "object" && !Array.isArray(d) ? { ...(d as object), halfInstalled: true } : d == null ? { halfInstalled: true } : { halfInstalled: true, detail: d } };
}

/** The part a failed install offers to leave out (kiln_manage::install::offer_without, `detail.withoutPart`): every file
 *  Windows or an antivirus refused, or that was gone when read back, belongs to it (GreenEye support). Null otherwise. */
export function withoutPart(e: Pick<KilnError, "detail"> | null | undefined): string | null {
  const d = e?.detail;
  const p = d && typeof d === "object" && !Array.isArray(d) ? (d as { withoutPart?: unknown }).withoutPart : undefined;
  return typeof p === "string" && p !== "" ? p : null;
}
