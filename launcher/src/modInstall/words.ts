// What the player reads about a mod update: one plain sentence for every reason a mod waits or did not go in. The keys
// are under `modInstall.` in the locale files; the engine's own sentence is shown only where it says more than ours.
import type { TFunction } from "../i18n";
import type { Blocked, Failed, PlanMod, Rule, Waiting, Why } from "./api";

const WHY_KEY: Record<Why, string> = {
  "not-checked": "notChecked", "not-newer": "notNewer", "no-checksum": "noChecksum", "needs-newer-kiln": "needsNewerKiln",
  "not-premium": "notPremium", pinned: "pinned", stays: "stays", undone: "undone", unavailable: "unavailable",
};

/** `sourceMoved`: the check found another place to update from (its status says `source_conflict`). */
export function blockedSentence(t: TFunction, b: Blocked, sourceMoved = false): string {
  const key = b.why === "not-checked" && sourceMoved ? "sourceMoved" : WHY_KEY[b.why];
  return t(`modInstall.why.${key}`, { name: b.name, version: b.version ?? "" });
}

/** The same without the mod's name, for a line that already shows it. */
export const shortWhy = (t: TFunction, why: Why) => t(`modInstall.short.${WHY_KEY[why]}`);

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
export function waitingSentence(t: TFunction, w: Waiting): string {
  const key = w.rules.length ? RULE_KEY[w.rules[0]] : "";
  if (key) return t(`modInstall.wait.${key}`, { other: w.with ?? "" });
  return w.blocked && w.blocked !== "not-newer" ? shortWhy(t, w.blocked) : "";
}

/** What the player has to know before pressing Update, per mod of a plan. */
export function planReasons(t: TFunction, m: PlanMod): string[] {
  const out: string[] = [];
  const who = { name: m.name, version: m.version };
  if (m.fit === "unknown") out.push(t("modInstall.ask.unknownFit", who));
  if (m.sharedWithServer) out.push(t("modInstall.ask.shared", who));
  if (m.dataTooBig) out.push(t("modInstall.ask.dataTooBig", who));
  return out;
}

/** Who made it is in question: the player can say yes (`conflict` with `detail.reason`). */
export const isQuestion = (f: Failed) => f.error.code === "conflict" && typeof (f.error.detail as { reason?: unknown } | null | undefined)?.reason === "string";

const names = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string").join(", ") : "");

/** Why a group did not go in: our sentence, and the engine's where it names what ours cannot. */
export function failedSentence(t: TFunction, f: Failed): { text: string; detail: string | null } {
  const name = f.names.join(", ");
  const say = (key: string, detail = false) => ({ text: t(`modInstall.fail.${key}`, { name }), detail: detail ? f.error.message : null });
  if (isQuestion(f)) {
    const d = f.error.detail as { reason: string; installed?: unknown; candidate?: unknown };
    if (d.reason === "authors") return { text: t("modInstall.ask.authors", { name, candidate: names(d.candidate), installed: names(d.installed) }), detail: null };
    if (d.reason === "not-installed") return { text: t("modInstall.ask.notInstalled", { name }), detail: null };
    return { text: t("modInstall.ask.authorsUnknown", { name }), detail: null };
  }
  switch (f.error.code) {
    case "network": return say("network");
    case "hash_mismatch": return say("hashMismatch");
    case "refused": return say("refused", true);
    case "unsupported": return f.api ? say("needsKiln") : say("unsupported", true);
    case "conflict": return say("changed", true);
    case "not_found": return say("gone", true);
    case "permission": case "io": return say("disk", true);
    case "canceled": return say("canceled");
    default: return say("unknown", true);
  }
}
