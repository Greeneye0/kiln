// Kiln Doctor's page words and its Undo rule (pages/DoctorPage.tsx, api/commands.ts doctorCanUndo).
import { describe, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { flatten, placeholders } from "../src/i18n/format";
import en from "../src/i18n/en.json";
import { doctorCanUndo, type DoctorCheck, type DoctorRecord } from "../src/api/commands";

const CHECKS: DoctorCheck[] = ["game-data", "outside-loader", "chain-missing", "kiln-files", "unlisted-mods", "kiln-update", "steam-system32"];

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
      for (const [key, text] of Object.entries(english)) {
        if (!key.startsWith("doctor.") && !key.endsWith(".doctor") && !/^mcpConfirm\.(line|title)\.doctor/.test(key)) continue;
        expect(table[key], name + " " + key).toBeTruthy();
        expect(placeholders(table[key]).sort(), name + " " + key).toEqual(placeholders(text).sort());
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
});
