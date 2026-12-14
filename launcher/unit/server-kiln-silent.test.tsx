// (0.2.0-dev.32.17, lane win-deploy) A player's Windows server ran without the Kiln in its folder after two launcher
// deploys, and the Servers list's ··· menu offered nothing: "Update Kiln" was greyed out because the server was on the
// newest Kiln. The server page now warns (ServerStatus.kilnSilent) with Repair, and the list offers Reinstall when no
// update is there. kiln_manage::server::run::kiln_silent_of decides; this is what the launcher shows.
//   bun test unit/server-kiln-silent.test.tsx
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { KilnSilent, RuntimeBundle, ServerStatus } from "../src/api/commands";
import { KilnSilentView, kilnSilentWhyKey, repairVersion } from "../src/pages/servers/KilnSilentNotice";
import { kilnReinstallFor } from "../src/pages/servers/kilnUpdate";
import { kilnItem, type ServerRow } from "../src/pages/servers/serverListCells";
import en from "../src/i18n/en.json";

const text = (html: string) => html.replace(/<[^>]+>/g, " ").replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/\s+/g, " ");
const bundle = (version: string, sides: ("server" | "client")[] = ["server", "client"]): RuntimeBundle =>
  ({ version, kiln: version.split("+")[0], file: `runtime/${version}.zip`, sha256: "0".repeat(64), created: null, sides, components: [], parts: [] });
const silent = (p: Partial<KilnSilent> = {}): KilnSilent => ({
  pid: 4242, installed: "0.2.0-dev.32.16+20261204.1b89acb", started: "2026-12-04T03:20:22Z", proxyLog: "2026-12-04T02:51:38Z",
  serverPrefersSystem32: null, launcherPrefersSystem32: null, ...p,
});
const view = (s: KilnSilent, version: string | null = "0.2.0-dev.32.16+20261204.1b89acb", busy = false) =>
  renderToStaticMarkup(<KilnSilentView silent={s} version={version} busy={busy} onRepair={() => {}} />);
const buttons = (html: string) => [...html.matchAll(/<button([^>]*)>([^<]*)<\/button>/g)].map((m) => ({ label: m[2], disabled: /disabled/.test(m[1]) }));

test("the warning says Kiln did not load, with Repair", () => {
  const html = view(silent());
  expect(html).toContain('role="alert"');
  const words = text(html);
  expect(words).toContain(en.servers.silent.title);
  expect(words).toContain("Kiln 0.2.0-dev.32.16 is installed, but this run of the server started without it");
  expect(words).toContain("Repair stops the server, installs Kiln 0.2.0-dev.32.16 again, checks every file and starts the server again.");
  expect(buttons(html)).toEqual([{ label: "Repair", disabled: false }]);
  expect(html).not.toContain("data-kiln-silent-why");
});

test("when Windows says why, the warning says it: the server's rule first, else the launcher's", () => {
  expect(kilnSilentWhyKey(silent())).toBeNull();
  expect(kilnSilentWhyKey(silent({ serverPrefersSystem32: true, launcherPrefersSystem32: true }))).toBe("servers.silent.system32");
  expect(kilnSilentWhyKey(silent({ serverPrefersSystem32: false, launcherPrefersSystem32: true }))).toBe("servers.silent.launcherSystem32");
  const words = text(view(silent({ serverPrefersSystem32: true })));
  expect(words).toContain('"prefer system images"');
  expect(words).toContain("open it again from the Start menu");
});

test("Repair waits while an action of the server runs, and without a runtime for servers", () => {
  expect(buttons(view(silent(), "0.2.0-dev.32.16", true))).toEqual([{ label: "Repair", disabled: true }]);
  const none = view(silent(), null);
  expect(buttons(none)).toEqual([{ label: "Repair", disabled: true }]);
  expect(text(none)).toContain(en.servers.silent.noBundle);
});

test("(0.2.0-dev.33.1) without a runtime for servers: the way to the Runtime page (its tab may be hidden)", () => {
  const none = renderToStaticMarkup(<KilnSilentView silent={silent()} version={null} busy={false} onRepair={() => {}} onRuntime={() => {}} />);
  expect(text(none)).toContain(en.servers.goRuntime);
  expect(text(view(silent(), null))).not.toContain(en.servers.goRuntime);
  const some = renderToStaticMarkup(<KilnSilentView silent={silent()} version="0.2.0-dev.32.16" busy={false} onRepair={() => {}} onRuntime={() => {}} />);
  expect(text(some)).not.toContain(en.servers.goRuntime);
});

test("Repair installs the installed Kiln's own bundle when the launcher has it, else the newest for servers", () => {
  const list = [bundle("0.2.0-dev.32.17"), bundle("0.2.0-dev.32.16+20261204.1b89acb"), bundle("0.2.0-dev.32.18", ["client"])];
  expect(repairVersion("0.2.0-dev.32.16+20261204.1b89acb", list)).toBe("0.2.0-dev.32.16+20261204.1b89acb");
  expect(repairVersion("0.2.0-dev.32.12", list)).toBe("0.2.0-dev.32.17");
  expect(repairVersion("unknown", list)).toBe("0.2.0-dev.32.17");
  expect(repairVersion("0.2.0-dev.32.16", [])).toBeNull();
});

test("the list's Reinstall: the installed version when no update waits and the launcher has its bundle", () => {
  const list = [bundle("0.2.0-dev.32.16"), bundle("0.2.0-dev.32.15")];
  expect(kilnReinstallFor("0.2.0-dev.32.16", list)).toBe("0.2.0-dev.32.16");
  expect(kilnReinstallFor("0.2.0-dev.32.15", list)).toBeNull(); // an update waits: Update, not Reinstall
  expect(kilnReinstallFor("0.2.0-dev.32.17", list)).toBeNull(); // newer than every bundle here: no bundle to put back
  expect(kilnReinstallFor("unknown", list)).toBeNull();
  expect(kilnReinstallFor(null, list)).toBeNull();
  expect(kilnReinstallFor("0.2.0-dev.32.16", list, true)).toBeNull();
  expect(kilnReinstallFor("0.2.0-dev.32.16", [bundle("0.2.0-dev.32.16", ["client"])])).toBeNull();
});

const row = (p: Partial<ServerRow>, st: Partial<ServerStatus> = {}): ServerRow => ({
  srv: { id: "steam", name: "Elympios", kind: "local", dir: "C:/srv", port: 1, queryPort: 2, wine: null, policy: "any", source: "steam", remote: null, runner: "steam" },
  st: { id: "steam", state: "running", pid: 4242, uptimeS: 60, players: 0, kiln: null, boot: null, endpoint: null, ...st },
  flow: undefined, remote: false, update: null, kiln: null, maxPlayers: null, rates: [], ...p,
});

test("a server on the newest Kiln gets Reinstall in the ··· menu instead of a greyed-out Update Kiln", () => {
  // the player's server: 32.16 installed, 32.16 the newest. Before: "Update Kiln", greyed out, nothing to repair with
  expect(kilnItem(row({ kiln: "0.2.0-dev.32.16", reinstall: "0.2.0-dev.32.16" }), "0.2.0-dev.32.16"))
    .toEqual({ kind: "reinstall", version: "0.2.0-dev.32.16", enabled: true });
  expect(en.servers.list.reinstallKiln).toBe("Reinstall Kiln");
  // an update waits: Update as before; no Kiln: Install the newest
  expect(kilnItem(row({ kiln: "0.2.0-dev.32.15", update: "0.2.0-dev.32.16" }), "0.2.0-dev.32.16"))
    .toEqual({ kind: "update", version: "0.2.0-dev.32.16", enabled: true });
  expect(kilnItem(row({ kiln: null }), "0.2.0-dev.32.16")).toEqual({ kind: "install", version: "0.2.0-dev.32.16", enabled: true });
  // nothing to put back (its bundle is gone): greyed out
  expect(kilnItem(row({ kiln: "0.2.0-dev.32.16", reinstall: null }), "0.2.0-dev.32.16").enabled).toBe(false);
  // while the server starts or stops, or another action of it runs, nothing is installed under it; remote: never
  const r = { kiln: "0.2.0-dev.32.16", reinstall: "0.2.0-dev.32.16" };
  expect(kilnItem(row(r, { state: "starting" }), "0.2.0-dev.32.16").enabled).toBe(false);
  expect(kilnItem(row({ ...r, remote: true }), "0.2.0-dev.32.16").enabled).toBe(false);
  expect(kilnItem(row({ ...r, st: undefined }), "0.2.0-dev.32.16").enabled).toBe(false);
});
