import { useT } from "../../i18n";
import { integrationCopy, type ModRow } from "../../shell/mods";
import { declaredLibraries, type LibraryDeclaration } from "./details";

type T = ReturnType<typeof useT>;

// The complete list, not the current search results. This is a view over the
// selected copies and the existing resolver's decisions, never another resolver.
function inventory(rows: readonly ModRow[], declarations: LibraryDeclaration[]) {
  const providers = new Map<string, ModRow[]>();
  const requested = new Set(declarations.filter(m => m.direction === "uses").map(m => m.id.split(":")[0]));
  const provided = new Set(declarations.filter(m => m.direction === "provides").map(m => m.id));
  const consumers = new Map<string, { row: ModRow; request: LibraryDeclaration }[]>();
  for (const row of rows) {
    if (row.kind !== "kiln") continue;
    if (requested.has(row.id) && (!row.found || (row.found.id === row.id && row.found.state === "loads"))) {
      const matches = providers.get(row.id) ?? [];
      matches.push(row);
      providers.set(row.id, matches);
    }
    if (!provided.size || !row.entry || row.found) continue;
    for (const request of declaredLibraries(row)) {
      if (request.direction !== "uses" || !provided.has(request.id)) continue;
      const entries = consumers.get(request.id) ?? [];
      entries.push({ row, request });
      consumers.set(request.id, entries);
    }
  }
  return { providers, consumers };
}

function packageRequest(t: T, request: LibraryDeclaration) {
  const owner = request.id.split(":")[0];
  return request.dependency
    ? t(request.dependency.optional ? "mods.details.libraryOptional" : "mods.details.libraryNeeds",
        { owner, range: request.dependency.range })
    : t("mods.details.libraryUnspecified", { owner });
}

function sourceLabel(t: T, row: ModRow) {
  const version = integrationCopy(row);
  if (!version) return "";
  const origin = version.source?.type;
  const source = origin === "modpack" ? t("mods.details.libraryModpack")
    : origin === "file" ? t("mods.details.libraryFile")
    : origin === "folder" ? t("mods.details.libraryFolder") : "";
  const hash = /^(?:kdh1:)?[a-f0-9]{64}$/.test(version.hash) ? version.hash : "";
  return [source, hash].filter(Boolean).join(" · ");
}

function profileStatus(t: T, row: ModRow) {
  if (!row.entry) return t("mods.details.libraryUnselected");
  if (!row.on) return t("mods.details.libraryOff");
  if (row.wontRun || row.staysOff) return t("mods.details.libraryBlocked");
  if (row.withWorld) return t("mods.details.libraryWithWorld");
  return "";
}

function describeProvider(t: T, request: LibraryDeclaration, matches: ModRow[]) {
  if (!matches.length) return t("mods.details.libraryMissing");
  const candidates = matches.filter(row => row.found || row.on);
  if (candidates.length > 1) return t("mods.details.libraryAmbiguous");
  const row = candidates[0] ?? matches[0];
  if (row.found) return t("mods.details.libraryDropin");
  const copy = integrationCopy(row);
  if (!copy) {
    const changed = row.changed || row.lib?.versions.some(v => v.changed && (!row.entry || v.hash === row.entry.hash));
    return t(changed ? "mods.details.libraryChanged" : "mods.details.libraryLostPin");
  }
  const member = declaredLibraries(row).find(d => d.direction === "provides" && d.id === request.id);
  const identity = t(row.entry ? "mods.details.libraryProfile" : "mods.details.libraryCopy",
    { id: row.id, version: copy.version });
  const contract = member ? t("mods.details.libraryDeclaredVersion", { member: member.id, version: member.version })
      : t("mods.details.libraryMissingMember");
  return [identity, profileStatus(t, row), contract, sourceLabel(t, row)].filter(Boolean).join(" · ");
}

export function IntegrationDetails({ row, rows, declarations }: {
  row: ModRow;
  rows?: readonly ModRow[];
  declarations: LibraryDeclaration[];
}) {
  const t = useT();
  const catalog = rows && inventory(rows, declarations);
  const source = [profileStatus(t, row), sourceLabel(t, row)].filter(Boolean).join(" · ");
  return (
    <details className="k-mod-detail-changelog k-mod-integrations" data-testid="mod-library-declared">
      <summary>{t("mods.details.declaredLibraries")}</summary>
      <p>{t("mods.details.libraryPreview")}</p>
      {source && <small>{source}</small>}
      <ul>
        {declarations.map((m, i) => {
          const readers = catalog?.consumers.get(m.id) ?? [];
          return <li key={i}>
            {t(m.direction === "provides" ? "mods.details.libraryProvides" : "mods.details.libraryUses",
              { member: m.id, version: m.version })}
            {m.direction === "uses" && (
              <div>
                {packageRequest(t, m)}
                {catalog && <p><small>{describeProvider(t, m, catalog.providers.get(m.id.split(":")[0]) ?? [])}</small></p>}
              </div>
            )}
            {readers.slice(0, 16).map(({ row: reader, request }) => (
              <p key={reader.key}><small>{[
                t("mods.details.libraryConsumer", { id: reader.id, version: reader.version ?? "" }),
                profileStatus(t, reader), packageRequest(t, request),
                `${request.id} ${request.version}`,
              ].filter(Boolean).join(" · ")}</small></p>
            ))}
            {readers.length > 16 && <small>{t("mods.details.libraryTruncated")}</small>}
          </li>;
        })}
      </ul>
    </details>
  );
}
