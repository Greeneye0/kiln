import type { ModKind } from "../../api/commands";
import { isSafeHttpsUrl } from "../../api/statusFeed";
import { pageOf, type ModUpdateStatus, type UpdateProviderName } from "../../api/updates";
import { t } from "../../i18n";
import { activeVersionForRow, integrationCopy, type ModRow } from "../../shell/mods";

export { activeVersionForRow };

const ENSHROUDED_NEXUS_GAME_ID = 5811;
const GITHUB_REPO_RE = /^[A-Za-z0-9_.-]{1,100}\/[A-Za-z0-9_.-]{1,100}$/;
const POSITIVE_INT_STR_RE = /^[1-9]\d{0,8}$/;
const CONTROL_CHARS_RE = /[\u0000-\u001f\u007f]/;
const MAX_CHANGELOG_ENTRIES = 10;

export interface ModChangelogEntry {
  version: string;
  date: string | null;
  notes: string[];
}

export interface ModReleaseLink {
  url: string;
  provider: UpdateProviderName;
}

export interface ModDetailsInfo {
  key: string;
  id: string;
  title: string;
  kind: ModKind | null;
  version: string | null;
  authors: string[];
  description: string | null;
  homepage: string | null;
  releases: ModReleaseLink | null;
  license: string | null;
  side: string | null;
  clients: string | null;
  folder: string | null;
  found: boolean;
  foundReason: string | null;
  declarations: LibraryDeclaration[];
  changelog: ModChangelogEntry[];
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function cleanString(value: unknown): string | null {
  if (typeof value !== "string") return null;
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : null;
}

/**
 * Validates an external link strictly against https:// rules matching backend `app_open_url`
 * (`Only https links open.`) and `isSafeHttpsUrl`. Blocks http://, javascript:, file:, data:,
 * vbscript:, userinfo credentials, loopback/localhost, control characters, and bidi overrides.
 */
export function safeExternalUrl(raw: unknown): string | null {
  if (typeof raw !== "string" || CONTROL_CHARS_RE.test(raw)) return null;
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const normalized = /^https:\/\//i.test(trimmed)
    ? "https://" + trimmed.slice("https://".length)
    : trimmed;
  return isSafeHttpsUrl(normalized) ? normalized : null;
}

export function hostOfUrl(url: string): string {
  try {
    return new URL(url).hostname.replace(/^www\./i, "");
  } catch {
    return url;
  }
}

export function validGithubRepository(raw: unknown): string | null {
  if (typeof raw !== "string" || CONTROL_CHARS_RE.test(raw)) return null;
  const trimmed = raw.trim();
  if (!GITHUB_REPO_RE.test(trimmed)) return null;
  const [owner, repo] = trimmed.split("/");
  if (!owner || !repo || owner === "." || owner === ".." || repo === "." || repo === "..") {
    return null;
  }
  return trimmed;
}

function parsePositiveModId(raw: unknown): number | null {
  if (typeof raw === "number") {
    return Number.isSafeInteger(raw) && raw >= 1 && raw <= 999_999_999 ? raw : null;
  }
  if (typeof raw === "string") {
    if (CONTROL_CHARS_RE.test(raw)) return null;
    const trimmed = raw.trim();
    if (!POSITIVE_INT_STR_RE.test(trimmed)) return null;
    const parsed = Number(trimmed);
    return Number.isSafeInteger(parsed) && parsed >= 1 ? parsed : null;
  }
  return null;
}

function isEnshroudedNexusGameId(raw: unknown): boolean {
  if (raw === undefined || raw === null) return true;
  if (typeof raw === "number") return raw === ENSHROUDED_NEXUS_GAME_ID;
  if (typeof raw === "string") {
    return !CONTROL_CHARS_RE.test(raw) && raw.trim() === String(ENSHROUDED_NEXUS_GAME_ID);
  }
  return false;
}

export function deriveGithubReleasesUrl(repository: unknown): string | null {
  const repo = validGithubRepository(repository);
  return repo ? safeExternalUrl(`https://github.com/${repo}/releases`) : null;
}

export function deriveNexusReleasesUrl(
  modIdRaw: unknown,
  gameIdRaw: unknown,
  nexusEnabled: boolean,
): string | null {
  if (!nexusEnabled || !isEnshroudedNexusGameId(gameIdRaw)) return null;
  const modId = parsePositiveModId(modIdRaw);
  return modId ? safeExternalUrl(`https://www.nexusmods.com/enshrouded/mods/${modId}?tab=files`) : null;
}

function manifestUpdatesLink(
  manifest: Record<string, unknown> | null,
  nexusEnabled: boolean,
): ModReleaseLink | null {
  const updates = asRecord(manifest?.updates);
  if (!updates) return null;
  const provider = cleanString(updates.provider)?.toLowerCase();
  if (provider === "github") {
    const url = deriveGithubReleasesUrl(updates.repository);
    return url ? { url, provider: "github" } : null;
  }
  if (provider === "nexus") {
    const url = deriveNexusReleasesUrl(updates.modId, updates.gameId, nexusEnabled);
    return url ? { url, provider: "nexus" } : null;
  }
  return null;
}

function isValidProviderPageUrl(url: string, provider: UpdateProviderName): boolean {
  if (/\/\.{1,2}(?:[/?#]|$)/.test(url)) return false;
  try {
    const parsed = new URL(url);
    const host = parsed.hostname.toLowerCase();
    if (provider === "github") {
      if (host !== "github.com") return false;
      const parts = parsed.pathname.split("/").filter(Boolean);
      return parts.length >= 2 && validGithubRepository(`${parts[0]}/${parts[1]}`) !== null;
    }
    if (provider === "nexus") {
      if (host !== "nexusmods.com" && host !== "www.nexusmods.com") return false;
      return /^\/enshrouded\/mods\/[1-9]\d{0,8}(?:\/|$)/i.test(parsed.pathname);
    }
    return false;
  } catch {
    return false;
  }
}

function statusUpdatesLink(
  status: ModUpdateStatus | undefined,
  nexusEnabled: boolean,
): ModReleaseLink | null {
  const src = status?.source;
  if (!src) return null;
  if (src.provider === "nexus" && !nexusEnabled) return null;

  const pageUrl = status ? safeExternalUrl(pageOf(status)) : null;
  if (src.provider === "github") {
    const validPage = pageUrl && isValidProviderPageUrl(pageUrl, "github") ? pageUrl : null;
    const repo = src.spec?.provider === "github" ? src.spec.repository : src.destination;
    const url = validPage ?? deriveGithubReleasesUrl(repo);
    return url ? { url, provider: "github" } : null;
  }
  if (src.provider === "nexus") {
    const validPage = pageUrl && isValidProviderPageUrl(pageUrl, "nexus") ? pageUrl : null;
    const specModId = src.spec?.provider === "nexus" ? src.spec.modId : null;
    const specGameId = src.spec?.provider === "nexus" ? src.spec.gameId : ENSHROUDED_NEXUS_GAME_ID;
    const destMatch = /^enshrouded\/([1-9]\d{0,8})(?:\/|$)/i.exec(src.destination.trim());
    const url =
      validPage ??
      deriveNexusReleasesUrl(specModId ?? destMatch?.[1], specGameId, nexusEnabled);
    return url ? { url, provider: "nexus" } : null;
  }
  return null;
}

function readAuthors(manifest: Record<string, unknown> | null): string[] {
  if (!manifest) return [];
  const seen = new Set<string>();
  const out: string[] = [];
  const add = (value: unknown) => {
    const s = cleanString(value);
    if (s && !seen.has(s)) {
      seen.add(s);
      out.push(s);
    }
  };
  for (const field of [manifest.authors, manifest.author]) {
    if (Array.isArray(field)) {
      for (const item of field) add(item);
    } else {
      add(field);
    }
  }
  return out;
}

function readHomepage(manifest: Record<string, unknown> | null): string | null {
  if (!manifest) return null;
  for (const key of ["url", "homepage", "website", "website_url"]) {
    const candidate = safeExternalUrl(manifest[key]);
    if (candidate) return candidate;
  }
  return null;
}

function readChangelog(manifest: Record<string, unknown> | null): ModChangelogEntry[] {
  const raw = manifest?.changelog;
  if (!Array.isArray(raw)) return [];
  const entries: ModChangelogEntry[] = [];
  for (const item of raw) {
    if (entries.length >= MAX_CHANGELOG_ENTRIES) break;
    const rec = asRecord(item);
    if (!rec) continue;
    const version = cleanString(rec.version);
    const notesRaw = rec.notes;
    if (!version || !Array.isArray(notesRaw)) continue;
    const notes = notesRaw.map(cleanString).filter((n): n is string => n !== null);
    if (!notes.length) continue;
    entries.push({
      version,
      date: cleanString(rec.date),
      notes,
    });
  }
  return entries;
}

export type LibraryDeclaration = {
  id: string; direction: "provides" | "uses"; version: string;
  dependency?: { range: string; optional: boolean };
  dataPack?: { id: string; range: string };
  observation?: string;
};

// Describe what the exact imported copy requests. Resolution and version matching
// stay in kiln-manage. Never infer availability from these unverified declarations.
function dependency(raw: unknown, owner: string): LibraryDeclaration["dependency"] {
  const entries = Array.isArray(raw) ? raw.filter(item => asRecord(item)?.id === owner) : null;
  const spec = entries ? (entries.length === 1 ? entries[0] : null) : asRecord(raw)?.[owner];
  const object = asRecord(spec);
  if (!object && typeof spec !== "string") return;
  const version = object ? object.version ?? "*" : spec;
  if (typeof version !== "string" || (object?.optional != null && typeof object.optional !== "boolean")) return;
  const range = version.trim() || "*";
  return validRange(range) ? { range, optional: object?.optional === true } : undefined;
}

function validRange(range: string): boolean {
  return range.length <= 128 && /^[a-zA-Z0-9+^~><|=_*.,! -]+$/.test(range);
}

const OWNER = /^[a-z0-9][a-z0-9._-]{0,63}$/;
function qualified(name: string): boolean {
  const colon = name.indexOf(":");
  if (colon < 1 || colon > 64 || name.length - colon - 1 > 128) return false;
  return OWNER.test(name.slice(0, colon)) && /^[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)+$/.test(name.slice(colon + 1));
}

type ClientProtocol = {
  protocol: string; wire: number;
  required?: { id: string; range: string; members: string[] };
};

// A counterpart is checked on a different machine. Its presence in the local
// inventory says nothing about admission on that peer.
export function clientProtocols(row: ModRow): ClientProtocol[] {
  const manifest = asRecord(integrationCopy(row)?.manifest);
  if (!manifest || manifest.id !== row.id || manifest.version !== row.version) return [];
  const section = asRecord(manifest.libraries);
  if (section?.format !== 1 || section.binding !== 1) return [];
  const result: ClientProtocol[] = [];
  const wire = (v: unknown): v is number => typeof v === "number" && Number.isInteger(v) && v >= 1 && v <= 65535;
  for (const [protocol, revision] of Object.entries(asRecord(section.protocols) ?? {}).slice(0, 16)) {
    if (qualified(protocol) && wire(revision)) result.push({ protocol, wire: revision });
  }
  if (!Array.isArray(section.peers)) return result;
  for (const p of section.peers.slice(0, 16)) {
    const peer = asRecord(p);
    if (!peer || typeof peer.id !== "string" || !OWNER.test(peer.id) ||
        typeof peer.protocol !== "string" || !qualified(peer.protocol) || !peer.protocol.startsWith(row.id + ":") ||
        !wire(peer.wire) || typeof peer.range !== "string" || !validRange(peer.range) ||
        !Array.isArray(peer.members) || !peer.members.length || peer.members.length > 8) continue;
    const members: string[] = [];
    for (const item of peer.members) {
      const m = asRecord(item);
      if (typeof m?.id !== "string" || !qualified(m.id) || !m.id.startsWith(peer.id + ":") ||
          typeof m.range !== "string" || !validRange(m.range)) break;
      members.push(m.id + " " + m.range);
    }
    if (members.length === peer.members.length)
      result.push({ protocol: peer.protocol, wire: peer.wire, required: { id: peer.id, range: peer.range, members } });
  }
  return result;
}

export function declaredLibraries(row: ModRow): LibraryDeclaration[] {
  const owner = row.id;
  const manifest = asRecord(integrationCopy(row)?.manifest);
  if (!manifest || manifest.id !== owner || manifest.version !== row.version) return [];
  const section = asRecord(manifest.libraries);
  if (section?.format !== 1 || section.binding !== 1) return [];
  const result: ModDetailsInfo["declarations"] = [];
  for (const direction of ["provides", "uses"] as const) {
    const members = section[direction];
    if (!Array.isArray(members)) continue;
    const seen = new Set<string>();
    for (const item of members.slice(0, 128)) {
      const m = asRecord(item);
      const name = cleanString(direction === "provides" ? m?.name : m?.id);
      const version = cleanString(direction === "provides" ? m?.version : m?.range);
      if (!name || !version || !validRange(version)) continue;
      const id = direction === "provides" ? `${owner}:${name}` : name;
      if (!qualified(id)) continue;
      if (seen.has(id)) return [];
      seen.add(id);
      const declaration: LibraryDeclaration = { id, direction, version };
      if (direction === "uses") declaration.dependency = dependency(manifest.dependencies, id.split(":")[0]);
      else {
        const number = asRecord(asRecord(section.numbers)?.[name]);
        const pack = number?.dataPack;
        if (typeof pack === "string" && OWNER.test(pack) && number?.applies === "restart") {
          const d = dependency(manifest.dependencies, pack);
          if (d && !d.optional) declaration.dataPack = { id: pack, range: d.range };
        }
        const obs = cleanString(asRecord(section.observations)?.[name]);
        if (obs && qualified(obs)) declaration.observation = obs;
      }
      result.push(declaration);
    }
  }
  return result;
}

export function extractModDetails(
  row: ModRow,
  updateStatus: ModUpdateStatus | undefined,
  nexusEnabled: boolean,
): ModDetailsInfo {
  const activeVersion = activeVersionForRow(row);
  const manifest = asRecord(activeVersion?.manifest);

  const manifestRelease = manifestUpdatesLink(manifest, nexusEnabled);
  const statusRelease = statusUpdatesLink(updateStatus, nexusEnabled);
  const rawFoundReason = row.found?.reason ?? null;
  const foundReason =
    row.found && rawFoundReason === "package-folder-conflict"
      ? (row.note?.title ?? t("shell.mods.folderWins"))
      : rawFoundReason;

  return {
    key: row.key,
    id: row.id,
    title: row.name,
    kind: row.kind ?? row.found?.kind ?? null,
    version: row.version ?? activeVersion?.version ?? null,
    authors: readAuthors(manifest),
    description: cleanString(manifest?.description),
    homepage: readHomepage(manifest),
    releases: statusRelease ?? manifestRelease,
    license: cleanString(manifest?.license),
    side: activeVersion?.side ?? cleanString(manifest?.side),
    clients: activeVersion?.clients ?? cleanString(manifest?.clients),
    folder: activeVersion?.folder ?? row.found?.path ?? null,
    found: Boolean(row.found),
    foundReason,
    declarations: declaredLibraries(row),
    changelog: readChangelog(manifest),
  };
}

export function toggleDetailKey(current: string | null, next: string): string | null {
  return current === next ? null : next;
}

export function resolveDetailRow(rows: readonly ModRow[], key: string | null): ModRow | null {
  if (!key) return null;
  return rows.find((r) => r.key === key) ?? rows.find((r) => r.pairedCompanion?.key === key) ?? null;
}

export type EscapeAction = "close-and-focus" | "close" | "clear-selection" | null;

export function nextDetailEscapeAction(opts: {
  inDetail: boolean;
  inList: boolean;
  selecting: boolean;
  hasDetail: boolean;
}): EscapeAction {
  if (opts.inDetail) return opts.hasDetail ? "close-and-focus" : null;
  if (opts.inList) {
    if (opts.selecting) return "clear-selection";
    if (opts.hasDetail) return "close";
  }
  return null;
}

/** The row that takes a removed row's place in the list (the one after it, else the one before it): where the focus goes
 *  once the mod is removed. Null when it was the only row, or is not in `rows`. */
export function neighbourKey(rows: readonly { key: string }[], key: string): string | null {
  const i = rows.findIndex((r) => r.key === key);
  if (i < 0) return null;
  return rows[i + 1]?.key ?? rows[i - 1]?.key ?? null;
}

/** (33.23, HadToRegister) Where Up/Down/Home/End take the keyboard in a list of `count` rows from row `from`: the row's
 *  position, or null for any other key. Up on the first row and Down on the last stay on it. */
export function rowStep(key: string, from: number, count: number): number | null {
  if (count <= 0 || !Number.isFinite(from)) return null;
  const at = Math.max(0, Math.min(count - 1, from));
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  if (key === "ArrowDown") return Math.min(at + 1, count - 1);
  if (key === "ArrowUp") return Math.max(at - 1, 0);
  return null;
}
