import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { GraphicsStepAside, GraphicsToolNote, SchemaSnapshot } from "../src/api/commands";
import { UPSCALER_PATHS, graphicsAsideText, graphicsLabels, graphicsSchema, isGraphicsPath } from "../src/components/GraphicsSettings";
import { overlayAsideFor, overlayFrameGen } from "../src/components/OverlayAnyway";
import snapshot from "../src/data/kiln-json.snapshot.json";
import { SchemaForm } from "../src/ui/SchemaForm";

const schema = snapshot as unknown as SchemaSnapshot;

test("the Graphics card edits ui.subsurface and the graphics.* entries of kiln.json, the kiln.json card the rest", () => {
  const g = graphicsSchema(schema);
  expect(g.sections).toEqual([]);
  expect(g.entries.map((e) => e.path)).toEqual([
    "ui.subsurface", "graphics.fpsCap", "graphics.dlssPreset", "graphics.dlssScale", "graphics.dlssRenderScale", "graphics.dlssQualityScale",
    "graphics.dlssBalancedScale", "graphics.dlssPerformanceScale", "graphics.dlssUltraPerformanceScale", "graphics.readout",
  ]);
  // (phase B) the upscaler's two entries have the card's own block, not the form
  expect(UPSCALER_PATHS).toEqual(["graphics.upscaler", "graphics.amdUpscaler"]);
  expect(UPSCALER_PATHS.every((p) => isGraphicsPath(p) && schema.entries.some((e) => e.path === p))).toBe(true);
  expect(schema.entries.filter((e) => !isGraphicsPath(e.path)).some((e) => e.path.startsWith("graphics"))).toBe(false);
  expect(isGraphicsPath("graphics")).toBe(false);
  expect(isGraphicsPath("graphicsX.a")).toBe(false);
});

test("the snapshot's graphics entries are the ones the game reads", () => {
  const by = Object.fromEntries(schema.entries.map((e) => [e.path, e]));
  expect(schema.sections?.some((s) => s.path === "graphics")).toBe(true);
  expect(by["graphics.fpsCap"]).toMatchObject({ type: "int", default: 0, min: 0, max: 500 });
  expect(by["graphics.dlssPreset"]).toMatchObject({ type: "enum", default: "default", options: ["default", "J", "K", "L", "M"] });
  expect(by["graphics.dlssScale"]).toMatchObject({ type: "enum", default: "game", options: ["game", "perMode", "custom"] });
  for (const [k, d] of [["dlssRenderScale", 0.67], ["dlssQualityScale", 0.667], ["dlssBalancedScale", 0.58], ["dlssPerformanceScale", 0.5],
    ["dlssUltraPerformanceScale", 0.333]] as const)
    expect(by[`graphics.${k}`]).toMatchObject({ type: "float", default: d, min: 0.33, max: 1 });
  expect(by["graphics.readout"]).toMatchObject({ type: "bool", default: false });
  expect(by["graphics.upscaler"]).toMatchObject({ type: "enum", default: "game", options: ["game", "amd", "xess"] });
  expect(by["graphics.amdUpscaler"]).toMatchObject({ type: "enum", default: "auto", options: ["auto", "fsr3", "fsr4"] });
  expect(by["graphics.upscaler"].comment).not.toMatch(/dlss|unlock/i);
  for (const e of schema.entries.filter((e) => isGraphicsPath(e.path))) {
    expect(e.requiresRestart).toBe(e.path === "ui.subsurface");
    expect(e.comment?.length ?? 0).toBeGreaterThan(10);
  }
});

test("light under the skin uses the same start-time preference as the game", () => {
  const form = graphicsSchema(schema);
  const e = form.entries.find((entry) => entry.path === "ui.subsurface")!;
  expect(e).toMatchObject({ type: "bool", default: true, requiresRestart: true, synced: false });
  expect(e.comment).toContain("Only for mods that use it. Changes at the next start.");
  const render = (ui: Record<string, boolean>) => renderToStaticMarkup(
    <SchemaForm schema={{ ...form, entries: [e] }} values={{ ui }} onChange={() => {}} labels={graphicsLabels()} />);
  expect(render({})).toContain(">Light under the skin</label>");
  expect(render({})).toContain('checked=""');
  expect(render({ subsurface: false })).not.toContain('checked=""');
});

test("a step-aside line names the tool's file and what steps aside", () => {
  expect(graphicsAsideText({ kind: "optiscaler", file: "dxgi.dll", frameCap: true })).toBe(
    "OptiScaler is installed (dxgi.dll): Kiln's frame cap and DLSS settings step aside; the readout still works.");
  expect(graphicsAsideText({ kind: "dlsstweaks", file: "dlsstweaks.ini", frameCap: false })).toBe(
    "DLSSTweaks is installed (dlsstweaks.ini): Kiln's DLSS settings step aside; the frame cap and the readout still work.");
  expect(graphicsAsideText({ kind: "streamline", file: "Streamline/sl.interposer.dll", frameCap: true })).toContain("Streamline/sl.interposer.dll");
  expect(graphicsAsideText({ kind: "vkfg", file: "EnshroudedVKFG.ini", frameCap: true })).toContain("frame generation");
  expect(graphicsAsideText({ kind: "nvngx", file: "_nvngx.dll", frameCap: false })).toContain("Another DLSS loader");
  // (dev.29.18) what the upscaler swap does next to each
  expect(graphicsAsideText({ kind: "optiscaler", file: "dxgi.dll", frameCap: true, upscaler: true })).toBe(
    "OptiScaler is installed (dxgi.dll): Kiln's frame cap, DLSS settings and upscaler choice step aside; the readout still works.");
  expect(graphicsAsideText({ kind: "upscaler", file: "libxess.dll", frameCap: false, upscaler: true })).toBe(
    "Another upscaler tool's files are next to the game (libxess.dll): Kiln's upscaler choice steps aside; the frame cap, DLSS settings and readout still work.");
  // a kind a later backend adds still reads as a sentence
  expect(graphicsAsideText({ kind: "future", file: "x.dll", frameCap: false })).toStartWith("Another graphics tool is in the game folder (x.dll)");
});

// (0.2.0-dev.31.25 review) the readout is drawn by Kiln's overlay: next to a tool the overlay steps aside for on its own
// (NVIDIA Streamline; OptiScaler with its own menu or frame generation) it does not "still work", it shows only while
// "Draw Kiln's overlay anyway" is on
test("a step-aside line says the readout goes with the overlay where the overlay steps aside too", () => {
  const sl: GraphicsStepAside = { kind: "streamline", file: "sl.interposer.dll", frameCap: true, upscaler: true };
  const opti: GraphicsStepAside = { kind: "optiscaler", file: "dxgi.dll", frameCap: true, upscaler: true };
  const menuOn: GraphicsToolNote = { engine: "optiscaler", file: "dxgi.dll", kilnOverlay: false, text: "steps aside" };
  const menuOff: GraphicsToolNote = { ...menuOn, kilnOverlay: true, text: "draws next to it" };
  expect(overlayAsideFor(sl, [])).toBe(true);
  expect(overlayAsideFor(opti, [menuOn])).toBe(true);
  expect(overlayAsideFor(opti, [menuOff])).toBe(false);
  expect(overlayAsideFor(opti, [])).toBe(false);
  expect(overlayAsideFor({ kind: "vkfg", file: "EnshroudedVKFG.ini", frameCap: true, upscaler: true }, [menuOn])).toBe(false);
  const overlay = "Kiln's frame cap, DLSS settings and upscaler choice step aside, and so does Kiln's overlay: its readout shows only while "
    + "\"Draw Kiln's overlay anyway\" is on.";
  expect(graphicsAsideText(sl, overlayAsideFor(sl, []))).toBe(`NVIDIA Streamline is in the game folder (sl.interposer.dll): ${overlay}`);
  expect(graphicsAsideText(opti, overlayAsideFor(opti, [menuOn]))).toBe(`OptiScaler is installed (dxgi.dll): ${overlay}`);
  expect(graphicsAsideText(opti, overlayAsideFor(opti, [menuOff]))).toBe(
    "OptiScaler is installed (dxgi.dll): Kiln's frame cap, DLSS settings and upscaler choice step aside; the readout still works.");
  // (0.2.0-dev.33.4, Nexus 301) its frame generation: the overlay cannot draw there, so the switch does not bring the readout
  const fg: GraphicsToolNote = { ...menuOn, frameGen: true };
  expect(graphicsAsideText(opti, overlayAsideFor(opti, [fg]), overlayFrameGen([fg]))).toBe("OptiScaler is installed (dxgi.dll): Kiln's frame cap, DLSS "
    + "settings and upscaler choice step aside, and so does Kiln's overlay: next to OptiScaler's frame generation it cannot draw, so its readout does not "
    + "show, with \"Draw Kiln's overlay anyway\" on or off.");
});

test("the Graphics card's fields have labels in words, not their key names", () => {
  const labels = graphicsLabels();
  const paths = graphicsSchema(schema).entries.map((e) => e.path);
  // one label per entry the card shows, and no label for an entry it does not
  expect(Object.keys(labels).sort()).toEqual([...paths].sort());
  expect(labels["graphics.fpsCap"]).toBe("Frame cap");
  expect(labels["graphics.dlssPreset"]).toBe("DLSS render preset");
  expect(labels["graphics.dlssScale"]).toBe("DLSS render size");
  expect(labels["graphics.dlssUltraPerformanceScale"]).toBe("DLSS render scale, Ultra Performance");
  for (const p of paths) expect(labels[p]).not.toMatch(/^(Fps|Dlss) /);
  // the form shows them (and names Reset by them); the key stays under each, as on every card
  const noop = () => {};
  const html = renderToStaticMarkup(<SchemaForm schema={graphicsSchema(schema)} values={{ graphics: { fpsCap: 60 } }} onChange={noop} onReset={noop}
    labels={labels} />);
  for (const p of paths) expect(html).toContain(`>${labels[p]}</label>`);
  expect(html).not.toContain("Fps Cap");
  expect(html).not.toContain("Dlss Preset");
  expect(html).toContain('aria-label="Reset Frame cap to its default"');
  expect(html).toContain(">graphics.fpsCap<");
});

test("a SchemaForm without labels still names its fields from their keys", () => {
  const noop = () => {};
  const one = { ...schema, sections: [], entries: schema.entries.filter((e) => e.path === "ui.chatHistory" || e.path === "graphics.fpsCap") };
  const html = renderToStaticMarkup(<SchemaForm schema={one} values={{}} onChange={noop} />);
  expect(html).toContain(">Chat History</label>");
  expect(html).toContain(">Fps Cap</label>");
  // a labels map that leaves an entry out: that one is named from its key
  const some = renderToStaticMarkup(<SchemaForm schema={one} values={{}} onChange={noop} labels={{ "graphics.fpsCap": "Frame cap" }} />);
  expect(some).toContain(">Frame cap</label>");
  expect(some).toContain(">Chat History</label>");
});
