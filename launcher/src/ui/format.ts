// Small formatters.
import { toKilnError, type KilnError } from "../api/shared";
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

/** The day alone: "Dec 18, 2026". */
export function fmtDay(at: string | number): string {
  const d = new Date(typeof at === "number" ? at : Date.parse(at));
  return Number.isNaN(d.getTime()) ? String(at) : d.toLocaleDateString(formatLocale(), { dateStyle: "medium" });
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

/** What the backend says in parts about the runtime's file (kiln_manage bundle::SAID: the runtime's download, a file added
 *  by hand, one that changed), in the player's language; null for any other error, or one a newer backend brings. */
function runtimeFileText(detail: unknown): string | null {
  const d = detail && typeof detail === "object" && !Array.isArray(detail) ? (detail as { runtimeFile?: Record<string, unknown> }).runtimeFile : undefined;
  if (!d || typeof d !== "object") return null;
  const s = (k: string) => String(d[k] ?? "");
  const size = (k: string) => fmtBytes(typeof d[k] === "number" ? d[k] : null);
  switch (d.why) {
    case "offline": return t("runtime.download.error.offline", { kiln: s("kiln") });
    case "stopped": return t("runtime.download.error.stopped", { kiln: s("kiln") });
    case "unavailable": return t("runtime.download.error.unavailable", { kiln: s("kiln"), file: s("file") });
    case "full": return t("runtime.download.error.full", { kiln: s("kiln"), free: size("free"), need: size("need") });
    case "unwritable": return t("runtime.download.error.unwritable", { folder: s("folder") });
    case "gone": return t("runtime.download.error.gone", { folder: s("folder") });
    case "inTheWay": return t("runtime.download.error.inTheWay", { path: s("path") });
    case "wrongFile": return t("runtime.download.error.wrongFile", { name: s("name"), kiln: s("kiln"), file: s("file"), url: s("url") });
    case "changed": return t("runtime.download.error.changed", { kiln: s("kiln") });
    default: return null;
  }
}

// A mixed drop keeps only each skipped item's reason. Translate the same Kiln messages as
// structured refusals, leaving arbitrary diagnostics and filenames untouched.
export function importReason(message: string): string {
  const disk = /^Kiln needs ([\d.]+ [KMGT]?B) of free disk space, but only ([\d.]+ [KMGT]?B) is free\.$/.exec(message);
  if (disk) return t("errors.diskSpace", { needed: disk[1], free: disk[2] });
  const expanded = /^This archive would unpack to more than (\d+) MiB, the limit for a download of this size\.$/.exec(message);
  if (expanded) return t("errors.importLimit.nexusUnpacked", { limit: expanded[1] });
  for (const [key, text] of Object.entries(en.errors.importLimit)) {
    if (!text.includes("{") && text === message) return t(`errors.importLimit.${key}`);
  }
  return message;
}

function importText(k: KilnError): string {
  if (k.detail && typeof k.detail === "object") {
    const d = k.detail as Record<string, unknown>;
    if (typeof d.neededBytes === "number" && typeof d.freeBytes === "number") {
      return t("errors.diskSpace", { needed: fmtBytes(d.neededBytes), free: fmtBytes(d.freeBytes) });
    }
    if (typeof d.importLimit === "string") {
      switch (d.importLimit) {
        case "dll": return t("errors.importLimit.dll");
        case "modSize": return t("errors.importLimit.modSize");
        case "zipEntries": return t("errors.importLimit.zipEntries");
        case "memoryFile": return t("errors.importLimit.memoryFile");
        case "zipPassword": return t("errors.importLimit.zipPassword");
        case "zipPaths": return t("errors.importLimit.zipPaths");
        case "rarTimeout": return t("errors.importLimit.rarTimeout");
        case "zipMismatch": return t("errors.importLimit.zipMismatch");
        case "sevenzMismatch": return t("errors.importLimit.sevenzMismatch");
        case "zipSize":
        case "sevenzSize":
        case "rarSize":
        case "nexusUnpacked":
          if (typeof d.limitMiB === "number") return t("errors.importLimit." + d.importLimit, { limit: d.limitMiB });
          break;
        case "nexusDownload":
          if (typeof d.limitGiB === "number") return t("errors.importLimit.nexusDownload", { limit: d.limitGiB });
          break;
        case "linkSize":
          if (typeof d.host === "string" && typeof d.limitGiB === "number") {
            return t("errors.importLimit.linkSize", { host: d.host, limit: d.limitGiB });
          }
          break;
      }
    }
  }
  return importReason(k.message);
}

/** `e` as the player reads it: its message, or the same in their language where the backend says what it is. */
export function inWords(e: KilnError): KilnError {
  const message = runtimeFileText(e.detail) ?? importText(e);
  return message === e.message ? e : { ...e, message };
}

export function errorText(e: unknown): string {
  return inWords(toKilnError(e)).message;
}
