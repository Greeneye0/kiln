// "Remove old runtimes" (kiln_manage::runtime_cleanup) without its looks: what the dialog offers, what is ticked, how much
// that is, and what a removal left, in words. The backend says what can go and why the rest stays.
import type { OldRuntime, RuntimeKept, RuntimeStayed, RuntimeUser } from "../api/commands";
import type { TFunction } from "../i18n";

export interface OldRuntimesView {
  /** The player can remove these. */
  offered: OldRuntime[];
  kept: OldRuntime[];
  /** Games and servers whose runtime cannot be read, where that holds one back. */
  unread: RuntimeUser[];
}

export function oldRuntimesView(list: OldRuntime[]): OldRuntimesView {
  const unread = new Map<string, RuntimeUser>();
  for (const r of list) if (r.kept?.why === "unknown") for (const u of r.kept.by) unread.set(u.path, u);
  return { offered: list.filter((r) => !r.kept), kept: list.filter((r) => r.kept), unread: [...unread.values()] };
}

/** What the player changed; the rest is as the backend ticked it. */
export type Ticks = Readonly<Record<string, boolean>>;

/** A row: another file under the same name is another row. */
export const rowId = (r: Pick<OldRuntime, "file" | "stamp">) => `${r.file} ${r.stamp}`;
export const isTicked = (r: OldRuntime, ticks: Ticks) => ticks[rowId(r)] ?? r.ticked;
export const tickedRows = (v: OldRuntimesView, ticks: Ticks = {}) => v.offered.filter((r) => isTicked(r, ticks));
export const sizeOf = (rows: OldRuntime[]) => rows.reduce((n, r) => n + r.size, 0);

/** The page's button: none where there is nothing to remove and nothing to say, else how much the dialog removes as it
 *  opens (0: everything it offers is left to the player). */
export function oldRuntimesButton(list: OldRuntime[]): { size: number } | null {
  const v = oldRuntimesView(list);
  return v.offered.length || v.unread.length ? { size: sizeOf(tickedRows(v)) } : null;
}

export const userNames = (by: RuntimeUser[]) => [...new Set(by.map((u) => u.name))].join(", ");

export function keptWords(t: TFunction, k: RuntimeKept): string {
  return k.why === "used" || k.why === "unknown" ? t(`runtime.old.why.${k.why}`, { names: userNames(k.by) }) : t(`runtime.old.why.${k.why}`);
}

/** A file's own name, also of one in `replaced/`. */
export const fileName = (file: string) => file.split("/").pop() ?? file;

export function stayedWords(t: TFunction, s: RuntimeStayed): string {
  const file = fileName(s.file);
  return s.stayed === "kept" ? t("runtime.old.kept", { file, reason: keptWords(t, s.kept) }) : t(`runtime.old.${s.stayed}`, { file });
}
