// Kiln Doctor's page words and its Undo rule (pages/DoctorPage.tsx, api/commands.ts doctorCanUndo).
import { describe, expect, test } from "bun:test";
import en from "../src/i18n/en.json";
import { doctorCanUndo, type DoctorCheck, type DoctorRecord } from "../src/api/commands";

const CHECKS: DoctorCheck[] = ["game-data", "outside-loader", "chain-missing", "kiln-files", "unlisted-mods", "kiln-update", "steam-system32"];

describe("Kiln Doctor", () => {
  test("every check has its own words in English", () => {
    const f = (en as unknown as { doctor: { finding: Record<string, Record<string, unknown>> } }).doctor.finding;
    for (const c of CHECKS) {
      const w = c === "kiln-files" ? ["foreign", "missing", "changed"].map((k) => f[c][k] as Record<string, unknown>) : [f[c]];
      for (const x of w) {
        expect(x?.title, c).toBeTruthy();
        expect(typeof x?.text, c).toBe("string");
      }
    }
  });

  test("Undo only for a Doctor repair that changed a file and was not undone", () => {
    const base: DoctorRecord = { id: "r", action: "chain-off", finding: "chain-missing", at: "2026-12-12T00:00:00Z", by: "launcher", state: "done", summary: "", changes: [] };
    expect(doctorCanUndo({ ...base, changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(true);
    expect(doctorCanUndo({ ...base, files: [{ from: "dbghelp.dll", backup: "kiln/doctor/backups/r/files/dbghelp.dll", size: 1, sha256: "a" }] })).toBe(true);
    expect(doctorCanUndo(base)).toBe(false);
    expect(doctorCanUndo({ ...base, state: "undone", changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(false);
    expect(doctorCanUndo({ ...base, action: "steam-verify", state: "waiting" })).toBe(false);
  });
});
