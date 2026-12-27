// Kiln Doctor's page words and its Undo rule (pages/DoctorPage.tsx, api/commands.ts doctorCanUndo).
import { describe, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { fill, flatten, placeholders } from "../src/i18n/format";
import en from "../src/i18n/en.json";
import { doctorSteps, doctorWords } from "../src/pages/doctor/words";
import { fmtTime } from "../src/ui/format";
import { doctorCanUndo, type DoctorCheck, type DoctorRecord } from "../src/api/commands";

const CHECKS: DoctorCheck[] = ["game-data", "outside-loader", "chain-missing", "kiln-files", "unlisted-mods", "kiln-update", "steam-system32", "incomplete-emf-mods", "startup-loader", "community-libraries", "mixed-components", "mod-cook", "runtime-in-library", "voxel-store", "creature-room", "effect-textures", "effect-data", "model-room", "program-room", "embervale-toolkit", "emf-lua-host"];

describe("Kiln Doctor", () => {
  test("every check has its own words in English", () => {
    const f = (en as unknown as { doctor: { finding: Record<string, Record<string, unknown>> } }).doctor.finding;
    for (const c of CHECKS) {
      const w = c === "kiln-files" ? ["foreign", "missing", "changed", "both"].map((k) => f[c][k] as Record<string, unknown>) : [f[c]];
      for (const x of w) {
        expect(x?.title, c).toBeTruthy();
        const isTextOrPlural = (v: unknown) =>
          typeof v === "string"
          || (typeof v === "object" && v !== null && typeof (v as Record<string, unknown>).other === "string");
        expect(isTextOrPlural(x?.text), c).toBe(true);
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
      const cooked = doctorWords((key, ...values) => fill(table[key], values, tag),
        { id: "mod-cook", check: "mod-cook", level: "warning", title: "", text: "", args: { mods: "kiln-storage-terminal", count: "1" } });
      expect(cooked.title).toBe(table["doctor.finding.mod-cook.title"]);
      expect(cooked.text).toContain("kiln-storage-terminal");
      expect(cooked.text).not.toContain("{");
      const list = doctorWords((key, ...values) => fill(table[key], values, tag),
        { id: "program-room-full", check: "program-room", level: "warning", title: "", text: "",
          args: { places: "2047", left: "312", mods: "alpha 900, beta 500", out: "beta 312" } });
      expect(list.title, name).toBe(table["doctor.finding.program-room.title"]);
      for (const part of ["2047", "312", "alpha 900, beta 500", "beta 312"]) expect(list.text, name).toContain(part);
      expect(list.text, name).not.toContain("{");
      const grouped = {
        id: "program-room-full", check: "program-room" as const, level: "warning" as const, title: "", text: "",
        args: { places: "2047", left: "312", mods: "alpha 900, a mod 123, 2 more 45", out: "a mod 312" },
        fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, steps: ["Backend step"], token: "" },
      };
      const summary = doctorWords((key, ...values) => fill(table[key], values, tag), grouped);
      for (const part of ["alpha 900", "123", "45", "312"]) expect(summary.text, name).toContain(part);
      expect(summary.text, name).not.toMatch(/a mod \d|2 more 45|\{/);
      const advice = doctorSteps((key, ...values) => fill(table[key], values, tag), grouped);
      expect(advice.length, name).toBe(3);
      for (const part of ["kiln/config/content.json", '"expandedRoom": false', "true"]) expect(advice[0], name).toContain(part);
      const room = doctorWords((key, ...values) => fill(table[key], values, tag),
        { id: "model-room-full", check: "model-room", level: "warning", title: "", text: "",
          args: { model: "cave_wyrm_body", mod: "Big Mod", models: "3" } });
      expect(room.title, name).toBe(table["doctor.finding.model-room.title"]);
      for (const part of ["cave_wyrm_body", "Big Mod", "3"]) expect(room.text, name).toContain(part);
      expect(room.text, name).not.toContain("{");
      const mixed = doctorWords((key, ...values) => fill(table[key], values, tag),
        { id: "game-data-not-steam", check: "game-data", level: "problem", title: "", text: "", args: {
          reason: "mixed", file: "enshrouded.kfc_resources", backupFile: "enshrouded.kfc_resources.bak",
          snapshot: "kiln/data/boot-gamedata/abc123", mods: "More Gliders, Warriors Poise",
        } });
      expect(mixed.title).toBe(table["doctor.finding.game-data.mixedTitle"]);
      expect(mixed.text).toContain("enshrouded.kfc_resources.bak");
      expect(mixed.text).toContain("kiln/data/boot-gamedata/abc123");
      expect(mixed.text).toContain("More Gliders, Warriors Poise");
      expect(mixed.text).not.toContain("{");
      expect(mixed.text).not.toContain(table["doctor.finding.game-data.text"]);
      const standaloneEml = doctorWords((key, ...values) => fill(table[key], values, tag),
        { id: "game-data-not-steam", check: "game-data", level: "warning", title: "Backend title", text: "Backend English", args: {
          reason: "standaloneEml", writer: "EML's own loader (dbghelp.dll)", writerFile: "dbghelp.dll",
          file: "enshrouded.kfc and enshrouded.kfc_resources", mods: "mod-a, mod-b",
        } });
      expect(standaloneEml.title, name + " standaloneEml").toBe(fill(table["doctor.finding.game-data.standaloneEmlTitle"], [{ writerFile: "dbghelp.dll" }], tag));
      expect(standaloneEml.title, name + " standaloneEml").toContain("dbghelp.dll");
      expect(standaloneEml.title, name + " standaloneEml").not.toContain("Backend title");
      expect(standaloneEml.title, name + " standaloneEml").not.toContain("{");
      expect(standaloneEml.text, name + " standaloneEml").toContain("EML's own loader (dbghelp.dll)");
      expect(standaloneEml.text, name + " standaloneEml").toContain("enshrouded.kfc and enshrouded.kfc_resources");
      expect(standaloneEml.text, name + " standaloneEml").toContain("mod-a, mod-b");
      expect(standaloneEml.text, name + " standaloneEml").not.toContain("Backend English");
      expect(standaloneEml.text, name + " standaloneEml").not.toContain("{");
      expect(standaloneEml.text, name + " standaloneEml").not.toContain(table["doctor.finding.game-data.text"]);

      for (const plugins of ["", "MoveFullChests.asi"]) {
        const args: Record<string, string> = {
          loader: "Ultimate ASI Loader",
          file: "xinput9_1_0.dll",
          stage: "after Vulkan instance creation",
        };
        if (plugins) args.plugins = plugins;
        const ual = doctorWords((key, ...values) => fill(table[key], values, tag),
          { id: "startup-loader-ual", check: "startup-loader", level: "warning", title: "Backend title", text: "Backend English", args });
        expect(ual.title, name + " ual").toContain("Ultimate ASI Loader");
        expect(ual.title, name + " ual").toContain("xinput9_1_0.dll");
        expect(ual.title, name + " ual").not.toContain("Backend title");
        expect(ual.title, name + " ual").not.toContain("{");
        expect(ual.text, name + " ual").toContain("xinput9_1_0.dll");
        expect(ual.text, name + " ual").toContain("Ultimate ASI Loader");
        expect(ual.text, name + " ual").toContain("after Vulkan instance creation");
        expect(ual.text, name + " ual").not.toContain("Backend English");
        expect(ual.text, name + " ual").not.toContain("{");
        if (plugins) expect(ual.text, name + " ual").toContain(plugins);
      }

      const kfMixed = doctorWords((key, ...values) => fill(table[key], values, tag), {
        id: "kiln-files",
        check: "kiln-files",
        level: "problem",
        title: "Backend title",
        text: "Backend English",
        args: { proxy: "another mod", version: "0.2.0-dev.33.6", missing: "0", changed: "1", files: "dinput8.dll", mixedPaired: "xinput1_4.dll" },
      });
      expect(kfMixed.text, name + " kiln-files mixedPaired").toContain("xinput1_4.dll");
      expect(kfMixed.text, name + " kiln-files mixedPaired").not.toContain("{");

      for (const reason of ["mixedReplacement", "unverifiedChaining", "caseCollision", "incomplete", "unresolvedBinary"]) {
        const finding = {
          id: "mixed-components",
          check: "mixed-components" as const,
          level: (reason === "mixedReplacement" || reason === "caseCollision" ? "problem" : "warning") as "problem" | "warning",
          title: "Backend title",
          text: "Backend English",
          args: {
            reason,
            files: reason === "incomplete" ? "xinput1_4.dll" : "dinput8.dll, xinput1_4.dll",
            owner: "Kiln (kiln/.install.json, replaced outside Kiln)",
            missing: "missing_input.dll",
            ...(reason === "incomplete" ? { kilnHealthy: "true" } : {}),
          },
          fix: {
            kind: "advice" as const,
            changes: [],
            lines: [],
            undo: false,
            gameClosed: false,
            steps: ["Backend English step"],
            token: "tok",
          },
        };
        const tLocal = (key: string, ...values: unknown[]) => fill(table[key], values, tag);
        const mc = doctorWords(tLocal, finding);
        expect(mc.title, name + " mc " + reason).toBe(table[`doctor.finding.mixed-components.${reason}Title`]);
        expect(mc.title, name + " mc " + reason).not.toContain("Backend title");
        expect(mc.title, name + " mc " + reason).not.toContain("{");
        expect(mc.text, name + " mc " + reason).toContain(reason === "incomplete" ? "xinput1_4.dll" : "dinput8.dll, xinput1_4.dll");
        expect(mc.text, name + " mc " + reason).not.toContain("Backend English");
        expect(mc.text, name + " mc " + reason).not.toContain("{");
        if (reason === "incomplete") {
          expect(mc.text, name + " mc incomplete").toContain("missing_input.dll");
          expect(mc.text, name + " mc incomplete kilnHealthy").toContain(table["doctor.finding.mixed-components.kilnHealthyNote"]);
        }
        if (reason === "mixedReplacement" || reason === "unresolvedBinary") {
          expect(mc.text, name + " mc " + reason).toContain("Kiln (kiln/.install.json, replaced outside Kiln)");
        }
        const steps = doctorSteps(tLocal, finding);
        expect(steps.length, name + " mc steps " + reason).toBeGreaterThan(0);
        for (const s of steps) {
          expect(s, name + " mc step " + reason).not.toContain("Backend English step");
          expect(s, name + " mc step " + reason).not.toContain("{");
        }
        if (reason === "caseCollision" || reason === "unresolvedBinary") {
          expect(steps.join("\n"), name + " mc step files " + reason).toContain("dinput8.dll, xinput1_4.dll");
        }
      }

      for (const reason of ["startup", "emlBackup", "sfStale", "size", "missing", "different"]) {
        const args = { reason, file: "file.kfc", backupFile: reason === "different" ? "" : "file.bak", size: "7", steamSize: "9", mods: "mod-a, mod-b" };
        const { text } = doctorWords((key, ...values) => fill(table[key], values, tag),
          { id: "game-data-not-steam", check: "game-data", level: "problem", title: "", text: "Backend English", args });
        expect(text).toContain(fill(table[`doctor.finding.game-data.${reason}`], [args], tag));
        expect(text).toContain("mod-a, mod-b");
        expect(text).not.toContain("Backend English");
        expect(text).not.toContain("{");
        if (reason !== "startup" && reason !== "emlBackup" && reason !== "sfStale" && args.backupFile) expect(text).toContain("file.bak");
      }
      for (const count of ["1", "2"]) {
        const details = count === "1"
          ? "big_stacks (emf/mods/big_stacks: big_stacks.dll)"
          : "big_stacks (emf/mods/big_stacks: big_stacks.dll), companion (emf/mods/companion: companion.dll)";
        const args = { count, mods: count === "1" ? "big_stacks" : "big_stacks, companion", paths: "emf/mods/big_stacks", details };
        const { title, text } = doctorWords(
          (key, ...values) => {
            const c = Number((values[0] as Record<string, unknown> | undefined)?.count);
            const resolved = table[key] ?? table[`${key}.${rules.select(c)}`] ?? table[`${key}.other`];
            return fill(resolved, values, tag);
          },
          { id: "incomplete-emf-mods", check: "incomplete-emf-mods", level: "warning", title: "Backend title", text: "Backend text", args }
        );
        expect(title, name + " count=" + count).toContain(count);
        expect(title, name + " count=" + count).not.toContain("Backend title");
        expect(title, name + " count=" + count).not.toContain("{");
        expect(text, name + " count=" + count).toContain(details);
        expect(text, name + " count=" + count).not.toContain("Backend text");
        expect(text, name + " count=" + count).not.toContain("{");
      }
      for (const reason of ["skippedProfile", "skippedDropin", "usedNewerProfile", "usedNewerDropin", "keptProfile", "keptDropin", "usedForcedProfile", "usedForcedDropin"]) {
        const dropin = reason.endsWith("Dropin");
        const finding = {
          id: "emf-lua-host",
          check: "emf-lua-host" as const,
          level: (reason.startsWith("usedNewer") ? "info" : "warning") as "info" | "warning",
          title: "Backend title",
          text: "Backend English",
          args: {
            reason,
            name: "Lua Scripts",
            version: reason.startsWith("usedNewer") ? "1.44.0" : "1.43.0",
            bundledVersion: "1.43.0",
            detail: "PlayerState (96 vs 104)",
            path: "emf/mods/lua",
          },
          fix: dropin
            ? { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, steps: ["Backend English step"], token: "tok" }
            : { kind: "page" as const, changes: [], lines: [], undo: false, gameClosed: false, page: "/", steps: [], token: "tok" },
        };
        const tLocal = (key: string, ...values: unknown[]) => fill(table[key], values, tag);
        const lh = doctorWords(tLocal, finding);
        expect(lh.title, name + " lh " + reason).toContain("Lua Scripts");
        expect(lh.title, name + " lh " + reason).not.toContain("Backend title");
        expect(lh.title, name + " lh " + reason).not.toContain("{");
        expect(lh.title, name + " lh " + reason).not.toContain("\u2014");
        expect(lh.text, name + " lh " + reason).toContain("PlayerState (96 vs 104)");
        expect(lh.text, name + " lh " + reason).toContain("1.43.0");
        expect(lh.text, name + " lh " + reason).not.toContain("Backend English");
        expect(lh.text, name + " lh " + reason).not.toContain("{");
        expect(lh.text, name + " lh " + reason).not.toContain("\u2014");
        if (dropin) {
          expect(lh.text, name + " lh dropin path " + reason).toContain("emf/mods/lua");
          const steps = doctorSteps(tLocal, finding);
          expect(steps.length, name + " lh steps " + reason).toBeGreaterThan(0);
          expect(steps.join("\n"), name + " lh step path " + reason).toContain("emf/mods/lua");
          for (const s of steps) {
            expect(s, name + " lh step " + reason).not.toContain("Backend English step");
            expect(s, name + " lh step " + reason).not.toContain("{");
            expect(s, name + " lh step " + reason).not.toContain("\u2014");
          }
        }
      }
    }
  });

  test("Undo only for a Doctor repair that changed a file and was not undone", () => {
    const base: DoctorRecord = { id: "r", action: "chain-off", finding: "chain-missing", at: "2026-12-12T00:00:00Z", by: "launcher", state: "done", summary: "", changes: [] };
    expect(doctorCanUndo({ ...base, changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(true);
    expect(doctorCanUndo({ ...base, files: [{ from: "dbghelp.dll", backup: "kiln/doctor/backups/r/files/dbghelp.dll", size: 1, sha256: "a" }] })).toBe(true);
    expect(doctorCanUndo({ ...base, action: "repair-eml", files: [{ from: "enshrouded.kfc_resources", backup: "kiln/doctor/backups/r/files/enshrouded.kfc_resources", size: 1, sha256: "a" }] })).toBe(false);
    expect(doctorCanUndo({ ...base, action: "steamcmd-validate", files: [{ from: "dinput8.dll", backup: "copy", size: 1, sha256: "a" }] })).toBe(false);
    expect(doctorCanUndo(base)).toBe(false);
    expect(doctorCanUndo({ ...base, state: "undone", changes: [{ op: "switch-off", path: "kiln/chain.ini", line: "missing.dll" }] })).toBe(false);
    expect(doctorCanUndo({ ...base, action: "steam-verify", state: "waiting" })).toBe(false);
  });

  test("an outdated library API identifies the affected mods in the player's language", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], tag);
      const message = doctorWords(t, {
        id: "community-libraries", check: "community-libraries", level: "warning",
        title: "Backend title", text: "Backend text", args: { reason: "api", mods: "orchard, harvester" },
      });
      expect(message.title, tag).toBe(table["doctor.finding.community-libraries.title"]);
      expect(message.text, tag).toContain("orchard, harvester");
      expect(message.text, tag).not.toContain("{");
      expect(message.text, tag).not.toContain("Backend text");
    }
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

  test("stale-backup repeat-Verify loop game-data findings surface backend loader and backup guidance cleanly", () => {
    const table = flatten(en);
    const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], "en");
    const stateA = doctorWords(t, {
      id: "game-data-not-steam",
      check: "game-data",
      level: "problem",
      title: "The game's data files differ from Steam's files, and a stale backup with a separate loader can repeat a Steam Verify loop.",
      text: "Stale backup on disk: enshrouded.kfc_resources.bak. Confirmed separate data-writing loaders: winmm.dll (ShroudForge), dbghelp.dll (EML). Affected mods: some-eml-mod.",
      args: {
        reason: "size",
        file: "enshrouded.kfc_resources",
        size: "218697728",
        steamSize: "217018368",
        staleBackupLoaders: "winmm.dll (ShroudForge), dbghelp.dll (EML)",
        staleBackupFiles: "enshrouded.kfc.bak, enshrouded.kfc_resources.bak",
        mods: "some-eml-mod",
      },
    });
    expect(stateA.title).toContain("Steam Verify loop");
    expect(stateA.text).toContain("winmm.dll (ShroudForge)");
    expect(stateA.text).toContain("enshrouded.kfc_resources.bak");
    expect(stateA.text).toContain("some-eml-mod");
    expect(stateA.text).not.toContain("{");

    const stateB = doctorWords(t, {
      id: "game-data-not-steam",
      check: "game-data",
      level: "warning",
      title: "Steam's game data is clean now, but a stale backup and separate loader can re-break it on the next start.",
      text: "enshrouded.kfc and enshrouded.kfc_resources currently match Steam's files, but stale backup files remain alongside winmm.dll (ShroudForge).",
      args: {
        reason: "staleBackupAfterVerify",
        staleBackupLoaders: "winmm.dll (ShroudForge)",
        staleBackupFiles: "enshrouded.kfc.bak, enshrouded.kfc_resources.bak",
        mods: "some-eml-mod",
      },
    });
    expect(stateB.title).toContain("clean now");
    expect(stateB.text).toContain("winmm.dll (ShroudForge)");
    expect(stateB.text).not.toContain("{");

    // Empty backend text fallback preserves affected mods, and every non-English locale renders cleanly.
    const emptyStateA = doctorWords(t, {
      id: "game-data-not-steam",
      check: "game-data",
      level: "problem",
      title: "",
      text: "",
      args: {
        reason: "size",
        staleBackupLoaders: "winmm.dll (ShroudForge)",
        staleBackupFiles: "enshrouded.kfc.bak",
        mods: "some-eml-mod",
      },
    });
    expect(emptyStateA.title).toBe(table["doctor.finding.game-data.title"]);
    expect(emptyStateA.text).toContain("some-eml-mod");
    expect(emptyStateA.text).not.toContain("{");

    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json") && n !== "en.json")) {
      const localTable = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const lt = (key: string, ...values: unknown[]) => fill(localTable[key], values as Record<string, unknown>[], tag);
      const renderedA = doctorWords(lt, {
        id: "game-data-not-steam",
        check: "game-data",
        level: "problem",
        title: "Backend loop title",
        text: "Backend loop text naming winmm.dll (ShroudForge).",
        args: {
          reason: "size",
          staleBackupLoaders: "winmm.dll (ShroudForge)",
          staleBackupFiles: "enshrouded.kfc.bak",
          mods: "some-eml-mod",
        },
      });
      expect(renderedA.title, name).toBe("Backend loop title");
      expect(renderedA.text, name).toContain("winmm.dll (ShroudForge)");
      expect(renderedA.text, name).not.toContain("{");

      const renderedEmptyA = doctorWords(lt, {
        id: "game-data-not-steam",
        check: "game-data",
        level: "problem",
        title: "",
        text: "",
        args: {
          reason: "size",
          staleBackupLoaders: "winmm.dll (ShroudForge)",
          staleBackupFiles: "enshrouded.kfc.bak",
          mods: "some-eml-mod",
        },
      });
      expect(renderedEmptyA.title, name).toBe(localTable["doctor.finding.game-data.title"]);
      expect(renderedEmptyA.text, name).toContain("some-eml-mod");
      expect(renderedEmptyA.text, name).not.toContain("{");
    }
  });

  test("KR-2SXV unlisted-mods ShroudForge wording and KR-ZY7P runtime-in-library render cleanly in every locale", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const game = flatten(JSON.parse(readFileSync(new URL(`../../runtime/locales/${name}`, import.meta.url), "utf8")));
      const tag = name.slice(0, -5);
      const rules = new Intl.PluralRules(tag);
      const tLocal = (key: string, ...values: unknown[]) => {
        const c = Number((values[0] as Record<string, unknown> | undefined)?.count);
        const resolved = table[key] ?? table[`${key}.${rules.select(c)}`] ?? table[`${key}.other`];
        return fill(resolved, values, tag);
      };

      for (const reason of ["shroudforgeOff", "shroudforgeOffServer"] as const) {
        const finding = {
          id: "unlisted-mods",
          check: "unlisted-mods" as const,
          level: "warning" as const,
          title: "Backend title",
          text: "Backend text",
          args: { reason, count: "2", mods: "Rusty Core, Rusty City" },
          fix: {
            kind: "advice" as const,
            changes: [],
            lines: [],
            undo: false,
            gameClosed: false,
            steps: ["Backend step"],
            token: "tok",
          },
        };
        const rendered = doctorWords(tLocal, finding);
        expect(rendered.title, `${name} ${reason}`).toContain("2");
        expect(rendered.title, `${name} ${reason}`).not.toContain("Backend title");
        expect(rendered.title, `${name} ${reason}`).not.toContain("{");
        expect(rendered.text, `${name} ${reason}`).toContain("Rusty Core, Rusty City");
        expect(rendered.text, `${name} ${reason}`).not.toContain("Backend text");
        expect(rendered.text, `${name} ${reason}`).not.toContain("{");
        if (reason === "shroudforgeOff") {
          // the path as the game's own menu shows it in this language
          expect(rendered.text, `${name} ${reason}`).toContain(`${game["menu.game_title"]} > ${game["menu.sections.mods"]} > ShroudForge`);
        }
        const steps = doctorSteps(tLocal, finding);
        expect(steps.length, `${name} ${reason} steps`).toBeGreaterThanOrEqual(2);
        expect(steps.join("\n"), `${name} ${reason} steps`).toContain("Rusty Core, Rusty City");
        expect(steps.join("\n"), `${name} ${reason} steps`).not.toContain("Backend step");
        expect(steps.join("\n"), `${name} ${reason} steps`).not.toContain("{");
      }

      for (const reason of ["mixedShroudforgeOff", "mixedShroudforgeOffServer"] as const) {
        const rendered = doctorWords(tLocal, {
          id: "unlisted-mods",
          check: "unlisted-mods",
          level: "warning",
          title: "Backend title",
          text: "Backend text",
          args: { reason, count: "3", mods: "Extra Mod", sfMods: "Rusty Core, Rusty City" },
        });
        expect(rendered.title, `${name} ${reason}`).toContain("3");
        expect(rendered.text, `${name} ${reason}`).toContain("Extra Mod");
        expect(rendered.text, `${name} ${reason}`).toContain("Rusty Core, Rusty City");
        expect(rendered.text, `${name} ${reason}`).not.toContain("{");
      }

      for (const [count, files] of [["1", "coreclr.dll"], ["162", "coreclr.dll, clrjit.dll, kiln-abilities.dll"]] as const) {
        const rtLibFinding = {
          id: "runtime-in-library",
          check: "runtime-in-library" as const,
          level: "warning" as const,
          title: "Backend title",
          text: "Backend text",
          args: { count, files },
          fix: {
            kind: "advice" as const,
            changes: [],
            lines: [],
            undo: false,
            gameClosed: false,
            steps: ["Backend step"],
            token: "tok",
          },
        };
        const rtLib = doctorWords(tLocal, rtLibFinding);
        expect(rtLib.title, `${name} runtime-in-library (${count})`).toContain(count);
        expect(rtLib.title, `${name} runtime-in-library (${count})`).not.toContain("{");
        expect(rtLib.text, `${name} runtime-in-library (${count})`).toContain(count);
        expect(rtLib.text, `${name} runtime-in-library (${count})`).toContain(files);
        expect(rtLib.text, `${name} runtime-in-library (${count})`).not.toContain("{");
        if (tag === "en" && count === "1") {
          expect(rtLib.text).toContain("1 Kiln or .NET runtime file imported as a mod");
        }
        const rtSteps = doctorSteps(tLocal, rtLibFinding);
        expect(rtSteps.length, `${name} runtime-in-library steps`).toBe(2);
        expect(rtSteps.join("\n"), `${name} runtime-in-library steps`).not.toContain("Backend step");
      }

      const voxelOver = doctorWords(tLocal, {
        id: "voxel-store-over-vanilla",
        check: "voxel-store",
        level: "info",
        title: "Backend title",
        text: "Backend text",
        args: { reason: "overVanilla", version: "0.2.0-dev.33.10", worldCount: "1", worlds: "Mega Citadel" },
      });
      expect(voxelOver.title, `${name} voxel-store overVanilla`).not.toContain("{");
      expect(voxelOver.text, `${name} voxel-store overVanilla`).toContain("0.2.0-dev.33.10");
      expect(voxelOver.text, `${name} voxel-store overVanilla`).toContain("Mega Citadel");
      expect(voxelOver.text, `${name} voxel-store overVanilla`).not.toContain("{");

      const voxelCappedFinding = {
        id: "voxel-store-capped",
        check: "voxel-store" as const,
        level: "warning" as const,
        title: "Backend title",
        text: "Backend text",
        args: { reason: "capped", config: "kiln/config/build.json", setting: "voxelStoreMaxMiB" },
        fix: {
          kind: "advice" as const,
          changes: [],
          lines: [],
          undo: false,
          gameClosed: false,
          steps: ["Backend step"],
          token: "",
        },
      };
      const voxelCapped = doctorWords(tLocal, voxelCappedFinding);
      expect(voxelCapped.title, `${name} voxel-store capped`).not.toContain("{");
      expect(voxelCapped.text, `${name} voxel-store capped`).toContain("voxelStoreMaxMiB");
      expect(voxelCapped.text, `${name} voxel-store capped`).toContain("kiln/config/build.json");
      expect(voxelCapped.text, `${name} voxel-store capped`).not.toContain("{");
      const voxelSteps = doctorSteps(tLocal, voxelCappedFinding);
      expect(voxelSteps.length, `${name} voxel-store steps`).toBe(2);
      expect(voxelSteps.join("\n"), `${name} voxel-store steps`).toContain("voxelStoreMaxMiB");
      expect(voxelSteps.join("\n"), `${name} voxel-store steps`).not.toContain("Backend step");
    }
  });

  test("(33.13) a repeated Steam check reads as a loop with steps in every locale, never as Steam's check again", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    const english = flatten(en);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], tag);
      const loop = (args: Record<string, string>) => ({
        id: "game-data-not-steam", check: "game-data" as const, level: "warning" as const, title: "Backend title", text: "Backend English", args,
        fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, token: "", steps: ["Backend step 1", "Backend step 2", "Backend step 3"] },
      });
      const plain = loop({ reason: "verifyLoop", mismatch: "size", file: "enshrouded.kfc", size: "9437201", steamSize: "9437184", backupFile: "enshrouded.kfc.bak", mods: "mod-a" });
      const w = doctorWords(t, plain);
      expect(w.title, name).toBe(table["doctor.finding.game-data.verifyLoopTitle"]);
      expect(w.text, name).toContain(fill(table["doctor.finding.game-data.size"], [plain.args], tag));
      expect(w.text, name).toContain(table["doctor.finding.game-data.verifyLoop"]);
      expect(w.text, name).toContain("mod-a");
      // not the clean-copy advice that sends the player to Steam's check, and not the backend's English
      expect(w.text, name).not.toContain(table["doctor.finding.game-data.text"]);
      expect(w.text, name).not.toContain("Backend English");
      expect(w.text, name).not.toContain("{");
      const found = doctorWords(t, loop({ ...plain.args, staleBackupLoaders: "winmm.dll (ShroudForge)", staleBackupFiles: "enshrouded.kfc.bak" }));
      expect(found.title, name).toBe(w.title);
      expect(found.text, name).toContain("winmm.dll (ShroudForge)");
      expect(found.text, name).toContain(fill(table["doctor.finding.game-data.verifyLoopLoaders"], [{ staleBackupLoaders: "winmm.dll (ShroudForge)", staleBackupFiles: "enshrouded.kfc.bak" }], tag));
      expect(found.text, name).not.toContain("{");
      const steps = doctorSteps(t, plain);
      expect(steps.length, name).toBe(3);
      expect(steps.join("\n"), name).toContain("enshrouded.kfc_resources");
      expect(steps.join("\n"), name).not.toContain("Backend step");
      // with the old backup and the other loaders Kiln found, the steps name both (moved first, then Steam's check once):
      // each loader with its own action (Runtime, out of the game folder, off in its chain file), never its label
      const staleArgs = {
        ...plain.args, staleBackupFiles: "enshrouded.kfc.bak, enshrouded.kfc_resources.bak",
        staleBackupLoaders: "dinput8.dll (ShroudForge), winmm.dll (ShroudForge), dbghelp.dll (modified EML: Holster Toggle), kiln/chain/sf.dll (ShroudForge), eml/loader.dll (EML)",
        staleLoadersRuntime: "dinput8.dll", staleLoadersMove: "winmm.dll, dbghelp.dll", staleLoadersChain: "kiln/chain/sf.dll", staleLoadersEmfChain: "eml/loader.dll",
        modifiedEml: "dbghelp.dll (Holster Toggle)",
      };
      const staleSteps = doctorSteps(t, loop(staleArgs));
      expect(staleSteps.length, name).toBe(3);
      expect(staleSteps[1], name).toContain("enshrouded.kfc.bak, enshrouded.kfc_resources.bak");
      for (const [key, values] of [
        ["loaderRuntime", { file: "dinput8.dll" }], ["loaderMove", { files: "winmm.dll, dbghelp.dll" }], ["loaderChain", { files: "kiln/chain/sf.dll" }],
        ["loaderEmfChain", { files: "eml/loader.dll" }], ["loaderModified", { modifiedEml: "dbghelp.dll (Holster Toggle)" }],
      ] as const) {
        expect(staleSteps[1], `${name} ${key}`).toContain(fill(table[`doctor.steps.game-data.${key}`], [values], tag));
      }
      expect(staleSteps[1], name).not.toContain("(ShroudForge)");
      expect(staleSteps.join("\n"), name).not.toContain("{");
      expect(staleSteps.join("\n"), name).not.toContain("Backend step");
      // only the groups the backend named; without any (no action values), the backend's own steps, never a label to move
      const moveOnly = doctorSteps(t, loop({ ...plain.args, staleBackupFiles: "enshrouded.kfc.bak", staleBackupLoaders: "winmm.dll (ShroudForge)", staleLoadersMove: "winmm.dll" }));
      expect(moveOnly[1], name).toContain(fill(table["doctor.steps.game-data.loaderMove"], [{ files: "winmm.dll" }], tag));
      expect(moveOnly[1], name).not.toContain("chain.ini");
      expect(moveOnly[1], name).not.toContain("dinput8");
      expect(doctorSteps(t, loop({ ...plain.args, staleBackupFiles: "enshrouded.kfc.bak", staleBackupLoaders: "winmm.dll (ShroudForge)" })), name)
        .toEqual(["Backend step 1", "Backend step 2", "Backend step 3"]);
      // the dialog's notes for steps only
      for (const key of ["doctor.quick.noteOpen", "doctor.quick.deckOpen", "doctor.quick.remember"]) expect(table[key], `${name} ${key}`).toBeTruthy();
      if (tag !== "en") {
        for (const key of ["doctor.finding.game-data.verifyLoopTitle", "doctor.finding.game-data.verifyLoop", "doctor.finding.game-data.verifyLoopLoaders",
          "doctor.steps.game-data.verifyLoop", "doctor.steps.game-data.verifyLoopLoaders", "doctor.steps.game-data.loaderRuntime", "doctor.steps.game-data.loaderMove",
          "doctor.steps.game-data.loaderChain", "doctor.steps.game-data.loaderEmfChain", "doctor.steps.game-data.loaderModified",
          "doctor.quick.noteOpen", "doctor.quick.deckOpen", "doctor.quick.remember"]) {
          expect(table[key], `${name} ${key} is translated`).not.toBe(english[key]);
        }
      }
    }
  });

  test("(33.25, KR-2QZ6) a loop after a Steam check Kiln asked for but did not see finish never says the check ran", () => {
    const english = flatten(en);
    const t = (key: string, ...values: unknown[]) => fill(english[key], values as Record<string, unknown>[], "en");
    const loop = (args: Record<string, string>) => ({
      id: "game-data-not-steam", check: "game-data" as const, level: "warning" as const, title: "Backend title", text: "Backend English",
      args: { reason: "verifyLoop", mismatch: "size", file: "enshrouded.kfc", size: "9437201", steamSize: "9437184", mods: "mod-a", verifyAt: "2026-12-21T14:50:00Z", ...args },
      fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, token: "", steps: ["Backend step 1", "Backend step 2", "Backend step 3"] },
    });
    // the launcher's own words for it (review: every locale has them), never the "already ran" words
    const waiting = doctorWords(t, loop({ verifyState: "waiting" }));
    expect(waiting.title).toBe(english["doctor.finding.game-data.verifyLoopWaitingTitle"]);
    const asked = fill(english["doctor.finding.game-data.verifyLoopWaiting"], [{ verifyAt: fmtTime("2026-12-21T14:50:00Z") }], "en");
    expect(waiting.text).toBe([fill(english["doctor.finding.game-data.size"], [{ file: "enshrouded.kfc", size: "9437201", steamSize: "9437184" }], "en"),
      asked, fill(english["doctor.finding.game-data.affectedMods"], [{ mods: "mod-a" }], "en")].join(" "));
    // the request's time in the shown language's format (ui/format fmtTime), not the record's RFC 3339
    expect(waiting.text).not.toContain("2026-12-21T14:50:00Z");
    expect(waiting.text).not.toContain(english["doctor.finding.game-data.verifyLoop"]);
    // a record Kiln saw finish, or a backend before 33.25 (no state): Steam's check ran, as before
    for (const args of [{ verifyState: "done" }, {}]) {
      const done = doctorWords(t, loop(args));
      expect(done.title).toBe(english["doctor.finding.game-data.verifyLoopTitle"]);
      expect(done.text).toContain(english["doctor.finding.game-data.verifyLoop"]);
    }
    // the steps stay the same: the state changes only what the finding says happened
    expect(doctorSteps(t, loop({ verifyState: "waiting" }))).toEqual(doctorSteps(t, loop({ verifyState: "done" })));
  });

  test("(33.25, KR-2QZ6) every locale has its own words for a loop after a Steam check Kiln did not see finish", () => {
    const dir = import.meta.dir + "/../src/i18n/";
    const english = flatten(en);
    const key = "doctor.finding.game-data.verifyLoopWaiting";
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(dir + name, "utf8")));
      for (const k of [key, `${key}Title`]) {
        expect(table[k], name + " " + k).toBeTruthy();
        // not the words of a check Kiln saw finish
        expect(table[k], name + " " + k).not.toBe(table[k.replace("Waiting", "")]);
        if (name !== "en.json") expect(table[k], name + " " + k).not.toBe(english[k]);
      }
      expect(placeholders(table[key]), name).toEqual(["verifyAt"]);
      const t = (k: string, ...values: unknown[]) => fill(table[k], values as Record<string, unknown>[], name.slice(0, -5));
      const words = doctorWords(t, {
        id: "game-data-not-steam", check: "game-data", level: "warning", title: "Backend title", text: "Backend English",
        args: { reason: "verifyLoop", mismatch: "different", verifyState: "waiting", verifyAt: "2026-12-21T14:50:00Z" },
        fix: { kind: "advice", changes: [], lines: [], undo: false, gameClosed: false, token: "", steps: [] },
      });
      expect(words.title, name).toBe(table[`${key}Title`]);
      expect(words.text, name).toContain(fill(table[key], [{ verifyAt: fmtTime("2026-12-21T14:50:00Z") }], name.slice(0, -5)));
    }
  });

  test("(33.23) a world loaded without mod content: the steps are each locale's own, also when kiln.log ends before the copy's answer", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const tag = name.slice(0, -5);
      const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], tag);
      const finding = (reason: string) => ({
        id: "missing-content", check: "missing-content" as const, level: "warning" as const, title: "Backend title", text: "Backend English",
        args: { reason, placed: "chestmod: Big Chest" },
        fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, token: "", steps: ["Backend step 1", "Backend step 2", "Backend step 3"] },
      });
      // "unknown": kiln.log ends before Kiln said how the copy went (kiln-manage doctor/missing_content.rs gives the steps of "notCopied")
      for (const [reason, key] of [["copied", "copied"], ["notCopied", "notCopied"], ["unknown", "notCopied"], ["kept", "kept"]] as const) {
        expect(doctorSteps(t, finding(reason)), `${name} ${reason}`).toEqual(table[`doctor.steps.missing-content.${key}`].split("\n").filter(Boolean));
      }
    }
  });

  test("the Embervale Toolkit: certain and probable told apart, and added to the changed game data in every locale", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const t = (key: string, ...values: unknown[]) => fill(table[key], values as Record<string, unknown>[], name.slice(0, -5));
      const own = (key: string) => table[`doctor.finding.embervale-toolkit.${key}`];
      const found = { id: "embervale-toolkit", check: "embervale-toolkit" as const, level: "info" as const, title: "Backend title", text: "Backend English." };
      const sure = doctorWords(t, { ...found, args: { file: "winmm.dll" } });
      expect(sure.title, name).toBe(own("title"));
      expect(sure.text, name).toContain("winmm.dll");
      const maybe = doctorWords(t, { ...found, args: { file: "powrprof.dll", reason: "probably", sign: "embervale_mods" } });
      expect(maybe.title, name).toBe(own("probablyTitle"));
      expect(maybe.title, name).not.toBe(sure.title);
      expect(maybe.text, name).toContain("embervale_mods");

      const data = { id: "game-data-not-steam", check: "game-data" as const, level: "problem" as const, title: "Backend title", text: "Backend English." };
      const args = { reason: "size", file: "enshrouded.kfc", size: "2", steamSize: "1", backupFile: "enshrouded.kfc.bak" };
      const plain = doctorWords(t, { ...data, args });
      const toolkit = { ...args, toolkit: "certain", toolkitFile: "winmm.dll", toolkitWriter: "likely" };
      const likely = doctorWords(t, { ...data, args: toolkit });
      expect(likely.text, name).toBe(`${plain.text} ${fill(own("here"), [toolkit])} ${own("writerLikely")} ${own("again")}`);
      const probable = { ...args, toolkit: "probably", toolkitFile: "winmm.dll", toolkitSign: "embervale_mods", toolkitWriter: "also" };
      expect(doctorWords(t, { ...data, args: probable }).text, name).toBe(`${plain.text} ${fill(own("hereProbably"), [probable])} ${own("writerAlso")} ${own("again")}`);
    }
  });

  test("hardly any room left for mod creatures: each table that runs short, in every language", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const t = (key: string, ...values: unknown[]) => fill(table[key], values, name.slice(0, -5));
      const finding = {
        id: "creature-room-low",
        check: "creature-room" as const,
        level: "warning" as const,
        title: "Backend title",
        text: "Backend English",
        args: { sequenceLeft: "126", sequenceOf: "1,926", sequenceUsers: "War Horse 1,800" },
        fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, steps: ["Backend English step"], token: "" },
      };
      const { title, text } = doctorWords(t, finding);
      expect(title, name).toBe(table["doctor.finding.creature-room.title"]);
      expect(text, name).toContain("War Horse 1,800");
      expect(text, name).toContain("1,926");
      expect(text, name).not.toContain("{");
      expect(text, name).not.toContain("Backend");
      const steps = doctorSteps(t, finding);
      expect(steps.length, name).toBe(2);
      expect(steps.join(" "), name).toContain("/kiln.templates");
      const both = doctorWords(t, { ...finding, args: { ...finding.args, templateLeft: "54", templateOf: "546", templateUsers: "War Horse 492" } });
      expect(both.text, name).toContain("War Horse 492");
      expect(both.text, name).toContain("546");
    }
  });

  test("effects without room for their textures: the texture and the mods, in every language, and no step takes a mod out", () => {
    const dir = new URL("../src/i18n/", import.meta.url);
    for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
      const table = flatten(JSON.parse(readFileSync(new URL(name, dir), "utf8")));
      const t = (key: string, ...values: unknown[]) => fill(table[key], values, name.slice(0, -5));
      const finding = {
        id: "effect-textures-full",
        check: "effect-textures" as const,
        level: "warning" as const,
        title: "Backend title",
        text: "Backend English",
        args: { texture: "vfx_ribbon_soft", mods: "More Spells 127 MiB" },
        fix: { kind: "advice" as const, changes: [], lines: [], undo: false, gameClosed: false, steps: ["Backend English step"], token: "" },
      };
      const { title, text } = doctorWords(t, finding);
      expect(title, name).toBe(table["doctor.finding.effect-textures.title"]);
      expect(text, name).toContain("vfx_ribbon_soft");
      expect(text, name).toContain("More Spells 127 MiB");
      expect(text, name).not.toContain("{");
      expect(text, name).not.toContain("Backend");
      expect(doctorSteps(t, finding).length, name).toBe(3);
      const slots = doctorWords(t, { ...finding, args: { mods: "More Spells 93" } });
      expect(slots.text, name).toContain("More Spells 93");
      expect(slots.text, name).not.toContain("{");
    }
  });
});
