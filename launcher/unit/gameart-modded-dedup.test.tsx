// Settings > Advanced > Game art > Save editor: defensively deduplicate mod names even when two profiles pin
// different versions of the same mod or legacy cached metadata (< 33.10) repeats archived library entries.
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { AppInfo, AssetsStatus } from "../src/api/commands";
import { ASSETS_KEY } from "../src/components/GameArt";
import type { SettingsCtx } from "../src/pages/settings/model";
import { SettingsViewProvider, type SettingsView } from "../src/pages/settings/parts";
import { ArtGroup, uniqueModNames } from "../src/pages/settings/sections/Advanced";

function renderArt(status: AssetsStatus): string {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  qc.setQueryData(ASSETS_KEY, status);
  const ctx = {
    info: { version: "0.2.0-dev", mock: false } as AppInfo,
    schema: null,
    values: {},
    client: true,
    nexus: false,
    crucible: false,
    dist: "direct",
    tauri: true,
    festive: false,
  } as unknown as SettingsCtx;
  const view: SettingsView = { ctx, hits: null, words: [], items: new Map(), jump: () => {} };
  return renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <SettingsViewProvider value={view}>
        <ArtGroup />
      </SettingsViewProvider>
    </QueryClientProvider>,
  );
}

function sampleStatus(mods: string[]): AssetsStatus {
  return {
    root: "/tmp/kiln-data",
    editor: {
      present: true,
      bytes: 1024,
      source: "game",
      build: "1287369",
      current: true,
      canExtract: true,
      counts: { icons: 100, ui: 10 },
      extracted: null,
      modded: {
        items: 1,
        icons: 0,
        current: true,
        version: "abc123",
        generated: null,
        mods,
      },
    },
    admin: {
      map: false,
      catalog: false,
      bytes: 0,
      canExtract: true,
    },
  };
}

test("uniqueModNames deduplicates repeated and mixed-case mod names while preserving display order", () => {
  expect(uniqueModNames(Array(32).fill("kiln-auto-loot"))).toEqual(["kiln-auto-loot"]);
  expect(uniqueModNames(["Kiln-Auto-Loot", "more-spells", "kiln-auto-loot", "MORE-SPELLS", "ledger"])).toEqual([
    "Kiln-Auto-Loot",
    "more-spells",
    "ledger",
  ]);
  expect(uniqueModNames(["", "   ", " kiln-auto-loot ", "kiln-auto-loot"])).toEqual(["kiln-auto-loot"]);
});

test("ArtGroup renders each mod name once even with legacy duplicate metadata", () => {
  const repeated = [...Array(32).fill("kiln-auto-loot"), "Kiln-Auto-Loot", "more-spells", "more-spells"];
  const html = renderArt(sampleStatus(repeated));
  expect(html).toContain("Mod items: 1 · kiln-auto-loot, more-spells");
  expect(html).not.toContain("kiln-auto-loot, kiln-auto-loot");
  expect(html.match(/kiln-auto-loot/gi)?.length).toBe(1);
  expect(html.match(/more-spells/gi)?.length).toBe(1);
});

test("ArtGroup falls back to the no-mods label when modded.mods has no non-empty names", () => {
  const html = renderArt(sampleStatus(["", "   "]));
  expect(html).toContain("Mod items: 1 · no mods");
});
