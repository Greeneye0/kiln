// A server mod row's note while a change waits for the server's restart (src/modInstall/Server.tsx ServerRowUpdate): a mod
// that leaves is named as everywhere else, by its name, not by its id.
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import { ServerRowUpdate } from "../src/modInstall/Server";
import type { ModInstall, RowMod } from "../src/modInstall/useModInstall";
import { setLanguage } from "../src/i18n";

const row = (removed: boolean) => {
  const mod: RowMod = { kind: "kiln", id: "frost.petpack", entry: null };
  const mi = { at: {}, data: { server: { pending: [{ id: "p1", part: false, mods: [
    { kind: "kiln", id: "frost.petpack", name: "Pet Pack", removed, to: { version: "1.2.0" } },
  ] }] } } } as unknown as ModInstall;
  return renderToStaticMarkup(<QueryClientProvider client={new QueryClient()}><ServerRowUpdate mi={mi} mod={mod} fallback={null} /></QueryClientProvider>);
};

test("a mod that leaves at the server's restart is named by its name, not its id", () => {
  setLanguage("en");
  const html = row(true);
  expect(html).toContain("Pet Pack");
  expect(html).not.toContain("frost.petpack");
});

test("a mod that stays says it goes live at the restart", () => {
  setLanguage("en");
  expect(row(false)).toContain('data-testid="row-pending"');
});
