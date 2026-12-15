// UI blocks' structural checks agree with the compiler; no game or browser is started.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";

const require = createRequire(new URL("../../launcher/package.json", import.meta.url));
const Ajv2020 = require("ajv/dist/2020.js");

const read = name => JSON.parse(readFileSync(new URL(`../${name}`, import.meta.url), "utf8"));
const ajv = new Ajv2020({ strict: false, validateFormats: false });
ajv.addSchema(read("common.schema.json"));
ajv.addSchema(read("kiln-vfx.schema.json"));
ajv.addSchema(read("kiln-quests.schema.json"));
const validate = ajv.compile(read("kiln-blocks.schema.json"));
const row = { type: "text", text: "{game.fps:0}" };
const window = { title: { en: "Settings", de: "Einstellungen" }, rows: [row] };
const check = (value, expected) => assert.equal(validate({ format: 1, ...value }), expected, JSON.stringify(validate.errors));
check({ windows: { settings: window }, hudLines: { fps: { text: "{game.fps:0}", anchor: "topRight" } }, keyBindings: { open: { key: "F8", does: { openWindow: "settings" } } } }, true);
check({ windows: { settings: { ...window, kind: "screen", dim: true, interactive: true, autoResize: false } } }, true);
check({ windows: { settings: { ...window, kind: "window", position: [0.5, 0.5], alpha: 0.8 } } }, true);
for (const field of [{ position: [0.5, 0.5] }, { alpha: 0.5 }, { autoResize: true }, { interactive: false }])
    check({ windows: { settings: { ...window, kind: "screen", ...field } } }, false);
check({ windows: { settings: { ...window, dim: true } } }, false);
check({ windows: { settings: { ...window, rows: [{ ...row, wrap: true, color: "red" }] } } }, false);
check({ windows: { settings: { ...window, rows: [{ ...row, wrap: false, color: "red" }] } } }, true);
check({ windows: { settings: { ...window, rows: [{ type: "dial" }] } } }, false);
check({ hudLines: { fps: { text: "x", refresh: 0 } } }, false);
check({ keyBindings: { open: { key: "F8", does: { command: "x", toast: "y" } } } }, false);
check({ keyBindings: { highlight: { key: "F", description: "Highlight nearby", help: "Double-tap during gameplay to reveal nearby objects for 14 seconds.", does: { toast: "ping" } } } }, true);
check({ keyBindings: { highlight: { key: "F", description: { en: "Highlight nearby" }, help: { en: "Double-tap.", de: "Doppelt tippen." }, does: { toast: "ping" } } } }, true);
check({ keyBindings: { zoom: { key: "RightBracket", additionalKeys: { "keyboard.num": "NumpadAdd", controller: "Pad:RS+Up" }, does: { toast: "zoom" } } } }, true);
check({ keyBindings: { zoom: { key: "RightBracket", additionalKeys: { "keyboard.num": 42 }, does: { toast: "zoom" } } } }, false);
for (const slot of ["keyboard.num.", "controller.alt\tbutton", "keyboard."])
    check({ keyBindings: { zoom: { key: "RightBracket", additionalKeys: { [slot]: "None" }, does: { toast: "zoom" } } } }, false);
check({ keyBindings: { highlight: { key: "F", help: 42, does: { toast: "ping" } } } }, false);
check({ keyBindings: { highlight: { key: "F", help: {}, does: { toast: "ping" } } } }, false);
console.log("UI blocks schema checks passed");
