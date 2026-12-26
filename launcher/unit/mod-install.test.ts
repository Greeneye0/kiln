// Installing mod updates, the two things the launcher decides itself: whether Update needs the window first
// (src/modInstall/flows.ts needsAnswer), and which sentence a mod that waits or did not go in gets (words.ts). The
// screens are tests/updates-install.spec.ts.
import { describe, expect, test } from "bun:test";
import { t } from "../src/i18n";
import en from "../src/i18n/en.json";
import type { Blocked, Failed, Plan, PlanMod, Rule, Why } from "../src/modInstall/api";
import { needsAnswer } from "../src/modInstall/flows";
import { blockedSentence, failedSentence, plainNotes, questionAbout, serverError, shortWhy, waitingSentence } from "../src/modInstall/words";

const mod = (id: string, over: Partial<PlanMod> = {}): PlanMod => ({
  kind: "kiln", id, name: id, from: { kind: "kiln", id, version: "1.0.0", hash: "h" }, version: "1.1.0", source: { provider: "github" },
  fit: "compatible", side: "client", sharedWithServer: false, published: null, size: 1, dataTooBig: false, confirmed: false, pageUrl: null, notes: null, ...over,
} as PlanMod);
const plan = (groups: PlanMod[][], over: Partial<Plan> = {}): Plan =>
  ({ profile: "p", groups: groups.map((mods) => ({ id: `kiln/${mods[0].id}`, mods })), blocked: [], running: null, serverBound: false, keepsNone: false, downloadBytes: 1, ...over });

describe("Update is one click unless something needs an answer", () => {
  test("one mod that fits goes by itself, also while the game runs (that is said after)", () => {
    expect(needsAnswer(plan([[mod("a")]]), "kiln/a")).toBe(false);
    expect(needsAnswer(plan([[mod("a")]], { running: "enshrouded" }), "kiln/a")).toBe(false);
  });
  test("each reason of the design opens the window", () => {
    for (const over of [{ fit: "unknown" }, { sharedWithServer: true }, { dataTooBig: true }] as Partial<PlanMod>[])
      expect(needsAnswer(plan([[mod("a", over)]]), "kiln/a"), JSON.stringify(over)).toBe(true);
    expect(needsAnswer(plan([[mod("a")]], { serverBound: true }), "kiln/a")).toBe(true);
    expect(needsAnswer(plan([[mod("a")]], { keepsNone: true }), "kiln/a")).toBe(true);
    expect(needsAnswer(plan([[mod("a"), mod("b")]]), "kiln/a")).toBe(true);
    expect(needsAnswer(plan([[mod("a")], [mod("b")]]), "kiln/a")).toBe(true);
    // nothing to update for the mod: the window says why
    expect(needsAnswer(plan([]), "kiln/a")).toBe(true);
  });
});

describe("every reason is a sentence of the launcher's own", () => {
  const whys: Why[] = ["not-checked", "not-newer", "no-checksum", "needs-newer-kiln", "not-premium", "pinned", "stays", "undone", "unavailable"];
  const blocked = (why: Why): Blocked => ({ kind: "kiln", id: "a", name: "New Items", version: "1.1.0", why, message: "engine words", api: null, pageUrl: null });
  const said = (s: string) => {
    expect(s).not.toContain("modInstall.");
    expect(s).not.toContain("{");
    expect(s.length).toBeGreaterThan(5);
  };
  test("why a mod has no Update", () => {
    for (const why of whys) {
      said(blockedSentence(t, blocked(why)));
      said(shortWhy(t, why));
    }
    expect(blockedSentence(t, blocked("not-checked"), true)).toBe(en.modInstall.why.sourceMoved.replace("{name}", "New Items"));
    // never "up to date"
    for (const s of [...Object.values(en.modInstall.why), ...Object.values(en.modInstall.short)]) expect(s).not.toMatch(/up to date/i);
  });
  test("why an automatic update waits", () => {
    const rules: Rule[] = ["server-bound", "server-elsewhere", "pack-brings", "pack-copy", "from-nexus", "game-open", "busy", "not-checked", "same-version",
      "not-compatible", "other-source", "other-owner", "other-author", "brings-another", "shared-with-server", "data-too-big", "no-way-back",
      "no-date", "future-date", "wrong-clock", "just-seen", "too-new", "group-waits"];
    const waiting = { profile: "p", kind: "kiln" as const, id: "a", name: "A", version: "1.1.0", blocked: null, with: "Other Mod" };
    for (const r of rules) said(waitingSentence(t, { ...waiting, rules: [r] }));
    // the player's own choices are not news
    expect(waitingSentence(t, { ...waiting, rules: ["switched-off"] })).toBe("");
    expect(waitingSentence(t, { ...waiting, rules: [], blocked: "no-checksum" })).toBe(en.modInstall.short.noChecksum);
  });
  const failed = (code: string, over: Partial<Failed> = {}, detail?: unknown): Failed =>
    ({ group: "kiln/a", names: ["New Items"], mods: ["kiln/a"], error: { code, message: "engine words", detail }, api: null, ...over }) as Failed;
  test("why a mod did not go in: no codes, the engine's words only where ours cannot name the thing", () => {
    for (const code of ["network", "hash_mismatch", "refused", "unsupported", "conflict", "not_found", "permission", "io", "canceled", "internal"]) {
      const s = failedSentence(t, failed(code));
      said(s.text);
      expect(s.text).not.toContain(code.includes("_") ? code : "engine words");
      expect(s.detail === null || s.detail === "engine words").toBe(true);
    }
    expect(failedSentence(t, failed("network")).detail).toBeNull();
    expect(failedSentence(t, failed("io", {}, { neededBytes: 12 * 2 ** 30, freeBytes: 5 * 2 ** 30 })))
      .toEqual({ text: "Kiln needs 12 GB of free disk space, but only 5.0 GB is free.", detail: null });
    // a newer Kiln is needed for its mod API or for the Kiln it names: one sentence for both
    for (const f of [failed("unsupported", { api: ">=0.3" }), failed("unsupported", {}, { needsKiln: ">=1.0.0-beta.1" })])
      expect(failedSentence(t, f)).toEqual({ text: en.modInstall.fail.needsKiln, detail: null });
    expect(failedSentence(t, failed("unsupported"))).toEqual({ text: en.modInstall.fail.unsupported, detail: "engine words" });
  });
  test("who made it is a question, with the names", () => {
    const s = failedSentence(t, failed("conflict", {}, { reason: "authors", installed: ["ember"], candidate: ["mallory", "x"] }));
    expect(s.text).toContain("mallory, x");
    expect(s.text).toContain("ember");
    for (const reason of ["unknown", "not-installed"]) said(failedSentence(t, failed("conflict", {}, { reason })).text);
  });
  test("a yes is asked for the mod the question names, not for its whole group", () => {
    const group = { group: "kiln/a", mods: ["kiln/a", "kiln/b"], names: ["A", "B"] };
    const asks = failed("conflict", group, { reason: "authors", mod: "kiln/b", name: "B", installed: ["ember"], candidate: ["mallory"] });
    expect(questionAbout(asks)).toBe("kiln/b");
    expect(failedSentence(t, asks).text).toStartWith("B now names other authors");
    expect(questionAbout(failed("conflict", group, { reason: "unknown" }))).toBe("kiln/a");
  });
  test("a refused update names the mod it would stop, or says only what is known", () => {
    expect(failedSentence(t, failed("refused", {}, { stops: "Loot Tables" }))).toEqual({ text: "Loot Tables would stop working, so nothing changed.", detail: null });
    expect(failedSentence(t, failed("refused"))).toEqual({ text: en.modInstall.fail.refused, detail: "engine words" });
  });
});

describe("a server's reasons", () => {
  const f = (server: string, words?: string): Failed => ({ group: "kiln/a", names: ["A"], mods: ["kiln/a"], api: null,
    error: { code: "op_failed", message: "engine words", detail: { server, said: words } } });
  test("our sentence, and the server's own words once: in it, or under it", () => {
    for (const kind of ["silent", "tooOld", "diskFull", "rights", "part", "needsStop", "busy"] as const) {
      expect(failedSentence(t, f(kind, "server words")), kind).toEqual({ text: en.modInstall.server.trouble[kind], detail: "server words" });
      expect(failedSentence(t, f(kind)).detail, kind).toBeNull();
    }
    expect(failedSentence(t, f("refused", "server words"))).toEqual({ text: "The server didn't take it: server words", detail: null });
    expect((serverError(t, f("diskFull", "server words").error) as { message: string }).message).toBe(en.modInstall.server.trouble.diskFull);
  });
  test("a reason this launcher does not know is said as the engine says it", () => {
    for (const kind of ["somethingNew", "toString", ""]) {
      expect(failedSentence(t, f(kind)).text, kind).not.toContain("modInstall.");
      expect((serverError(t, f(kind).error) as { message: string }).message, kind).toBe("engine words");
    }
  });
});

describe("an author's notes are plain text", () => {
  test("the marks go, the words stay, and nothing becomes markup", () => {
    expect(plainNotes("## Fixed\n\n- **Chests** open, see [the page](https://example.org/a)\n* two\n\n\n\n![shot](https://example.org/b.png) <b>x</b> <!-- hidden -->"))
      .toBe("Fixed\n\n\u2022 Chests open, see the page\n\u2022 two\n\nshot <b>x</b>");
    expect(plainNotes("2 * 3 * 4, snake_case_name, a - b")).toBe("2 * 3 * 4, snake_case_name, a - b");
  });
  test("text made to be slow is not", () => {
    for (const s of ["[".repeat(20_000), "<!--".repeat(5_000), "**".repeat(10_000), "[a](".repeat(5_000), " ".repeat(20_000), "\n".repeat(20_000)]) {
      const at = performance.now();
      plainNotes(s);
      expect(performance.now() - at, s.slice(0, 8)).toBeLessThan(400);
    }
  });
});
