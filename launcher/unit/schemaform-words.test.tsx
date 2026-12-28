// A mod's own words in SchemaForm (kiln#505): descriptions in place of a setting's [Comment], section captions per level,
// names and options; the filter finds a setting by the words shown and by its key. Without them the form is as before.
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { SchemaSnapshot, SnapshotEntry } from "../src/api/shared";
import { SchemaForm, type SchemaFormProps } from "../src/ui/SchemaForm";

const entry = (path: string, extra: Partial<SnapshotEntry> = {}): SnapshotEntry => ({
  path, type: "int", comment: null, default: 1, requiresRestart: false, synced: false, ...extra,
});
const schema: SchemaSnapshot = {
  format: 1, source: "kiln", file: "pickup.json", valueFormat: "jsonc", id: "pickup", mod: "pickup",
  modVersion: null, kind: "client", written: null, kiln: null,
  sections: [{ path: "map", comment: null, synced: false }, { path: "map.compass", comment: "The needle and its marks.", synced: false }],
  entries: [
    entry("enabled", { type: "bool", default: true, comment: "Pick things up near you." }),
    entry("map.radius", { comment: "How far the map reaches." }),
    entry("map.compass.mode", { type: "enum", default: "Near", options: ["Near", "Far"], comment: null }),
  ],
};
const words: Partial<SchemaFormProps> = {
  labels: { enabled: "Aufheben", "map.compass.mode": "Modus" },
  descriptions: { enabled: "Hebt auf, was in deiner Nähe liegt." },
  optionLabels: { "map.compass.mode": { Near: "Nah" } },
  sectionLabels: { map: "Karte" },
  sectionDescriptions: { "map.compass": "Die Nadel und ihre Zeichen." },
};
const render = (props: Partial<SchemaFormProps> = {}) => renderToStaticMarkup(
  <SchemaForm schema={schema} values={{}} onChange={() => { throw new Error("render must not commit"); }} {...props} />,
);
const titles = (html: string) => [...html.matchAll(/class="k-sform-section-title">([^<]*)<\/span>/g)].map((m) => m[1]);
const labels = (html: string) => [...html.matchAll(/<label[^>]*>([^<]*)<\/label>/g)].map((m) => m[1]);

test("a description takes the comment's place, and each level of a section has its own caption", () => {
  const html = render(words);
  expect(html).toContain("Hebt auf, was in deiner Nähe liegt.");
  expect(html).not.toContain("Pick things up near you.");
  expect(html).toContain("How far the map reaches.");  // no description: its [Comment]
  expect(html).toContain("Die Nadel und ihre Zeichen.");  // a section's description takes its comment's place too
  expect(html).not.toContain("The needle and its marks.");
  expect(titles(html)).toEqual(["Karte", "Karte · Compass"]);  // a level without a caption: its key in words
  expect(labels(html)).toEqual(["Aufheben", "Radius", "Modus"]);
  expect(html).toContain(">Nah<");
  // the key in the file stays under each setting
  expect(html).toContain(">enabled<");
});

test("the filter finds a setting by the words shown and by its key", () => {
  expect(labels(render({ ...words, filter: "aufheben" }))).toEqual(["Aufheben"]);  // its name
  expect(labels(render({ ...words, filter: "nähe" }))).toEqual(["Aufheben"]);  // its description
  expect(labels(render({ ...words, filter: "compass.mode" }))).toEqual(["Modus"]);  // its key
  expect(labels(render({ ...words, filter: "reaches" }))).toEqual(["Radius"]);  // a comment that is shown
  expect(labels(render({ ...words, filter: "pick things" }))).toEqual([]);  // a comment the description replaced
});

test("without words the form is as it was", () => {
  const html = render();
  expect(html).toContain("Pick things up near you.");
  expect(html).toContain("The needle and its marks.");
  expect(titles(html)).toEqual(["Map", "Map · Compass"]);
  expect(labels(html)).toEqual(["Enabled", "Radius", "Mode"]);
  expect(labels(render({ filter: "pick things" }))).toEqual(["Enabled"]);
});
