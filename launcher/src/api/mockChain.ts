// Mock answers for chain_view / chain_set_late (browser mock mode; src/api/mock.ts registers them). The game has three
// [chain] entries (EMF's displaced proxy, XHL-Core, and shroudlink's client addon in the installer's second chain slot,
// still late from an older Kiln that allowed it); a profile's enabled dllmain natives are its [profile] entries.
// The "last session" saw XHL-Core hook ChatLogAdd before Kiln, ReShade hook over a ShroudForge target, and
// ShroudForge refuse SpawnNpc because FPS Unlock patched it first. Rules: the shipped "xhl-after-sf" (fires when the
// profile runs ShroudForge mods) and a warn on the chat overlap.
import type { AcknowledgedClash, ChainOverlap, ChainView, ChainViewEntry, ClashMod, CompatRuleResult, ForeignClashes, KilnError, LibraryEntry, ModAge, ModAgeView, Profile } from "./commands";

type Handler = (args: Record<string, unknown>) => unknown;
interface Deps {
  profiles: Map<string, Profile>;
  library: LibraryEntry[];
  reject: (code: KilnError["code"], message: string) => never;
}

const LIB = "Z:\\home\\player\\.local\\share\\kiln\\library\\native";
/** [chain] entries the player loads late (game-wide in chain.ini). */
const playerLate = new Set<string>(["chain\\shroudlink-dinput8-2.dll"]);
/** gated: shroudlink's client addon (compat::is_gated_addon), never switched late. */
const CHAIN: { path: string; engine: string | null; gated?: boolean }[] = [
  { path: "chain\\emf-dinput8.dll", engine: "emf" },
  { path: "chain\\xhl-core.dll", engine: null },
  { path: "chain\\shroudlink-dinput8-2.dll", engine: null, gated: true },
];
const file = (p: string) => p.split(/[\\/]/).pop() ?? p;
const eq = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

function profileEntries(p: Profile, library: LibraryEntry[]) {
  return p.mods.native.filter((m) => m.enabled).flatMap((m) => {
    const man = library.find((l) => l.kind === "native" && l.id === m.id)?.versions.find((v) => v.version === m.version)?.manifest as { phase?: string } | null;
    return man?.phase === "dllmain" ? [{ id: m.id, path: `${LIB}\\${m.id}\\${m.version}+${m.hash.slice(5, 13)}\\${m.id.replace(/-/g, "")}.dll` }] : [];
  });
}

function view(p: Profile, library: LibraryEntry[]): ChainView {
  const sf = (p.mods.shroudforge ?? []).some((m) => m.enabled);
  const rules: CompatRuleResult[] = [
    { id: "xhl-after-sf", source: "kiln", action: "late", fired: sf, applied: sf, targets: sf ? ["chain\\xhl-core.dll"] : [],
      message: "XHL-Core hooks functions ShroudForge needs. It loads after ShroudForge." },
    { id: "chat-overlap", source: "kiln", action: "warn", fired: true, applied: true, targets: [],
      message: "Two mods hook the chat log. If chat lines go missing, switch one of them off." },
    { id: "greeneye-zoom", source: "user", action: "disable", fired: false, applied: false, targets: [],
      message: "Zoom Out and FOV Tweak fight over the camera." },
  ];
  const ruleLate = (path: string) => rules.find((r) => r.applied && r.action === "late" && r.targets.some((t) => eq(t, path)));
  const late = p.late ?? [];
  const entries: ChainViewEntry[] = [
    ...CHAIN.map((c): ChainViewEntry => {
      const by = ruleLate(c.path) ? `rule:${ruleLate(c.path)!.id}` : playerLate.has(c.path.toLowerCase()) ? "player" : null;
      return { path: c.path, file: file(c.path), section: "chain", engine: c.engine, modId: null, late: !!by, lateBy: by, offBy: null, loader: c.engine === "emf", gated: !!c.gated };
    }),
    ...profileEntries(p, library).map((e): ChainViewEntry => {
      const by = late.includes(e.id) ? "profile" : null;
      return { path: e.path, file: file(e.path), section: "profile", engine: null, modId: e.id, late: !!by, lateBy: by, offBy: null, loader: false, gated: false };
    }),
  ];
  const at = (module: string) => entries.find((e) => eq(e.file, module)) ?? null;
  const lib = (id: string | null | undefined) => {
    const l = id ? library.find((x) => x.kind === "native" && x.id === id) : undefined;
    return l ? { kind: l.kind, id: l.id, name: l.name } : null;
  };
  const overlap = (symbol: string, rva: string, kind: ChainOverlap["kind"], module: string, owners: string[]): ChainOverlap => {
    const e = at(module);
    const late = !!e?.late;
    let fix: ChainOverlap["fix"] = "none";
    let hint: string;
    if (kind === "foreign-over") hint = `${module} hooked over ${owners.join(", ")} after the start. Switch one of them off, or ask its author.`;
    else if (!e) hint = `${module} is not in Kiln's chain (another loader loaded it). Add it to Kiln's chain to load it late, or use a compat rule.`;
    else if (late) hint = `${module} loads late already. Switch it or the other mod off, or add a compat rule.`;
    else { fix = "late"; hint = `Load ${e.file} after Kiln and ShroudForge, so ${owners.join(", ")} hook first and ${module} chains after them.`; }
    return { symbol, rva, kind, foreign: { module, offset: "0x2a0" }, owners, entry: e?.path ?? null, section: e?.section ?? null, library: lib(e?.modId), late, fix, hint };
  };
  const overlaps = [
    overlap("ChatLogAdd", "0x1a2b30", "foreign-before", "xhl-core.dll", ["kiln.chat", "kiln-emf"]),
    overlap("RenderFrame", "0x400000", "foreign-over", "reshade64.dll", ["kiln.ui"]),
    ...(entries.some((e) => e.modId === "fps-unlock") ? [overlap("SpawnNpc", "0x30aa00", "refused", "fpsunlock.dll", ["shroudforge"])] : []),
  ];
  return {
    entries, rules, ruleErrors: [], overlaps, active: p.id === "ember-run", current: p.id === "ember-run", error: null,
    session: { generated: "2026-11-09T11:42:00Z", phase: "world", kiln: "0.2.0-dev.21", worldChecked: true },
  };
}

/** `?clash`: the last start saw Better Chests (ShroudForge) and Zoom Out (Greeneye) patch one game function, and Better
 *  Chests patch bytes Zoom Out looks for (foreign_clashes; the Mods page's warning). `?clash=engine` (kiln#343): instead,
 *  two Greeneye mods from the player's own greeneye/ folders, Air Time (a hot-reload shadow copy) and Town Portals,
 *  patched one function without a byte in common, and both mod.json files say `"kilnSharedFunctions": "engine"`: no
 *  warning, the pair is left to Greeneye. `?clash=both`: both at once. `?clash=legacy` (kiln#346): the engine pair, with
 *  the pair a launcher before 0.2.0-dev.33.15 marked OK by its shadow copies' paths and an unrelated version-pinned
 *  pair marked OK. Without it: none. */
const CLASH_PARAM = typeof location !== "undefined" ? new URLSearchParams(location.search).get("clash") : null;
const CLASH_SEED = CLASH_PARAM !== null && CLASH_PARAM !== "engine" && CLASH_PARAM !== "legacy";
const ENGINE_CLASH_SEED = CLASH_PARAM === "engine" || CLASH_PARAM === "both" || CLASH_PARAM === "legacy";

function normalizeMockPair(
  aId: string,
  aVersion: string,
  bId: string,
  bVersion: string,
  reject: Deps["reject"],
): AcknowledgedClash {
  const check = (id: string, ver: string) => {
    const cleanId = id.trim();
    if (!cleanId || cleanId.length > 512 || cleanId.includes("|") || /[\x00-\x1f\x7f]/.test(cleanId)) {
      reject("invalid_argument", "invalid mod identifier");
    }
    const cleanVer = ver.trim();
    if (cleanVer.length > 260 || /[\x00-\x1f\x7f]/.test(cleanVer)) {
      reject("invalid_argument", "invalid mod version");
    }
    return [cleanId.toLowerCase(), cleanVer] as const;
  };
  const a = check(aId, aVersion);
  const b = check(bId, bVersion);
  if (a[0] === b[0]) reject("invalid_argument", "a clash pair must name two distinct mods");
  const [lo, hi] = a[0] < b[0] || (a[0] === b[0] && a[1] <= b[1]) ? [a, b] : [b, a];
  return { key: `${lo[0]}|${hi[0]}`, aId: lo[0], aVersion: lo[1], bId: hi[0], bVersion: hi[1] };
}

function normalizePairKey(key: string): string {
  const parts = key.trim().toLowerCase().split("|");
  if (parts.length === 2) {
    const [a, b] = [parts[0].trim(), parts[1].trim()];
    return a <= b ? `${a}|${b}` : `${b}|${a}`;
  }
  return key.trim().toLowerCase();
}

function clashes(p: Profile, library: LibraryEntry[], ackedByProfile: Map<string, AcknowledgedClash[]>): ForeignClashes {
  const acknowledged = [...(ackedByProfile.get(p.id) ?? [])];
  const none: ForeignClashes = { session: "2026-11-09T11:42:00Z", clashes: [], curated: [], off: [], acknowledged };
  const mod = (kind: "shroudforge" | "greeneye", id: string) => {
    const m = (p.mods[kind] ?? []).find((x) => x.id === id);
    return m ? { kind, id, name: library.find((l) => l.kind === kind && l.id === id)?.name ?? id, modules: [`${id}.dll`], on: m.enabled, version: m.version } : null;
  };
  const own = (id: string, name: string, modules: string[]): ClashMod => ({ kind: "greeneye", id, name, modules, on: null, version: "1.4.0", engineManaged: true });
  const engineManaged: ForeignClashes["engineManaged"] = ENGINE_CLASH_SEED ? [{
    key: "greeneye:air-time|greeneye:town-portals",
    a: own("air-time", "Air Time", ["air-time.dll", "air-time.49220.1.dll"]),
    b: own("town-portals", "Town Portals", ["town-portals.dll"]),
    how: "function",
    places: [{ how: "function", rva: "0x2dbe24", symbol: "ui/PortalList" }],
  }] : [];
  const seeded = engineManaged.length ? { ...none, engineManaged } : none;
  const a = mod("shroudforge", "better-chests"), b = mod("greeneye", "zoom-out");
  if (!CLASH_SEED || !a || !b || !a.on || !b.on) return seeded;
  return { ...seeded, clashes: [{ key: "greeneye:zoom-out|shroudforge:better-chests", a, b, how: "needs", places: [
    { how: "needs", rva: "0xc70570", symbol: "ui/PlayStateUi", scan: "PlayUi", feature: "its zoom keys" },
    { how: "function", rva: "0x2dbe24", symbol: null },
  ] }] };
}

/** `?modage`: FPS Unlock explicitly lists only older game builds. Portable mods' dates produce no warnings. */
const AGE_SEED = typeof location !== "undefined" && new URLSearchParams(location.search).has("modage");

function modAge(library: LibraryEntry[]): ModAgeView {
  const game = { linked: "2026-12-02T16:15:09Z", build: "27093864" };
  if (!AGE_SEED) return { game, mods: [] };
  const mods: ModAge[] = (library.find((l) => l.kind === "native" && l.id === "fps-unlock")?.versions ?? [])
    .map((v) => ({ kind: "native", id: "fps-unlock", version: v.version, hash: v.hash, signal: "builds", soft: false }));
  return { game, mods };
}

export function chainMockHandlers({ profiles, library, reject }: Deps): Record<string, Handler> {
  const ackedByProfile = new Map<string, AcknowledgedClash[]>();
  if (CLASH_PARAM === "legacy") {
    const hot = (id: string) => `dll:greeneye/${id}/.hot/${id}.46808.1.dll`;
    for (const pid of profiles.keys()) ackedByProfile.set(pid, [
      normalizeMockPair(hot("air-time"), "", hot("town-portals"), "", reject),
      normalizeMockPair("greeneye:other", "1.2", "greeneye:another", "2.0", reject),
    ]);
  }
  const get = (id: unknown) => profiles.get(String(id ?? "")) ?? reject("not_found", "No such profile.");
  return {
    chain_view: (a) => view(get(a.profileId), library),
    foreign_clashes: (a) => clashes(get(a.profileId), library, ackedByProfile),
    foreign_clash_ack: (a) => {
      const p = get(a.profileId);
      const entry = normalizeMockPair(String(a.aId ?? ""), String(a.aVersion ?? ""), String(a.bId ?? ""), String(a.bVersion ?? ""), reject);
      const list = (ackedByProfile.get(p.id) ?? []).filter((x) => x.key !== entry.key);
      list.push(entry);
      ackedByProfile.set(p.id, list);
      return [...list];
    },
    foreign_clash_unack: (a) => {
      const p = get(a.profileId);
      const target = normalizePairKey(String(a.key ?? ""));
      const list = (ackedByProfile.get(p.id) ?? []).filter((x) => x.key !== target);
      if (list.length) ackedByProfile.set(p.id, list); else ackedByProfile.delete(p.id);
      return [...list];
    },
    foreign_clash_ack_clear: (a) => {
      const p = get(a.profileId);
      ackedByProfile.delete(p.id);
      return null;
    },
    mod_age: () => modAge(library),
    chain_set_late: (a) => {
      const p = get(a.profileId);
      const path = String(a.path ?? "");
      const e = view(p, library).entries.find((x) => eq(x.path, path)) ?? reject("not_found", `${path} is not in this profile's chain`);
      const on = !!a.late;
      if (on && e.loader) reject("invalid_argument", `${e.file} is EMF's loader: it starts EMF itself, so it always loads first.`);
      if (on && e.gated) reject("invalid_argument", `${e.file} is shroudlink's client addon: it must find the game's functions before Kiln hooks them, and Kiln waits for it at the start. Loaded late, it switches its MODS tab off ("native UI disabled").`);
      if (e.section === "chain") {
        if (on) playerLate.add(e.path.toLowerCase());
        else playerLate.delete(e.path.toLowerCase());
      } else if (e.modId) {
        const late = new Set(p.late ?? []);
        if (on) late.add(e.modId);
        else late.delete(e.modId);
        profiles.set(p.id, { ...p, late: [...late], generation: p.generation + 1, updated: new Date().toISOString() });
      }
      return view(get(a.profileId), library);
    },
  };
}
