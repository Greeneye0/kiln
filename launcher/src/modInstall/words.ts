// What the player reads about a mod update: one plain sentence for every reason a mod waits or did not go in. The keys
// are under `modInstall.` in the locale files; the engine's own sentence is shown only where it says more than ours.
import { toKilnError, type KilnError } from "../api/commands";
import type { TFunction } from "../i18n";
import { fmtBytes } from "../ui/format";
import type { Blocked, Failed, PlanMod, Rule, ServerProblem, Waiting, Why } from "./api";

/** Reasons only a server has: their words are under `modInstall.server`. */
const SERVER_WHY: Partial<Record<Why, string>> = { "needs-stop": "needsStop", "by-hand": "byHand", "asks-first": "asksFirst" };
const whyKey = (why: Why, list: "why" | "short") => (SERVER_WHY[why] ? `modInstall.server.${list}.${SERVER_WHY[why]}` : `modInstall.${list}.${WHY_KEY[why as keyof typeof WHY_KEY]}`);

const WHY_KEY: Record<Exclude<Why, "needs-stop" | "by-hand" | "asks-first">, string> = {
  "not-checked": "notChecked", "not-newer": "notNewer", "no-checksum": "noChecksum", "needs-newer-kiln": "needsNewerKiln",
  "not-premium": "notPremium", pinned: "pinned", stays: "stays", undone: "undone", unavailable: "unavailable",
};

/** `sourceMoved`: the check found another place to update from (its status says `source_conflict`). */
export function blockedSentence(t: TFunction, b: Blocked, sourceMoved = false): string {
  const key = b.why === "not-checked" && sourceMoved ? "modInstall.why.sourceMoved" : whyKey(b.why, "why");
  return t(key, { name: b.name, version: b.version ?? "" });
}

/** The same without the mod's name, for a line that already shows it. */
export const shortWhy = (t: TFunction, why: Why) => t(whyKey(why, "short"));

const TROUBLE: Record<ServerProblem, true> = { silent: true, tooOld: true, refused: true, diskFull: true, rights: true, part: true, needsStop: true, busy: true };

/** Why a server can't take an update now: one plain sentence and what to do, and the server's own words where ours do
 *  not have them already. Null: a reason this launcher has no words for. */
export function serverSays(t: TFunction, p: { kind: unknown; message: string; said?: unknown }): { text: string; detail: string | null } | null {
  if (typeof p.kind !== "string" || !Object.hasOwn(TROUBLE, p.kind)) return null;
  const said = typeof p.said === "string" && p.said ? p.said : null;
  return { text: t(`modInstall.server.trouble.${p.kind}`, { message: said ?? p.message }), detail: p.kind === "refused" ? null : said };
}

const serverTrouble = (t: TFunction, e: KilnError) => {
  const d = e.detail as { server?: unknown; said?: unknown } | null | undefined;
  return serverSays(t, { kind: d?.server, message: e.message, said: d?.said });
};

/** The same for a command's error: one that names such a reason is said in those words; any other stays as it is. */
export function serverError(t: TFunction, e: unknown): unknown {
  const k = toKilnError(e);
  const said = serverTrouble(t, k);
  return said ? { ...k, message: said.text } : e;
}

const RULE_KEY: Record<Rule, string> = {
  "switched-off": "", "not-chosen": "", "server-bound": "serverBound", "server-elsewhere": "serverElsewhere", "pack-brings": "packBrings",
  "pack-copy": "packCopy", "from-nexus": "fromNexus", "game-open": "gameOpen", busy: "busy", "not-checked": "notChecked",
  "same-version": "sameVersion", "not-compatible": "notCompatible", "other-source": "otherSource", "other-owner": "otherOwner",
  "other-author": "otherAuthor", "brings-another": "bringsAnother", "shared-with-server": "sharedWithServer", "data-too-big": "dataTooBig",
  "no-way-back": "noWayBack", "no-date": "noDate", "future-date": "futureDate", "wrong-clock": "wrongClock", "just-seen": "tooNew",
  "too-new": "tooNew", "group-waits": "groupWaits",
};

/** Why an automatic update waits: its first rule (they come in the order a player should hear them), else why it has no
 *  Update at all. Empty: nothing to say. */
export function waitingSentence(t: TFunction, w: Pick<Waiting, "rules"> & Partial<Pick<Waiting, "with" | "blocked">>): string {
  const key = w.rules.length ? RULE_KEY[w.rules[0]] : "";
  if (key) return t(`modInstall.wait.${key}`, { other: w.with ?? "" });
  return w.blocked && w.blocked !== "not-newer" ? shortWhy(t, w.blocked) : "";
}

/** What the player has to know before pressing Update, per mod of a plan. `server`: the plan is for a dedicated
 *  server, which is what the mod has to fit then. */
export function planReasons(t: TFunction, m: PlanMod, server = false): string[] {
  const out: string[] = [];
  const who = { name: m.name, version: m.version };
  if (m.fit === "unknown") out.push(t(server ? "modInstall.server.unknownFit" : "modInstall.ask.unknownFit", who));
  if (m.sharedWithServer) out.push(t("modInstall.ask.shared", who));
  if (m.dataTooBig) out.push(t("modInstall.ask.dataTooBig", who));
  return out;
}

/** An author's notes without the marks of Markdown, which are made for a web page. It stays plain text: nothing in it
 *  becomes a link, a picture or markup. */
export function plainNotes(text: string): string {
  return text.replace(/<!--[\s\S]{0,5000}?-->/g, "").split("\n").map((line) => line
    .replace(/^\s{0,3}#{1,6}\s+/, "")
    .replace(/^(\s{0,20})[-*+]\s+/, "$1• ")
    .replace(/!?\[([^[\]]{0,300})\]\([^()\s]{0,2000}\)/g, "$1")
    .replace(/(\*\*|__)([^*_]{1,500})\1/g, "$2")).join("\n").replace(/\n{3,}/g, "\n\n").trim();
}

/** Who made it is in question: the player can say yes (`conflict` with `detail.reason`). */
export const isQuestion = (f: Failed) => f.error.code === "conflict" && typeof (f.error.detail as { reason?: unknown } | null | undefined)?.reason === "string";

/** The key of the mod the question is about: a yes is for that one alone. */
export const questionAbout = (f: Failed): string => {
  const mod = (f.error.detail as { mod?: unknown } | null | undefined)?.mod;
  return typeof mod === "string" ? mod : f.mods[0] ?? f.group;
};

const names = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string").join(", ") : "");

/** Why a group did not go in: our sentence, and the engine's where it names what ours cannot. */
export function failedSentence(t: TFunction, f: Failed): { text: string; detail: string | null } {
  const say = (key: string, detail = false) => ({ text: t(`modInstall.fail.${key}`), detail: detail ? f.error.message : null });
  if (isQuestion(f)) {
    const d = f.error.detail as { reason: string; name?: unknown; installed?: unknown; candidate?: unknown };
    const name = typeof d.name === "string" ? d.name : f.names.join(", ");
    if (d.reason === "authors") return { text: t("modInstall.ask.authors", { name, candidate: names(d.candidate), installed: names(d.installed) }), detail: null };
    if (d.reason === "not-installed") return { text: t("modInstall.ask.notInstalled", { name }), detail: null };
    return { text: t("modInstall.ask.authorsUnknown", { name }), detail: null };
  }
  const server = serverTrouble(t, f.error);
  if (server) return server;
  switch (f.error.code) {
    case "network": return say("network");
    case "hash_mismatch": return say("hashMismatch");
    case "refused": {
      const stops = (f.error.detail as { stops?: unknown } | null | undefined)?.stops;
      return typeof stops === "string" ? { text: t("modInstall.fail.stops", { other: stops }), detail: null } : say("refused", true);
    }
    case "unsupported": {
      const range = (f.error.detail as { needsKiln?: unknown } | null | undefined)?.needsKiln;
      return f.api || typeof range === "string" ? say("needsKiln") : say("unsupported", true);
    }
    case "conflict": return say("changed", true);
    case "not_found": return say("gone", true);
    case "permission": case "io": {
      const d = f.error.detail as { neededBytes?: unknown; freeBytes?: unknown } | null | undefined;
      if (typeof d?.neededBytes === "number" && typeof d.freeBytes === "number")
        return { text: t("modInstall.fail.space", { needed: fmtBytes(d.neededBytes), free: fmtBytes(d.freeBytes) }), detail: null };
      return say("disk", true);
    }
    case "canceled": return say("canceled");
    default: return say("unknown", true);
  }
}
