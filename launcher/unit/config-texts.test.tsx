// The Configs window in the mod's own words (kiln#505): config_texts gives a config's `config.*` texts, the form shows the
// names, descriptions, options and captions in the launcher's language, and the file list names a config by its caption
// (`config.<file>/name`) with the file name under it. No texts: as before, and no error.
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { ConfigDocument, ConfigFileInfo, ConfigTarget, ConfigTexts, SchemaSnapshot } from "../src/api/commands";
import { COMMANDS } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { mockInvoke } from "../src/api/mock";
import { ConfigEditor } from "../src/components/ConfigEditor";

const info = (file: string, mod: string): ConfigFileInfo =>
  ({ file, mod, kind: "kiln", hasSchema: true, modVersion: null, modified: null, orphaned: false });
const schema = (file: string, id: string): SchemaSnapshot => ({
  format: 1, source: "kiln", file, id, mod: "pickup", sections: [],
  entries: [
    { path: "enabled", type: "bool", comment: "Pick things up", default: true, requiresRestart: false, synced: false },
    { path: "mode", type: "enum", comment: null, default: "TakeAll", requiresRestart: false, synced: false, options: ["TakeAll", "LeaveRest"] },
  ],
}) as SchemaSnapshot;
const doc = (file: string, id: string): ConfigDocument => ({ file, text: "{}", values: {}, schema: schema(file, id), errors: [] });
const LIST = [info("pickup.json", "pickup"), info("pickup-server.json", "pickup")];
const TEXTS: Record<string, ConfigTexts> = {
  "pickup.json": { mod: "pickup", file: "", languages: { en: { "config.enabled.name": "Pick up" } } },
  "pickup-server.json": { mod: "pickup", file: "server", languages: { en: {
    "config.server/name": "Server settings",
    "config.server/enabled.name": "Pick up for everyone",
    "config.enabled.description": "Everyone on the server picks things up.",
    "config.mode.options.LeaveRest": "Leave the rest",
  } } },
};

const target: ConfigTarget = { profile: "work" };
function render(initial: string, texts: Record<string, ConfigTexts> | null) {
  const qc = new QueryClient();
  qc.setQueryData(qk.configs(target), LIST);
  for (const f of LIST) {
    qc.setQueryData(qk.config(target, f.file), doc(f.file, f.file.replace(/\.json$/, "")));
    if (texts) qc.setQueryData(qk.configTexts(target, f.file), texts[f.file]);
  }
  return renderToStaticMarkup(<QueryClientProvider client={qc}><ConfigEditor target={target} initial={initial} /></QueryClientProvider>);
}
const titles = (html: string) => [...html.matchAll(/class="k-item-title k-ellipsis">([^<]*)<\/span><span class="k-item-sub k-mono k-ellipsis">([^<]*)</g)].map((m) => [m[1], m[2]]);
const labels = (html: string) => [...html.matchAll(/<label[^>]*>([^<]*)<\/label>/g)].map((m) => m[1]);

test("the list names a config by its caption, the file name under it, and the form speaks the mod's words", () => {
  const html = render("pickup-server.json", TEXTS);
  expect(titles(html)).toEqual([["pickup", "pickup.json"], ["Server settings", "pickup-server.json"]]);
  expect(labels(html)).toEqual(["Pick up for everyone", "Mode"]);
  expect(html).toContain("Everyone on the server picks things up.");
  expect(html).not.toContain("Pick things up");
  expect(html).toContain("Leave the rest");
});

test("without texts the window is as it was", () => {
  const html = render("pickup-server.json", null);
  expect(titles(html)).toEqual([["pickup", "pickup.json"], ["pickup", "pickup-server.json"]]);
  expect(labels(html)).toEqual(["Enabled", "Mode"]);
  expect(html).toContain("Pick things up");
});

test("config_texts is a command, and the mock gives no texts and the config's name within its mod", async () => {
  expect(COMMANDS).toContain("config_texts");
  const none = await mockInvoke("config_texts", { target: { profile: "no-such" }, file: "nothing.json" });
  expect(none).toEqual({ mod: null, file: "", languages: {} });
});
