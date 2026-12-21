// "Open config folder" in the Configs window (kiln#349: a player looked for rules.json in the game folder, while the game
// used the loaded profile's). It is there whatever the list holds: beside the files, and with no file yet. The window
// names only whose configs it shows; the folder is the backend's (config_open_folder).
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import type { ConfigFileInfo, ConfigTarget } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { ConfigEditor } from "../src/components/ConfigEditor";

const file: ConfigFileInfo = { file: "rules.json", mod: null, kind: "kiln", hasSchema: false, modVersion: null, modified: null, orphaned: false };

function render(target: ConfigTarget, list: ConfigFileInfo[], readOnly = false) {
  const qc = new QueryClient();
  qc.setQueryData(qk.configs(target), list);
  return renderToStaticMarkup(<QueryClientProvider client={qc}><ConfigEditor target={target} readOnly={readOnly} /></QueryClientProvider>);
}
const buttons = (html: string) => (html.match(/<button[^>]*>.*?<\/button>/g) ?? []).filter((b) => b.includes("Open config folder"));

for (const target of [{ profile: "work" }, { server: "home" }, { game: "steam-client" }] as ConfigTarget[]) {
  test(`one button for ${JSON.stringify(target)}, with files and without`, () => {
    expect(buttons(render(target, [file]))).toHaveLength(1);
    expect(buttons(render(target, []))).toHaveLength(1);
    // looking is allowed where changing is not
    expect(buttons(render(target, [file], true))).toHaveLength(1);
  });
}
