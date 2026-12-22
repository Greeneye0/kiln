// Unit tests for portable save export/import (mock commands, safety guards, locale coverage, modal rendering).
import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { readdirSync, readFileSync } from "node:fs";
import * as dom from "react-dom";
import { renderToStaticMarkup } from "react-dom/server";
import type {
  SaveBackup,
  TransferExportResult,
  TransferImportResult,
  TransferInspectResult,
  TransferSummary,
} from "../src/api/commands";
import { ExportTransferModal, ImportTransferModal, transferFileName } from "../src/components/SaveTransfer";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";

function ensureStorage() {
  const store = new Map<string, string>();
  (globalThis as { localStorage?: unknown }).localStorage ??= {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => void store.set(k, v),
    removeItem: (k: string) => void store.delete(k),
  };
}

let portalSpy: ReturnType<typeof spyOn> | null = null;
let patchedDocument = false;
let hadDocument = false;
let prevDocumentDesc: PropertyDescriptor | undefined;

afterEach(() => {
  portalSpy?.mockRestore();
  portalSpy = null;
  if (patchedDocument) {
    if (hadDocument) {
      if (prevDocumentDesc) Object.defineProperty(globalThis, "document", prevDocumentDesc);
    } else {
      Reflect.deleteProperty(globalThis, "document");
    }
    patchedDocument = false;
    hadDocument = false;
    prevDocumentDesc = undefined;
  }
});

test("transferFileName formats kiln-only and full zip filenames cleanly", () => {
  const d = new Date(2026, 11, 9, 14, 5, 0);
  expect(transferFileName("kiln-only", d)).toBe("kiln-mod-data-2026-12-09.zip");
  expect(transferFileName("full", d)).toBe("kiln-full-saves-2026-12-09.zip");
});

test("mock save transfer summary, export, inspect, overwrite safety backup, and security refusals", async () => {
  ensureStorage();
  const { mockInvoke, mockStartOutside, mockStopGame } = await import("../src/api/mock");
  const gid = "client-steam";

  const sum = await mockInvoke<TransferSummary>("saves_transfer_summary", { gameId: gid });
  expect(sum.characterDataFiles).toBeGreaterThan(0);
  expect(sum.worldDataFiles).toBeGreaterThan(0);
  expect(sum.vanillaSaveFiles).toBeGreaterThan(0);

  // Refused while game runs
  mockStartOutside(0, gid);
  await expect(
    mockInvoke("saves_export_transfer", { gameId: gid, path: "blocked.zip", scope: "kiln-only" }),
  ).rejects.toThrow();
  await expect(
    mockInvoke("saves_import_transfer", { gameId: gid, path: "cross-win-kiln.zip", allowOverwrite: true }),
  ).rejects.toThrow();
  mockStopGame(gid);

  // Export Kiln-only bundle
  const expKiln = await mockInvoke<TransferExportResult>("saves_export_transfer", {
    gameId: gid,
    path: "roundtrip-kiln.zip",
    scope: "kiln-only",
  });
  expect(expKiln.scope).toBe("kiln-only");
  expect(expKiln.vanillaSaveFiles).toBe(0);
  expect(expKiln.files).toBe(expKiln.characterDataFiles + expKiln.worldDataFiles);

  // Export Full bundle
  const expFull = await mockInvoke<TransferExportResult>("saves_export_transfer", {
    gameId: gid,
    path: "roundtrip-full.zip",
    scope: "full",
  });
  expect(expFull.scope).toBe("full");
  expect(expFull.vanillaSaveFiles).toBeGreaterThan(0);

  // Refuses unsafe/corrupt archives on inspect
  await expect(mockInvoke("saves_inspect_transfer", { gameId: gid, path: "bad-zipslip.zip" })).rejects.toThrow();
  await expect(mockInvoke("saves_inspect_transfer", { gameId: gid, path: "bad-dll.zip" })).rejects.toThrow();
  await expect(mockInvoke("saves_inspect_transfer", { gameId: gid, path: "corrupt.zip" })).rejects.toThrow();

  // Inspect cross-platform Windows bundle and verify overwrite guard + safety backup
  const insp = await mockInvoke<TransferInspectResult>("saves_inspect_transfer", {
    gameId: gid,
    path: "cross-win-kiln.zip",
  });
  expect(insp.sourceOs).toBe("windows");
  expect(insp.crossPlatform).toBe(true);
  expect(insp.overwriteCount).toBeGreaterThan(0);
  expect(insp.overwriteFiles.length).toBe(insp.overwriteCount);

  await expect(
    mockInvoke("saves_import_transfer", { gameId: gid, path: "cross-win-kiln.zip", allowOverwrite: false }),
  ).rejects.toThrow();

  const imp = await mockInvoke<TransferImportResult>("saves_import_transfer", {
    gameId: gid,
    path: "cross-win-kiln.zip",
    allowOverwrite: true,
  });
  expect(imp.overwrittenFiles).toBe(insp.overwriteCount);
  expect(imp.backupId).toBeTruthy();

  const bks = await mockInvoke<SaveBackup[]>("saves_backups", { gameId: gid });
  expect(bks.some((b) => b.id === imp.backupId && b.reason === "restore")).toBe(true);
});

test("every locale translates all saveTransfer keys", () => {
  const keys = [
    "saveTransfer.title",
    "saveTransfer.sub",
    "saveTransfer.exportAction",
    "saveTransfer.importAction",
    "saveTransfer.scopeKiln",
    "saveTransfer.scopeFull",
    "saveTransfer.exportTitle",
    "saveTransfer.importTitle",
    "saveTransfer.inspectRefusedTitle",
    "saveTransfer.overwriteConfirm",
    "saveTransfer.cleanImportHint",
  ];
  const english = flatten(en as never) as Record<string, string>;
  const dir = import.meta.dir + "/../src/i18n/";
  const files = readdirSync(dir).filter((f) => f.endsWith(".json") && f !== "en.json");
  expect(files.length).toBe(10);
  for (const f of files) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8"))) as Record<string, string>;
    for (const k of keys) {
      expect(typeof english[k], `en.json missing ${k}`).toBe("string");
      expect(typeof table[k], `${f} missing ${k}`).toBe("string");
      expect(table[k], `${f} ${k} still English`).not.toBe(english[k]);
    }
  }
});

test("ExportTransferModal disables submit when empty or running, and ImportTransferModal starts disabled without path", () => {
  prevDocumentDesc = Object.getOwnPropertyDescriptor(globalThis, "document");
  hadDocument = prevDocumentDesc !== undefined;
  patchedDocument = true;
  Object.defineProperty(globalThis, "document", {
    value: { querySelector: () => null, body: {}, documentElement: { lang: "en" } },
    configurable: true,
  });
  portalSpy = spyOn(dom, "createPortal").mockImplementation((node) => node as never);

  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  try {
    const emptySummary: TransferSummary = {
      characterDataFiles: 0,
      characterDataBytes: 0,
      worldDataFiles: 0,
      worldDataBytes: 0,
      vanillaSaveFiles: 0,
      vanillaSaveBytes: 0,
      steamCloud: false,
      profile: null,
    };
    const emptyHtml = renderToStaticMarkup(
      <QueryClientProvider client={qc}>
        <ExportTransferModal
          open
          onClose={() => {}}
          gameId="client-steam"
          running={false}
          summary={emptySummary}
          onDone={() => {}}
        />
      </QueryClientProvider>,
    );
    expect(emptyHtml).toContain('data-testid="save-transfer-empty-warn"');
    const submitBtn = emptyHtml.match(/<button\b[^>]*data-testid="save-transfer-export-submit"[^>]*>/)?.[0] ?? "";
    expect(submitBtn).toContain('disabled=""');
    expect(submitBtn).not.toContain("data-autofocus");

    const loadingHtml = renderToStaticMarkup(
      <QueryClientProvider client={qc}>
        <ExportTransferModal
          open
          onClose={() => {}}
          gameId="client-steam"
          running={false}
          summary={null}
          onDone={() => {}}
        />
      </QueryClientProvider>,
    );
    expect(loadingHtml).not.toContain('data-testid="save-transfer-empty-warn"');
    const loadingBtn = loadingHtml.match(/<button\b[^>]*data-testid="save-transfer-export-submit"[^>]*>/)?.[0] ?? "";
    expect(loadingBtn).toContain('disabled=""');
    expect(loadingBtn).not.toContain("data-autofocus");

    const impHtml = renderToStaticMarkup(
      <QueryClientProvider client={qc}>
        <ImportTransferModal
          open
          onClose={() => {}}
          gameId="client-steam"
          initialPath={null}
          running={false}
          onDone={() => {}}
        />
      </QueryClientProvider>,
    );
    const impBtn = impHtml.match(/<button\b[^>]*data-testid="save-transfer-import-submit"[^>]*>/)?.[0] ?? "";
    expect(impBtn).toContain('disabled=""');
  } finally {
    qc.clear();
  }
});
