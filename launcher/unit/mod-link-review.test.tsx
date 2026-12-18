import { afterEach, beforeEach, expect, test } from "bun:test";
import type { ReactElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { ModLinkFetched, ModLinkInfo } from "../src/api/commands";
import { resetLocalesForTests, setLanguage } from "../src/i18n";
import { ModLinkBody } from "../src/shell/ModLinkHost";

beforeEach(() => { resetLocalesForTests(); setLanguage("en"); });
afterEach(() => { resetLocalesForTests(); });

const info = (x: Partial<ModLinkInfo> = {}): ModLinkInfo => ({
  link: "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fmoth%2Fnight-owl%2Freleases%2Flatest%2Fdownload%2Fnight-owl.kiln",
  address: "https://github.com/moth/night-owl/releases/latest/download/night-owl.kiln",
  host: "github.com", siteKnown: true, sha256: null, sites: "any", allowed: true, ...x,
});
const fetched = (x: Partial<ModLinkFetched> = {}, mod: Partial<ModLinkFetched["mod"]> = {}): ModLinkFetched => ({
  id: "0123456789abcdef", link: info().link, address: info().address,
  linkHost: "github.com", fileHost: "release-assets.githubusercontent.com",
  hops: ["github.com", "github.com", "release-assets.githubusercontent.com"],
  linkSiteKnown: true, fileSiteKnown: true, size: 2048, sha256: "ab".repeat(32), pinned: false,
  mod: {
    id: "night-owl", name: "Night Owl", version: "1.2.0", authors: ["Moth"], description: "Lanterns glow at night.",
    code: true, side: "client", apiVersion: "0.2.66", requires: ["lantern-core"], url: null, ...mod,
  },
  ...x,
});
const html = (el: ReactElement) => renderToStaticMarkup(el);
const noop = () => {};

test("the first look names the site and says nothing is downloaded yet", () => {
  const out = html(<ModLinkBody info={info()} trust={false} onTrust={noop} />);
  expect(out).toContain('data-testid="mod-link-first-look"');
  expect(out).toContain("A link asks Kiln to install a mod from github.com.");
  expect(out).toContain("https://github.com/moth/night-owl/releases/latest/download/night-owl.kiln");
  expect(out).toContain("The link names none");
  expect(out).toContain("Nothing is downloaded until you choose Download and check");
  expect(out).not.toContain("Kiln doesn&#x27;t know");
  expect(out).not.toContain("mod-link-trust");
});

test("an unknown site warns, a pinned checksum shows, and a refused site says how to allow it", () => {
  const unknown = html(<ModLinkBody info={info({ host: "mods.example.org", siteKnown: false, sha256: "cd".repeat(32) })} trust={false} onTrust={noop} />);
  expect(unknown).toContain("Kiln doesn&#x27;t know mods.example.org");
  expect(unknown).toContain("the file must match it");
  const refused = html(<ModLinkBody info={info({ host: "mods.example.org", siteKnown: false, sites: "listed", allowed: false })} trust={false} onTrust={noop} />);
  expect(refused).toContain("mods.example.org is not on it");
  expect(refused).toContain("mod-links.json");
  // one banner, not both
  expect(refused).not.toContain("Kiln doesn&#x27;t know");
});

test("the review shows the package, both sites, the warning and an unticked trust box", () => {
  const out = html(<ModLinkBody info={info()} fetched={fetched()} trust={false} onTrust={noop} />);
  expect(out).toContain('data-testid="mod-link-review"');
  expect(out).toContain("Night Owl");
  expect(out).toContain("night-owl");
  expect(out).toContain("By Moth, as the mod itself says.");
  expect(out).toContain("github.com, file sent by release-assets.githubusercontent.com");
  expect(out).toContain("Code that runs in the game");
  expect(out).toContain("lantern-core");
  expect(out).toContain("abababababababab…");
  expect(out).not.toContain("Matches the one in the link");
  expect(out).toContain('data-testid="mod-link-warning"');
  expect(out).toContain("This mod runs code on your PC");
  expect(out).toContain("install it only if you trust its author and github.com");
  expect(out).toContain('data-testid="mod-link-trust"');
  expect(out).not.toMatch(/data-testid="mod-link-trust"[^>]*checked/);
  expect(out).toContain("I trust this mod and github.com.");
  expect(out).toContain("Tick the box above to install.");
});

test("a ticked box drops the hint; data-only, pinned and unknown-site reviews say so", () => {
  const out = html(<ModLinkBody fetched={fetched(
    { linkHost: "mods.example.org", fileHost: "mods.example.org", linkSiteKnown: false, fileSiteKnown: false, pinned: true },
    { code: false, requires: [], authors: [] },
  )} trust onTrust={noop} />);
  expect(out).toContain("Data only, no code");
  expect(out).toContain("Matches the one in the link");
  expect(out).not.toContain("This mod runs code on your PC");
  expect(out).toContain("install it only if you trust its author and mods.example.org");
  // the same host once, not twice
  expect(out.split("Kiln doesn&#x27;t know mods.example.org").length).toBe(2);
  expect(out).not.toContain("file sent by");
  expect(out).not.toContain("Tick the box above to install.");
  expect(out).not.toContain("as the mod itself says");
});
