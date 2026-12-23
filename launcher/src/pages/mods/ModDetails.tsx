import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from "react";
import { FolderOpen, MoreHorizontal, Settings, X } from "lucide-react";
import * as api from "../../api/commands";
import { KIND_NAME, KIND_SHORT, KIND_TONE } from "../../api/kinds";
import type { ModUpdateStatus } from "../../api/updates";
import { useT } from "../../i18n";
import { ModIcon, iconRef, iconSwitchProps } from "../../shell/modIcons";
import { companionIssueNote, crossEngineNames, displayRows, duplicateDetails, rowLabel, type ModRow } from "../../shell/mods";
import { useNewLook } from "../../shell/newLook";
import { availableUpdate, UpdateBadge } from "../../shell/modUpdates";
import { Badge, Button, IconButton, Menu, toast, type MenuItem } from "../../ui";
import { SwapFade, switchFx } from "../../ui/motion";
import { extractModDetails, hostOfUrl, safeExternalUrl } from "./details";
import type { FolderOffer } from "./openFolder";
import { IntegrationDetails } from "./IntegrationDetails";

/** The panel's own actions for the mod, as the row's switch and More menu have them: absent when the row cannot do it. */
export interface ModDetailsActions {
  openCopy?: (path: string) => void;
  removeCopy?: (target: ModRow) => void;
  toggle?: { on: boolean; onClick: () => void };
  remove?: { disabled?: boolean; title?: string; onClick: () => void };
}

/** Optional power-user actions and context for a paired Kiln settings companion displayed inside `ModDetails`. */
export interface ModDetailsCompanion {
  updateStatus?: ModUpdateStatus;
  folders?: FolderOffer;
  toggle?: { label: string; disabled?: boolean; onClick: () => void };
  configs?: { onClick: () => void };
  updates?: { onClick: () => void };
  changed?: { label: string; disabled?: boolean; onClick: () => void };
  versions?: { label: string; disabled?: boolean; onClick: () => void }[];
  rollbacks?: { label: string; disabled?: boolean; onClick: () => void }[];
  removeOnly?: { disabled?: boolean; title?: string; onClick: () => void };
}

/** The panel's element id: the row's name button points at it (aria-controls) while it shows that row. */
export const MOD_DETAILS_ID = "k-mod-details";

export interface ModDetailsProps {
  row: ModRow;
  rows?: readonly ModRow[];
  previewWarnings?: readonly string[];
  updateStatus: ModUpdateStatus | undefined;
  nexusEnabled: boolean;
  actions?: ModDetailsActions;
  inspector?: {
    settings: { label: string; run: () => void } | null;
    menu: () => MenuItem[];
  };
  companion?: ModDetailsCompanion;
  /** A build that installs updates (../../modInstall): its parts stand where the notice and link are otherwise. */
  modUpdate?: { panel: ReactNode; companion: ReactNode };
  /** Where the mod's folders are (pages/mods/openFolder.ts): Open folder, Open library copy, Open game folder. */
  folders?: FolderOffer;
  onClose: () => void;
  onOpenUrl?: (url: string) => Promise<unknown>;
  onOpenPath?: (path: string, base?: string) => Promise<unknown>;
}

function sideLabel(t: ReturnType<typeof useT>, side: string | null): string | null {
  if (side === "client") return t("mods.details.sideClient");
  if (side === "server") return t("mods.details.sideServer");
  if (side === "both") return t("mods.details.sideBoth");
  return null;
}

export function ModDetails({
  row,
  rows,
  previewWarnings,
  updateStatus,
  nexusEnabled,
  actions,
  inspector,
  companion,
  modUpdate,
  folders,
  onClose,
  onOpenUrl = api.appOpenUrl,
  onOpenPath = api.appOpenPath,
}: ModDetailsProps) {
  const t = useT();
  const newLook = useNewLook();
  const [changelogOpen, setChangelogOpen] = useState(newLook);
  const titleId = useId();

  useEffect(() => {
    setChangelogOpen(newLook);
  }, [row.key, newLook]);

  // (33.12 R3 §3.2) the head stays at the top and lifts off the page once the pane scrolls: a sentinel at the very top,
  // watched by an IntersectionObserver (no scroll handler), marks the pane `data-scrolled` while it is out of view
  const pane = useRef<HTMLElement>(null);
  const top = useRef<HTMLElement>(null);
  useEffect(() => {
    const el = pane.current;
    const mark = top.current;
    if (!newLook || !el || !mark || typeof IntersectionObserver !== "function") return;
    const io = new IntersectionObserver(([e]) => el.toggleAttribute("data-scrolled", !e.isIntersecting), { root: el });
    io.observe(mark);
    return () => { io.disconnect(); el.removeAttribute("data-scrolled"); };
  }, [newLook]);
  // the medallion ignites or quenches when this mod is switched (here, on its row, or by "Turn on/off"), not when the
  // pane moves to another mod
  const medal = useRef<HTMLButtonElement>(null);
  const toggleOn = actions?.toggle?.on;
  const lastToggle = useRef({ key: row.key, on: toggleOn });
  useEffect(() => {
    const was = lastToggle.current;
    lastToggle.current = { key: row.key, on: toggleOn };
    if (was.key === row.key && toggleOn !== undefined && was.on !== undefined && was.on !== toggleOn) switchFx(medal.current, toggleOn);
  }, [row.key, toggleOn]);

  const info = extractModDetails(row, updateStatus, nexusEnabled);
  const paired = row.pairedCompanion ?? null;
  const pairedInfo = paired ? extractModDetails(paired, companion?.updateStatus, nexusEnabled) : null;
  const pairedIssue = paired ? companionIssueNote(row, paired) : null;
  // (kiln#317) a companion found in the game folder has no switch: it says what it does there, or where it is
  const pairedStatusText = paired
    ? pairedIssue
      ? pairedIssue.text
      : paired.found
        ? t("mods.list.inGameFolder")
        : row.on
        ? paired.on
          ? t("companions.detailActive")
          : row.companionOptedOut
            ? t("companions.detailOptedOut")
            : t("companions.detailOff")
        : row.companionOptedOut
          ? t("companions.detailOptedOut")
          : t("companions.detailWithMod")
    : null;
  const pairedStatusTone = pairedIssue
    ? pairedIssue.tone
    : paired?.found
      ? "idle"
      : row.on && paired?.on
      ? "ok"
      : row.companionOptedOut
        ? "idle"
        : "info";
  const sharedNames = useMemo(() => crossEngineNames(displayRows(rows ?? [])), [rows]);
  const displayTitle = rowLabel(row, sharedNames);
  const sideText = sideLabel(t, info.side);

  const openSafe = (rawUrl: string) => {
    const valid = safeExternalUrl(rawUrl);
    if (!valid) return;
    void onOpenUrl(valid).catch((e) => toast.error(e));
  };

  const openPath = (path: string, base?: string) => void onOpenPath(path, base).catch((e) => toast.error(e));
  const offered = availableUpdate(updateStatus, row.entry?.version);
  const description = info.description ? (
    <p className="k-mod-detail-desc" data-testid="mod-details-description">{info.description}</p>
  ) : info.found || !newLook ? (
    <p className="k-mod-detail-empty" data-testid="mod-details-empty">
      {info.found ? t("mods.details.foundEmpty") : t("mods.details.noDescription")}
    </p>
  ) : null;
  const folderButtons = folders && (folders.open || folders.library || folders.gameFolder);

  return (
    // switching mods crossfades the pane (140 ms out over 180 ms in; Hearth Dusk, where motion is allowed)
    <SwapFade swapKey={row.key} target={pane}>
    <aside
      ref={pane}
      id={MOD_DETAILS_ID}
      className="k-mod-detail" data-menu-row={inspector ? "" : undefined}
      aria-label={t("mods.details.label", { name: displayTitle })}
      data-testid="mod-details"
      data-mod-key={row.key}>
      {newLook && <i ref={top} className="k-mod-detail-top" aria-hidden />}
      <div className="k-mod-detail-head">
        {/* in the head, so it stays with the head when the head sticks on Hearth Dusk, above its backdrop (moddetails-close) */}
        <IconButton
          className="k-mod-detail-close"
          size="s"
          variant="ghost"
          icon={<X />}
          label={t("common.close")}
          data-testid="mod-details-close"
          onClick={onClose}
        />
        {newLook && actions?.toggle ? (
          // the lit medallion, as on the row; decorative here (33.12): "Turn on/off" below is the one switch a keyboard
          // and a screen reader meet, never two toggles for one action
          <button {...iconSwitchProps({ on: actions.toggle.on, name: displayTitle, onChange: () => actions.toggle!.onClick(), t })}
            ref={medal} aria-hidden tabIndex={-1} data-testid="mod-details-medallion">
            <ModIcon kind={info.kind} entry={iconRef(row.kind, row.lib, row.entry)} folderIcon={row.folderIcon} />
            <span className="k-mod-switch-mark" aria-hidden />
          </button>
        ) : (
          <ModIcon kind={info.kind} entry={iconRef(row.kind, row.lib, row.entry)} folderIcon={row.folderIcon} />
        )}
        <div className="k-mod-detail-titlewrap">
          <h3 className="k-mod-detail-title" id={titleId}>{displayTitle}</h3>
          <div className="k-mod-detail-sub">
            {info.kind && (
              <span className="k-mod-kind" data-engine={info.kind}>
                <Badge tone={KIND_TONE[info.kind]} title={KIND_NAME[info.kind]}>
                  {KIND_SHORT[info.kind]}
                </Badge>
              </span>
            )}
            {info.version && <span className="k-mono k-mod-detail-ver">{info.version}</span>}
            {newLook && actions?.toggle && (
              <span className={"k-d6-detail-state " + (actions.toggle.on ? "on" : "off")}>
                {actions.toggle.on ? t("newLook.enabled") : t("newLook.disabled")}
              </span>
            )}
            {info.found && <Badge tone="idle">{t("mods.order.gameFolder")}</Badge>}
            {!modUpdate && (!newLook || !offered) && <UpdateBadge status={updateStatus} installed={row.entry?.version} canUse />}
          </div>
        </div>
      </div>

      {modUpdate?.panel}
      {!modUpdate && newLook && offered && (
        <div className="k-d6-upd-strip">
          <span>{updateStatus.candidateVersion ? t("newLook.updateAvailable", { version: updateStatus.candidateVersion }) : t("mods.list.updates")}</span>
          <UpdateBadge status={updateStatus} installed={row.entry?.version} canUse />
        </div>
      )}

      {[row, paired].map((target) => {
        if (!target) return null;
        const detail = duplicateDetails(target);
        if (!detail) return null;
        return (
          <section key={target.key} className="k-mod-duplicates" data-testid="duplicate-installations">
            <strong className="k-tone-warn">{t("shell.mods.duplicate")} · {target.name}</strong>
            <p>{detail.status}</p>
            <p>{[t("shell.mods.managedCopy"), detail.version].filter(Boolean).join(" · ")}<br />{detail.active?.folder}</p>
            {detail.copies.map((copy) => (
              <p key={copy.path}>{[t("mods.order.gameFolder"), copy.version].filter(Boolean).join(" · ")}<br />{copy.path}{" "}
                {actions?.openCopy && <Button size="s" variant="secondary" onClick={() => actions.openCopy?.(copy.path)}>
                  {t("mods.list.openFolder")}
                </Button>}
              </p>
            ))}
            {detail.removable && actions && (
              <Button size="s" variant="danger" disabled={!actions.removeCopy} title={actions.remove?.title}
                onClick={() => actions.removeCopy?.(target)}>
                {t("shell.mods.removeCopy")}
              </Button>
            )}
          </section>
        );
      })}
      {newLook && description}
      {inspector ? (
        <div className="k-mod-detail-actions" role="group" aria-labelledby={titleId} data-testid="mod-details-actions">
          {inspector.settings && (
            <Button variant="secondary" onClick={inspector.settings.run}><Settings size={16} aria-hidden />{inspector.settings.label}</Button>
          )}
          {actions?.toggle && (
            <Button variant="secondary" data-testid="mod-details-toggle" onClick={actions.toggle.onClick}>
              {actions.toggle.on ? t("mods.details.turnOff") : t("mods.details.turnOn")}
            </Button>
          )}
          {/* HadToRegister 12-10 (32.37, R7): the mod's installed folder in the game; its Library copy stays in ⋯ */}
          {folders?.open && (
            <Button variant="secondary" data-testid="mod-details-open-folder" title={t("mods.list.openFolderHint")}
              onClick={() => openPath(folders.open!.path, folders.open!.base)}>
              <FolderOpen size={16} aria-hidden />{t("mods.list.openFolder")}
            </Button>
          )}
          {/* a mod found in the game folder can have nothing left for ⋯ (Open folder has its own button): no button
              then. Asked at every render, so it comes and goes with the mod's state */}
          {inspector.menu().length > 0 && (
            <Menu label={t("mods.list.moreFor", { name: displayTitle })} icon={<MoreHorizontal />} items={inspector.menu} variant="secondary" />
          )}
        </div>
      ) : (actions?.toggle || actions?.remove) && (
        // a group named by the title: a screen reader says whose Turn off and Remove these are
        <div className="k-mod-detail-actions" role="group" aria-labelledby={titleId} data-testid="mod-details-actions">
          {actions.toggle && (
            <Button size="s" variant="secondary" data-testid="mod-details-toggle" onClick={actions.toggle.onClick}>
              {actions.toggle.on ? t("mods.details.turnOff") : t("mods.details.turnOn")}
            </Button>
          )}
          {actions.remove && (
            <Button size="s" variant="danger" data-testid="mod-details-remove" disabled={actions.remove.disabled} title={actions.remove.title} onClick={actions.remove.onClick}>
              {t("common.remove")}
            </Button>
          )}
        </div>
      )}

      {!inspector && folderButtons && (
        <div className="k-mod-detail-actions" role="group" aria-label={t("mods.details.foldersLabel")} data-testid="mod-details-folders">
          {folders.open && (
            <Button size="s" variant="secondary" data-testid="mod-details-open-folder" title={t("mods.list.openFolderHint")}
              onClick={() => openPath(folders.open!.path, folders.open!.base)}>
              {t("mods.list.openFolder")}
            </Button>
          )}
          {folders.library && (
            <Button size="s" variant="secondary" data-testid="mod-details-open-library" title={folders.open ? t("mods.list.openLibraryHint") : t("mods.list.openLibraryNoFolderHint")}
              onClick={() => openPath(folders.library!)}>
              {t("mods.list.openLibrary")}
            </Button>
          )}
          {folders.gameFolder && (
            <Button size="s" variant="secondary" data-testid="mod-details-open-game-folder" title={t("mods.list.openGameFolderHint")} onClick={() => openPath(folders.gameFolder!)}>
              {t("mods.list.openGameFolder")}
            </Button>
          )}
        </div>
      )}

      {!newLook && description}

      {paired && pairedInfo && (
        <section className="k-mod-detail-companion" data-testid="mod-details-companion" data-companion-key={paired.key}>
          <div className="k-mod-detail-companion-head">
            <h4>{t("companions.detailHeading")}</h4>
            {pairedStatusText && (
              <Badge tone={pairedStatusTone} title={pairedIssue?.title}>
                {pairedStatusText}
              </Badge>
            )}
          </div>
          <div className="k-mod-detail-sub">
            {pairedInfo.kind && (
              <Badge tone={KIND_TONE[pairedInfo.kind]} title={KIND_NAME[pairedInfo.kind]}>
                {KIND_SHORT[pairedInfo.kind]}
              </Badge>
            )}
            <span className="k-mono k-mod-detail-ver" data-testid="mod-details-companion-id">{pairedInfo.id}</span>
            {pairedInfo.version && <span className="k-mono k-mod-detail-ver" data-testid="mod-details-companion-version">{pairedInfo.version}</span>}
            {!modUpdate && <UpdateBadge status={companion?.updateStatus} installed={paired.entry?.version} canUse />}
          </div>
          {modUpdate?.companion}
          {pairedInfo.description && <p className="k-mod-detail-desc">{pairedInfo.description}</p>}
          {companion && (
            <div className="k-mod-detail-actions" role="group" aria-label={t("companions.detailHeading")}>
              {companion.toggle && !paired.found && (
                <Button size="s" variant="secondary" data-testid="companion-detail-toggle" disabled={companion.toggle.disabled} onClick={companion.toggle.onClick}>
                  {companion.toggle.label}
                </Button>
              )}
              {companion.changed && (
                <Button size="s" variant="secondary" disabled={companion.changed.disabled} onClick={companion.changed.onClick}>
                  {companion.changed.label}
                </Button>
              )}
              {companion.configs && (
                <Button size="s" variant="secondary" data-testid="companion-detail-configs" onClick={companion.configs.onClick}>
                  {t("mods.list.configs")}
                </Button>
              )}
              {companion.updates && (
                <Button size="s" variant="secondary" onClick={companion.updates.onClick}>
                  {t("mods.list.updates")}
                </Button>
              )}
              {companion.versions?.map((v, i) => (
                <Button key={`ver-${i}`} size="s" variant="secondary" disabled={v.disabled} onClick={v.onClick}>{v.label}</Button>
              ))}
              {companion.rollbacks?.map((rb, i) => (
                <Button key={`rb-${i}`} size="s" variant="secondary" disabled={rb.disabled} onClick={rb.onClick}>{rb.label}</Button>
              ))}
              {companion.folders?.open && (
                <Button size="s" variant="secondary" title={t("mods.list.openFolderHint")}
                  onClick={() => openPath(companion.folders!.open!.path, companion.folders!.open!.base)}>
                  {t("mods.list.openFolder")}
                </Button>
              )}
              {companion.folders?.library && (
                <Button size="s" variant="secondary" title={companion.folders.open ? t("mods.list.openLibraryHint") : t("mods.list.openLibraryNoFolderHint")}
                  onClick={() => openPath(companion.folders!.library!)}>
                  {t("mods.list.openLibrary")}
                </Button>
              )}
              {companion.removeOnly && (
                <Button size="s" variant="danger" data-testid="companion-detail-remove" disabled={companion.removeOnly.disabled} title={companion.removeOnly.title} onClick={companion.removeOnly.onClick}>
                  {t("companions.detailRemoveOnly")}
                </Button>
              )}
            </div>
          )}
          {pairedInfo.declarations.length > 0 && (
            <IntegrationDetails row={paired} rows={rows} declarations={pairedInfo.declarations} previewWarnings={previewWarnings} />
          )}
        </section>
      )}

      {row.lastLibrary && (
        <section className="k-mod-detail-changelog k-mod-integrations" data-testid="mod-library-snapshot" data-live={row.lastLibraryLive ? "true" : "false"}>
          <h4>{t(row.lastLibraryLive ? "mods.details.libraryLive" : "mods.details.libraryStart", {
            side: row.lastLibrary.side, build: row.lastLibrary.build,
          })}</h4>
          <small data-testid="mod-library-meta">{t(row.lastLibraryLive ? "mods.details.libraryLiveMeta" : "mods.details.libraryStaleMeta", {
            version: row.lastLibrary.version, api: row.lastLibrary.api, generation: row.lastLibrary.generation,
          })}</small>
          <div className="k-mod-detail-notes">
            {row.lastLibrary.members.map(member => (
              <div key={member.id} className="k-mod-detail-entry">
                <div className="k-mod-detail-entry-head">
                  <strong>{member.chain.join(" → ")}</strong>
                  <span className="k-mod-detail-entry-date">{member.kind} · {member.stage}</span>
                </div>
                <p>{member.summary}</p>
                <small>
                  {t("mods.details.libraryCounts", { calls: member.calls, refusals: member.refusals,
                    result: member.lastResult ?? t("mods.details.libraryNeverCalled") })}
                  {" · "}
                  {t("mods.details.libraryOwners", {
                    caller: member.caller ?? t("mods.details.libraryNoCaller"),
                    owner: member.executionOwner,
                  })}
                </small>
                {member.aliases.length > 0 && (
                  <p><small>{t("mods.details.librarySharedSite", { aliases: member.aliases.join(", ") })}</small></p>
                )}
                {member.lastCallRefusal && (
                  <p>
                    <strong>{t("mods.details.libraryRefusal", {
                      reason: member.lastCallRefusal.reason, caller: member.lastCallRefusal.caller,
                    })}</strong>
                    {member.lastCallRefusal.omitted > 0 && (
                      <> · {t("mods.details.libraryEarlier", { count: member.lastCallRefusal.omitted })}</>
                    )}
                    <br />{member.lastCallRefusal.path.join(" → ")}
                    <br />{member.lastCallRefusal.reason === "Reentrant"
                      ? t("mods.details.libraryReentryAdvice") : t("mods.details.libraryDepthAdvice")}
                  </p>
                )}
                {member.order.length > 0 && (
                  <ol>
                    {member.order.map(link => (
                      <li key={link.position} value={link.position}>
                        <strong>{link.owner} {link.version}</strong> · {[
                          link.member !== member.id ? t("mods.details.libraryViaMember", { member: link.member }) : null,
                          t("mods.details.libraryPriority", { value: link.priority }),
                          link.before.length ? t("mods.details.libraryBefore", { owners: link.before.join(", ") }) : null,
                          link.after.length ? t("mods.details.libraryAfter", { owners: link.after.join(", ") }) : null,
                          link.unmatchedBefore ? t("mods.details.libraryUnmatchedBefore", { count: link.unmatchedBefore }) : null,
                          link.unmatchedAfter ? t("mods.details.libraryUnmatchedAfter", { count: link.unmatchedAfter }) : null,
                          t("mods.details.libraryListenerCalls", { count: link.calls }),
                          link.status,
                        ].filter(Boolean).join(" · ")}
                      </li>
                    ))}
                  </ol>
                )}
                {member.truncated && <small>{t("mods.details.libraryTruncated")}</small>}
              </div>
            ))}
            {row.lastLibrary.truncated && <small>{t("mods.details.libraryTruncated")}</small>}
          </div>
        </section>
      )}
      {info.declarations.length > 0 && (
        <IntegrationDetails row={row} rows={rows} declarations={info.declarations} previewWarnings={previewWarnings} />
      )}

      {(info.homepage || info.releases) && (
        <div className="k-mod-detail-links" data-testid="mod-details-links">
          {info.homepage && (
            <span className="k-mod-detail-link">
              <Button
                size="s"
                variant="secondary"
                data-testid="mod-details-homepage"
                title={info.homepage}
                data-menu-link={info.homepage} onClick={() => openSafe(info.homepage!)}>
                {t("mods.details.homepage")}
              </Button>
              <span className="k-mono k-mod-detail-host">{hostOfUrl(info.homepage)}</span>
            </span>
          )}
          {info.releases && (
            <span className="k-mod-detail-link">
              <Button
                size="s"
                variant="secondary"
                data-testid="mod-details-releases"
                title={info.releases.url}
                data-menu-link={info.releases.url} onClick={() => openSafe(info.releases!.url)}>
                {info.releases.provider === "nexus"
                  ? t("mods.details.releasesNexus")
                  : t("mods.details.releasesGithub")}
              </Button>
            </span>
          )}
        </div>
      )}

      <dl className="k-mod-detail-meta">
        {info.authors.length > 0 && (
          <div className="k-mod-detail-row">
            <dt>{t("mods.details.author")}</dt>
            <dd data-testid="mod-details-authors">{info.authors.join(", ")}</dd>
          </div>
        )}
        <div className="k-mod-detail-row">
          <dt>{t("mods.details.id")}</dt>
          <dd className="k-mono" data-testid="mod-details-id">{info.id}</dd>
        </div>
        {sideText && (
          <div className="k-mod-detail-row">
            <dt>{t("mods.details.side")}</dt>
            <dd>{sideText}</dd>
          </div>
        )}
        {info.license && (
          <div className="k-mod-detail-row">
            <dt>{t("mods.details.license")}</dt>
            <dd>{info.license}</dd>
          </div>
        )}
        {info.found && (info.folder || info.foundReason) && (
          <div className="k-mod-detail-row">
            <dt>{t("mods.details.source")}</dt>
            <dd>
              {info.folder && <span className="k-mono" data-testid="mod-details-location">{info.folder}</span>}
              {info.folder && info.foundReason && <br />}
              {info.foundReason && <span>{info.foundReason}</span>}
            </dd>
          </div>
        )}
      </dl>

      {info.changelog.length > 0 && (
        <details
          key={row.key}
          className="k-mod-detail-changelog"
          data-testid="mod-details-changelog"
          open={changelogOpen}
          onToggle={(e) => setChangelogOpen(e.currentTarget.open)}>
          <summary>{t("mods.details.changelog", { version: info.changelog[0].version })}</summary>
          <div className="k-mod-detail-notes">
            {info.changelog.map((entry, entryIdx) => (
              <div key={`${entry.version}-${entry.date ?? ""}-${entryIdx}`} className="k-mod-detail-entry">
                {(!newLook || entryIdx > 0 || entry.date) && (
                  <div className="k-mod-detail-entry-head">
                    {(!newLook || entryIdx > 0) && <span className="k-mono">{entry.version}</span>}
                    {entry.date && <span className="k-mod-detail-entry-date">{entry.date}</span>}
                  </div>
                )}
                <ul>
                  {entry.notes.map((note, idx) => (
                    <li key={idx}>{note}</li>
                  ))}
                </ul>
              </div>
            ))}
          </div>
        </details>
      )}
    </aside>
    </SwapFade>
  );
}
