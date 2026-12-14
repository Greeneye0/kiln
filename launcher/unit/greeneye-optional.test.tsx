// GreenEye support as an optional runtime part (kiln_manage::install::GREENEYE_PART): "Install without GreenEye support"
// when an antivirus blocks or removes kiln-greeneye.dll, and Greeneye mods while the part is off (a note, never a block).
import { expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import type { EngineStatus, GameInstall, InstallReceipt, LibraryEntry, ModKind, Profile, ProfileMod, RuntimeBundle } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import { EngineRow } from "../src/components/EngineStatus";
import { buildRows, countLine, type ModInputs } from "../src/shell/mods";
import { GREENEYE_DLL, GREENEYE_PART, partsWithout, resolveParts } from "../src/shell/parts";
import { RuntimeFailure, WithoutPart, withoutAction, withoutText } from "../src/shell/RuntimeFailure";
import { withoutPart } from "../src/shell/runtimeFiles";

const BOTH = ["server", "client"] as RuntimeBundle["sides"];
const bundle: RuntimeBundle = {
  version: "0.2.0-dev+20261210.abcdef1", kiln: "0.2.0-dev", file: "/fixture/b.zip", sha256: "x", created: null, sides: BOTH,
  components: ["core", "emf", "eml", "greeneye", "sfi", "sigdb-client"],
  parts: [
    { name: "core", sides: BOTH, default: true },
    { name: "sigdb-client", sides: ["client"], default: true, requires: ["core"] },
    { name: "emf", sides: BOTH, default: true, requires: ["core"] },
    { name: "eml", sides: BOTH, default: true, requires: ["core"] },
    { name: "sfi", sides: BOTH, default: true, requires: ["core", "eml"] },
    { name: "greeneye", sides: BOTH, default: true, requires: ["core"] },
    { name: "samples", sides: ["server"], default: false, requires: ["core"] },
  ],
};
const receipt = (components: string[], deselected: string[] = []): InstallReceipt => ({
  format: 1, installId: "g", installed: "2026-12-10T00:00:00Z", side: "client", files: [], replaced: [],
  runtime: { version: bundle.version, components, deselected },
});

test("Install without GreenEye support: the update's parts less greeneye, the player's other opt-outs kept", () => {
  expect(partsWithout(bundle, "client", null, GREENEYE_PART)).toEqual(["core", "emf", "eml", "sfi", "sigdb-client"]);
  // an install from before the split (the DLL came with core): what the update adds, less greeneye
  const old = receipt(["core", "emf", "eml", "sfi", "sigdb-client"]);
  expect(resolveParts(bundle, "client", old)).toContain(GREENEYE_PART);
  expect(partsWithout(bundle, "client", old, GREENEYE_PART)).toEqual(["core", "emf", "eml", "sfi", "sigdb-client"]);
  // emf turned off earlier stays off
  expect(partsWithout(bundle, "client", receipt(["core", "eml", "sfi", "sigdb-client"], ["emf"]), GREENEYE_PART)).toEqual(["core", "eml", "sfi", "sigdb-client"]);
  // a part that needs the one left out goes with it
  expect(partsWithout(bundle, "client", null, "eml")).toEqual(["core", "emf", "greeneye", "sigdb-client"]);
});

test("the backend's offer is read from detail.withoutPart; anything else is none", () => {
  expect(withoutPart({ detail: { blocked: { path: GREENEYE_DLL, osError: 5 }, withoutPart: "greeneye" } })).toBe("greeneye");
  expect(withoutPart({ detail: { files: [GREENEYE_DLL], withoutPart: "greeneye" } })).toBe("greeneye");
  for (const detail of [undefined, null, "greeneye", ["greeneye"], { blocked: { path: GREENEYE_DLL, osError: 5 } }, { withoutPart: "" }, { withoutPart: 1 }])
    expect(withoutPart({ detail })).toBeNull();
  expect(withoutPart(null)).toBeNull();
});

test("the words: plain and friendly for GreenEye support, the part's name for any other", () => {
  expect(withoutText(GREENEYE_PART)).toBe("Your antivirus blocked GreenEye support (kiln-greeneye.dll). Kiln works without it; you only need it for Greeneye mods.");
  expect(withoutText(GREENEYE_PART, true)).toContain("may have removed GreenEye support (kiln-greeneye.dll)");
  expect(withoutAction(GREENEYE_PART)).toBe("Install without GreenEye support");
  expect(withoutAction("emf")).toBe("Install without emf");
});

const game = { id: "ge-game", kind: "client", platform: "windows", path: "/fixture/game", exe: "enshrouded.exe" } as GameInstall;

function html(node: ReactNode, bundles: RuntimeBundle[] = [bundle]) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  qc.setQueryData(qk.runtimeList, bundles);
  qc.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: { installed: true, receipt: receipt(["core", "emf", "eml", "greeneye", "sfi", "sigdb-client"]), proxy: null, modified: [] } });
  try { return renderToStaticMarkup(<QueryClientProvider client={qc}>{node}</QueryClientProvider>); } finally { qc.clear(); }
}

test("a blocked kiln-greeneye.dll: the failure says so first and offers the install without it", () => {
  const error = { code: "permission", message: `installing D:\\G\\${GREENEYE_DLL}: Access is denied. (os error 5)`, detail: { blocked: { path: GREENEYE_DLL, osError: 5 }, withoutPart: "greeneye" } };
  const out = html(<RuntimeFailure error={error as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(out).toContain("Your antivirus blocked GreenEye support (kiln-greeneye.dll).");
  expect(out).toMatch(/data-testid="runtime-without"[^>]*>Install without GreenEye support<\/button>/);
  expect(out.indexOf("runtime-without-part")).toBeLessThan(out.indexOf("runtime-blocked\""));
  expect(out).toContain("kiln\\plugins\\kiln-greeneye.dll"); // the usual blocked-file lines stay
  // a file gone right after the write (no blocked detail): the same offer above the message
  const gone = html(<RuntimeFailure error={{ code: "hash_mismatch", message: "undone", detail: { files: [GREENEYE_DLL], withoutPart: "greeneye" } } as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(gone).toContain(">Install without GreenEye support</button>");
  // another blocked file: no offer
  const other = html(<RuntimeFailure error={{ code: "permission", message: "x", detail: { blocked: { path: "kiln/plugins/kiln-flame.dll", osError: 5 } } } as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(other).not.toContain("runtime-without");
});

test("the offer needs the game and a bundle with the part: else only the sentence", () => {
  expect(html(<WithoutPart part={GREENEYE_PART} version={bundle.version} />)).not.toContain("<button");
  const noPart = { ...bundle, parts: bundle.parts.filter((p) => p.name !== GREENEYE_PART) };
  const out = html(<WithoutPart part={GREENEYE_PART} game={game} version={bundle.version} missing />, [noPart]);
  expect(out).toContain("may have removed GreenEye support");
  expect(out).not.toContain("<button");
  expect(html(<WithoutPart part={GREENEYE_PART} game={game} version={null} />)).toContain(">Install without GreenEye support</button>");
});

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const lib = (kind: ModKind, id: string, name = id): LibraryEntry => ({
  kind, id, name, versions: [{ version: "1.0.0", hash: hash(id), folder: `library/${kind}/${id}/1.0.0`, imported: "2026-11-01T00:00:00Z", side: "client", clients: "none",
    size: 1, source: null, manifestId: null, manifest: null }],
});
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(id), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p", name: "P", created: "", updated: "", generation: 1, notes: "", mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({ library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x });

test("Greeneye mods while GreenEye support is off: a quiet note on the row and in the count, nothing else changes", () => {
  const library = [lib("greeneye", "zoom", "Zoom Out"), lib("flame", "fly", "Fly")];
  const p = profile({ greeneye: [pm("zoom")], flame: [pm("fly")] });
  const off = buildRows(inputs({ library, profile: p, greeneyeOff: true }));
  const zoom = off.find((r) => r.id === "zoom")!;
  expect(zoom.note).toMatchObject({ text: "GreenEye support is turned off in Runtime", tone: "idle" });
  // Runtime's tab is hidden by default: the note has a link there (shown beside it on Play's list)
  expect(zoom.note?.link).toEqual({ label: "Open Runtime", to: "/runtime" });
  expect(zoom.on).toBe(true);
  expect(off.find((r) => r.id === "fly")!.note).toBeNull();
  expect(countLine(off).text).toBe("2 mods on. Zoom Out will not run: GreenEye support is turned off in Runtime.");
  // on (or not known): no note
  for (const greeneyeOff of [false, undefined]) {
    const rows = buildRows(inputs({ library, profile: p, greeneyeOff }));
    expect(rows.find((r) => r.id === "zoom")!.note).toBeNull();
    expect(countLine(rows).text).toBe("2 mods on.");
  }
  // switched off in the profile: nothing to say
  expect(buildRows(inputs({ library, profile: profile({ greeneye: [pm("zoom", false)] }), greeneyeOff: true }))[0].note).toBeNull();
});

test("Logs > Engines: the Greeneye row's \"Turned off in Runtime\" has a link to Runtime, whose tab may be hidden", () => {
  const row: EngineStatus = { kind: "greeneye", plugin: "kiln-greeneye", file: "kiln/state/greeneye.json", state: null,
    prerequisite: { available: false, text: "GreenEye support is turned off in Runtime: Kiln does not run Greeneye mods without it" } };
  const html = renderToStaticMarkup(<MemoryRouter><EngineRow s={row} /></MemoryRouter>);
  expect(html).toContain("Turned off in Runtime");
  expect(html).toMatch(/<a [^>]*href="\/runtime"[^>]*>Open Runtime<\/a>/);
  // XHL-Core's missing host is not Runtime's to fix: no link
  const xhl = renderToStaticMarkup(<MemoryRouter><EngineRow s={{ kind: "xhl", plugin: "", file: "", state: null, prerequisite: { available: false, text: "Requires XHL-Core" } }} /></MemoryRouter>);
  expect(xhl).toContain("Requires XHL-Core");
  expect(xhl).not.toContain("href=");
});
