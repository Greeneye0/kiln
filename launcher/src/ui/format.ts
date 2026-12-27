// Small formatters.
import { toKilnError } from "../api/shared";
import { formatLocale, t } from "../i18n";
import en from "../i18n/en.json" with { type: "json" };

export function fmtBytes(n: number | null | undefined): string {
  if (n === null || n === undefined) return "-";
  if (n < 1024) return `${n} B`;
  const u = ["KB", "MB", "GB", "TB"];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${u[i]}`;
}

/** "3 min ago", "2 h ago", "yesterday", or a date. Accepts RFC 3339 or ms. */
export function fmtAgo(at: string | number | null | undefined, now = Date.now()): string {
  if (at === null || at === undefined || at === "") return "-";
  const ms = typeof at === "number" ? at : Date.parse(at);
  if (Number.isNaN(ms)) return String(at);
  const s = Math.round((now - ms) / 1000);
  if (s < 0) return fmtTime(ms);
  if (s < 45) return t("format.ago.justNow");
  if (s < 3600) return t("format.ago.minutes", { n: Math.round(s / 60) });
  if (s < 86400) return t("format.ago.hours", { n: Math.round(s / 3600) });
  if (s < 172800) return t("format.ago.yesterday");
  return new Date(ms).toLocaleDateString(formatLocale());
}

export function fmtTime(at: string | number | null | undefined): string {
  if (at === null || at === undefined || at === "") return "-";
  const d = new Date(typeof at === "number" ? at : Date.parse(at));
  return Number.isNaN(d.getTime()) ? String(at) : d.toLocaleString(formatLocale(), { dateStyle: "medium", timeStyle: "short" });
}

/** `kdh1:3f2a9c1d…` → `3f2a9c1d`; a sha256 → its first 8. */
export function shortHash(h: string | null | undefined): string {
  if (!h) return "-";
  const hex = h.includes(":") ? h.split(":")[1] : h;
  return hex.slice(0, 8);
}

/** An install's note for its toast: "1 changed file kept in backups" when it backed up files changed by hand, else
 * undefined. */
export function installNote(r: { changedBackedUp?: string[] } | { placements: unknown } | null | undefined): string | undefined {
  const n = r && "changedBackedUp" in r ? r.changedBackedUp?.length ?? 0 : 0;
  return n ? t("format.installNote", { count: n }) : undefined;
}

/** A path cut for the middle shortening of `PathText`: everything up to the last name, and the last name with the
 *  separator before it ("/mnt/games" + "/Kiln"). A root ("/", "D:\") is all tail. */
export function splitPath(path: string): [string, string] {
  const trimmed = path.length > 1 ? path.replace(/(?<!^[A-Za-z]:)[\\/]+$/, "") : path;
  const i = Math.max(trimmed.lastIndexOf("/"), trimmed.lastIndexOf("\\"));
  if (i <= 0 || /^[A-Za-z]:[\\/]?$/.test(trimmed) || i === trimmed.length - 1) return ["", trimmed];
  return [trimmed.slice(0, i), trimmed.slice(i)];
}

// A mixed drop keeps only each skipped item's reason. Translate the same Kiln messages as
// structured refusals, leaving arbitrary diagnostics and filenames untouched.
export function importReason(message: string): string {
  const disk = /^Not enough free disk space: ([\d.]+ [KMGT]?B) needed, ([\d.]+ [KMGT]?B) free\. Free some space and try again\.$/.exec(message);
  if (disk) return t("errors.diskSpace", { needed: disk[1], free: disk[2] });
  for (const [key, text] of Object.entries(en.errors.importLimit)) {
    if (key !== "linkSize" && text === message) return t(`errors.importLimit.${key}`);
  }
  return message;
}

export function errorText(e: unknown): string {
  const k = toKilnError(e);
  if (k.detail && typeof k.detail === "object") {
    const d = k.detail as Record<string, unknown>;
    if (typeof d.neededBytes === "number" && typeof d.freeBytes === "number") {
      return t("errors.diskSpace", { needed: fmtBytes(d.neededBytes), free: fmtBytes(d.freeBytes) });
    }
    if (typeof d.importLimit === "string") {
      switch (d.importLimit) {
        case "dll": return t("errors.importLimit.dll");
        case "modSize": return t("errors.importLimit.modSize");
        case "zipSize": return t("errors.importLimit.zipSize");
        case "zip64": return t("errors.importLimit.zip64");
        case "zipEntries": return t("errors.importLimit.zipEntries");
        case "memoryFile": return t("errors.importLimit.memoryFile");
        case "zipPassword": return t("errors.importLimit.zipPassword");
        case "zipPaths": return t("errors.importLimit.zipPaths");
        case "rarTimeout": return t("errors.importLimit.rarTimeout");
        case "zipMismatch": return t("errors.importLimit.zipMismatch");
        case "sevenzSize": return t("errors.importLimit.sevenzSize");
        case "sevenzMismatch": return t("errors.importLimit.sevenzMismatch");
        case "rarSize": return t("errors.importLimit.rarSize");
        case "nexusDownload": return t("errors.importLimit.nexusDownload");
        case "nexusUnpacked": return t("errors.importLimit.nexusUnpacked");
        case "linkSize":
          if (typeof d.host === "string") return t("errors.importLimit.linkSize", { host: d.host });
          break;
      }
    }
  }
  return importReason(k.message);
}
