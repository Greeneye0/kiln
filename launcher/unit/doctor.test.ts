// Kiln Doctor's page words and its Undo rule (pages/DoctorPage.tsx, api/commands.ts doctorCanUndo).
import { describe, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { fill, flatten, placeholders } from "../src/i18n/format";
import en from "../src/i18n/en.json";
import { doctorWords } from "../src/pages/doctor/words";
import { doctorCanUndo, type DoctorCheck, type DoctorRecord } from "../src/api/commands";

const CHECKS: DoctorCheck[] = ["game-data", "outside-loader", "chain-missing", "kiln-files", "unlisted-mods", "kiln-update", "steam-system32", "community-libraries"];

describe("Kiln Doctor", () => {
  test("every check has its own words in English", () => {
    const f = (en as unknown as { doctor: { finding: Record<string, Record<string, unknown>> } }).doctor.finding;
    for (const c of CHECKS) {
      const w = c === "kiln-files" ? ["foreign", "missing", "changed", "both"].map((k) => f[c][k] as Record<string, unknown>) : [f[c]];
      for (const x of w) {
        expect(x?.title, c).toBeTruthy();
        expect(typeof x?.text, c).toBe("string");
      }
    }
  });

  test("the Doctor page, report and confirmation keys keep their placeholders in every locale", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    const english = flatten(en);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const rules = new Intl.PluralRules(tag);
      const forms = new Set(["other", ...[0, 1, 2, 5, 11, 21, 22, 25, 101].map(n => rules.select(n))]);
      for (const [key, text] of Object.entries(english)) {
        if (!key.startsWith("doctor.") && !key.endsWith(".doctor") && !/^mcpConfirm\.(line|title)\.doctor/.test(key)) continue;
        if (key.endsWith(".one")) continue;
        const keys = key.endsWith(".other") ? [...forms].map(form => key.slice(0, -5) + form) : [key];
        for (const local of keys) {
          expect(table[local], name + " " + local).toBeTruthy();
          expect(placeholders(table[local]).sort(), name + " " + local).toEqual(placeholders(english[local] ?? text).sort());
        }
      }
      for (const reason of ["startup", "size", "missing", "different"]) {
        const args = { reason, file: "file.kfc", backupFile: reason === "different" ? "" : "file.bak", size: "7", steamSize: "9" };
        const { text } = doctorWords((key, ...values) => fill(table[key], values, tag),
          { id: "game-data-not-steam", check: "game-data", level: "problem", title: "", text: "Backend English", args });
        expect(text).toContain(fill(table[`doctor.finding.game-data.${reason}`], [args], tag));
        expect(text).not.toContain("Backend English");
        expect(text).not.toContain("{");
        if (reason !== "startup" && args.backupFile) expect(text).toContain("file.bak");
      }
    }
  });

  test("Undo only for a Doctor repair that changed a file and was not undone", () => {
    const base: DoctorRecord = { id: "r", action: "chain-off", finding: "chain-missing", at: "2026-12-12T00:00:00Z", by: "launcher", state: "done", summary: "", changes: [] };
    expect(doctorCanUndo({ ...base, changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(true);
    expect(doctorCanUndo({ ...base, files: [{ from: "dbghelp.dll", backup: "kiln/doctor/backups/r/files/dbghelp.dll", size: 1, sha256: "a" }] })).toBe(true);
    expect(doctorCanUndo({ ...base, action: "steamcmd-validate", files: [{ from: "dinput8.dll", backup: "copy", size: 1, sha256: "a" }] })).toBe(false);
    expect(doctorCanUndo(base)).toBe(false);
    expect(doctorCanUndo({ ...base, state: "undone", changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(false);
    expect(doctorCanUndo({ ...base, action: "steam-verify", state: "waiting" })).toBe(false);
  });

  test("community-libraries reuses Rust per-reason wording when unlocalized and falls back cleanly", () => {
    const table = flatten(en);
    const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], "en");
    for (const reason of ["off", "settings", "receipt", "side", "bundle", "binding", "files", "dedicated", "fixture"]) {
      const rendered = doctorWords(t, {
        id: "community-libraries",
        check: "community-libraries",
        level: "warning",
        title: `Community libraries (${reason})`,
        text: `Enable mods.community_libraries for market, shop (${reason}).`,
        args: { mods: "market, shop", reason },
      });
      expect(rendered.title).toBe(`Community libraries (${reason})`);
      expect(rendered.text).toBe(`Enable mods.community_libraries for market, shop (${reason}).`);
    }
    const fallback = doctorWords(t, {
      id: "community-libraries",
      check: "community-libraries",
      level: "warning",
      title: "",
      text: "",
      args: { mods: "market", reason: "off" },
    });
    expect(fallback.title).toBe(table["doctor.finding.community-libraries.title"]);
    expect(fallback.text).toBe(table["doctor.finding.community-libraries.text"]);
    expect(fallback.text).not.toContain("{");
  });
});
