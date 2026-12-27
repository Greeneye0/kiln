// Settings, Profiles (and the optional /profiles page): profiles as a background feature. One profile is always loaded
// per game (the main screen's switches show it; the launcher makes "My mods" by itself), and here the player keeps
// others: every saved profile with its mod count over every kind and the server it is for, which one is loaded, Load,
// "Copy this profile..." (a guided single-dialog flow: name, 3 worlds & characters choices, automatic backup before
// touching saves, load-now toggle, and a persistent summary banner afterwards) and "New empty profile..." (both always
// visible), Rename, the folders and notes dialog, Worlds & characters, Delete (not the loaded one), and "No profile"
// (the game folder decides). The modpack flow's "Server: <name>" profiles are listed here too; that flow loads them
// itself. Crucible's packs sit under it (pages/settings/sections/Mods.tsx and pages/ProfilesPage.tsx).
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { MoreHorizontal } from "lucide-react";
import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import type { ProfileSummary } from "../api/commands";
import { otherFolderProfile, otherFolderTitle, profileBackupsFolder } from "../shell/dataFolderText";
import { invalidateGame, qk, showActive, useActiveProfile, useDataFolder, useGame, useGameStatus, useProfile, useProfiles } from "../api/hooks";
import { totalCount } from "../api/kinds";
import { ProfileSettingsModal } from "../pages/profiles/ProfileLayout";
import { ProfileIsolationModal } from "./SaveArchives";
import { dropinKinds, setDropins } from "../pages/profiles/dropins";
import { forgetProfileEdits, useProfileEdit } from "../pages/profiles/useProfileEdit";
import { notifyLibraryChanged } from "../shell/libraryChanged";
import { notifyActivation } from "../shell/notices";
import { rich, useT } from "../i18n";
import { PackLine, UninstallPackModal, packMenu, usePackLacking } from "../crucible/Profiles";
import { useCrucibleOn, useInstances, useUpdates } from "../crucible/state";
import { ProfileMemoryCard } from "./MemoryNotice";
import type { PackInstance } from "../api/commands";
import { Banner, Button, Card, ConfirmDanger, EmptyState, Field, Menu, Modal, PageHeader, Skeleton, TextInput, Toggle, errorText, fmtAgo, notifyPlacementCleanup, toast } from "../ui";

type SavesChoice = "shared" | "copy-current" | "empty";

// Capture intent when the dialog opens: a query/selection change must never turn a copy into an empty profile.
type SaveProfile =
  | { kind: "empty"; gameId: string | null; prev: ProfileSummary | null }
  | { kind: "copy"; from: ProfileSummary; gameId: string | null; prev: ProfileSummary | null };

interface CreationSummary {
  profileId: string;
  kind: "empty" | "copy";
  name: string;
  fromName: string | null;
  savesChoice: SavesChoice;
  backupMade: boolean;
  loadedNow: boolean;
  previousId: string | null;
  previousName: string | null;
  gameId: string | null;
  issue?: { kind: "isolation" | "load"; detail: string } | null;
}

export function ProfilesCard({ standalone = false }: { standalone?: boolean } = {}) {
  const t = useT();
  const qc = useQueryClient();
  const dataFolder = useDataFolder();
  const nav = useNavigate();
  const { game } = useGame();
  const status = useGameStatus(game?.id);
  const profiles = useProfiles();
  const active = useActiveProfile(game?.id);
  const profileSaves = useQuery({
    queryKey: qk.profileSaves(game?.id ?? ""),
    queryFn: () => api.savesProfileStatus(game!.id),
    enabled: !!game,
  });
  const [saveAs, setSaveAs] = useState<SaveProfile | null>(null);
  const [summary, setSummary] = useState<CreationSummary | null>(null);
  const [rename, setRename] = useState<ProfileSummary | null>(null);
  const [folders, setFolders] = useState<string | null>(null);
  const [isolationFor, setIsolationFor] = useState<Pick<ProfileSummary, "id" | "name" | "isolatedSaves"> | null>(null);
  const [del, setDel] = useState<ProfileSummary | null>(null);
  // (dev.30) Crucible packs: a profile made from a pack is an instance (its pack, version, update, Undo, Uninstall)
  const crucible = useCrucibleOn();
  const instances = useInstances(crucible);
  const updates = useUpdates(game?.id, crucible);
  const lacking = usePackLacking([...instances.byProfile.keys()], crucible);
  const [uninstall, setUninstall] = useState<{ id: string; instance: PackInstance } | null>(null);
  const running = !!status.data?.running;
  const installed = !!status.data?.runtime.installed;
  const loaded = active.data?.profileId ?? null;
  const list = profiles.data ?? [];
  const nameOf = (id: string | null) => (id ? list.find((p) => p.id === id)?.name ?? id : t("profilesSettings.noProfile"));
  const load = useMutation({
    mutationFn: (pid: string | null) => (pid ? api.profileActivate(pid, game!.id) : api.profileDeactivate(game!.id).then((r) => { notifyPlacementCleanup(r); return null; })),
    // the loaded one changes at once (the activation answers after the backend has written it); a failure puts it back
    onMutate: (pid) => showActive(qc, game!.id, pid),
    onSuccess: (r, pid) => {
      qc.setQueryData(qk.active(game!.id), r);
      invalidateGame(qc, game!.id);
      setSummary(null);
      toast.ok(pid ? t("profilesSettings.loadedToast", { name: nameOf(pid) }) : t("profilesSettings.noneLoadedToast"), pid ? (status.data?.start === "direct" ? t("profilesSettings.loadedDetailDirect") : t("profilesSettings.loadedDetail")) : t("profilesSettings.noneLoadedDetail"));
      notifyActivation(r);
    },
    onError: (e, pid, undo) => { undo?.(); if (!notifyLibraryChanged(qc, e, () => load.mutate(pid))) toast.error(e); },
  });
  const blocked = !game || !installed || running || load.isPending;
  const why = !game ? t("profilesSettings.findGame") : !installed ? t("profilesSettings.installKiln") : running ? t("profilesSettings.closeGame") : undefined;
  const cur = list.find((p) => p.id === loaded) ?? null;
  const ready = profiles.isSuccess && !profiles.isFetching && (!game || (active.isSuccess && !active.isFetching)) && !load.isPending;
  const canCopy = ready && !!cur;
  const canCreateEmpty = ready;

  const sub = status.data?.otherFolderProfile
    ? <span className="k-tone-warn" title={otherFolderTitle(status.data.otherFolderProfile)} data-testid="other-folder-profile">{otherFolderProfile()}</span>
    : cur ? rich("profilesSettings.subLoaded", { name: <b>{cur.name}</b> }) : t("profilesSettings.sub");

  const actions = (
    <>
      <Button size="s" disabled={!canCopy} title={canCopy ? undefined : t("profilesSettings.loadFirst")}
        onClick={() => { if (canCopy) setSaveAs({ kind: "copy", from: cur, gameId: game?.id ?? null, prev: cur }); }}>
        {t("profilesSettings.saveAs")}
      </Button>
      <Button size="s" disabled={!canCreateEmpty}
        onClick={() => { if (canCreateEmpty) setSaveAs({ kind: "empty", gameId: game?.id ?? null, prev: cur }); }}>
        {t("profilesSettings.createEmpty")}
      </Button>
    </>
  );

  const isolationResolved =
    !!summary && summary.issue?.kind === "isolation" && !!list.find((p) => p.id === summary.profileId)?.isolatedSaves;
  useEffect(() => {
    if (isolationResolved) setSummary(null);
  }, [isolationResolved]);
  const visibleSummary = isolationResolved ? null : summary;

  const body = (
    <>
      {visibleSummary && (
        <div data-testid="profile-create-summary" data-tone={visibleSummary.issue ? "warn" : "ok"}>
          <Banner
            tone={visibleSummary.issue ? "warn" : "ok"}
            title={
              visibleSummary.issue?.kind === "isolation"
                ? t("profilesSettings.ownSavesFailed", { name: visibleSummary.name })
                : visibleSummary.issue?.kind === "load"
                  ? t("profilesSettings.loadNowFailed", { name: visibleSummary.name })
                  : visibleSummary.kind === "copy"
                    ? t(visibleSummary.loadedNow ? "profilesSettings.summaryTitleCopyLoaded" : "profilesSettings.summaryTitleCopy", { from: visibleSummary.fromName ?? "", name: visibleSummary.name })
                    : t(visibleSummary.loadedNow ? "profilesSettings.summaryTitleEmptyLoaded" : "profilesSettings.summaryTitleEmpty", { name: visibleSummary.name })
            }
            actions={
              <>
                {visibleSummary.issue?.kind === "isolation" && (
                  <Button
                    size="s"
                    onClick={() => {
                      const target = list.find((x) => x.id === visibleSummary.profileId) ?? { id: visibleSummary.profileId, name: visibleSummary.name, isolatedSaves: false };
                      setIsolationFor(target);
                    }}
                  >
                    {t("profilesSettings.savesIsolation")}
                  </Button>
                )}
                {visibleSummary.gameId && visibleSummary.issue?.kind !== "isolation" && <Button size="s" onClick={() => nav("/saves")}>{t("profilesSettings.openSaves")}</Button>}
                <Button size="s" variant="ghost" onClick={() => setSummary(null)}>{t("common.ok")}</Button>
              </>
            }
          >
            <div className="k-stack k-pf-summary-list">
              {visibleSummary.issue && (
                <p className="k-tone-warn" data-testid="profile-create-issue">{visibleSummary.issue.detail}</p>
              )}
              <p>
                {visibleSummary.kind === "copy"
                  ? t("profilesSettings.summaryWhatCopy", { from: visibleSummary.fromName ?? "" })
                  : t("profilesSettings.summaryWhatEmpty")}
              </p>
              <p>
                {visibleSummary.savesChoice === "copy-current"
                  ? t("profilesSettings.summarySavesCopy")
                  : visibleSummary.savesChoice === "empty"
                    ? t("profilesSettings.summarySavesEmpty")
                    : t("profilesSettings.summarySavesShared")}
              </p>
              <p>
                {t(visibleSummary.backupMade ? "profilesSettings.summaryBackupMade" : "profilesSettings.summaryBackupUntouched")}
              </p>
              <p>
                {visibleSummary.loadedNow
                  ? visibleSummary.previousName
                    ? t("profilesSettings.summaryReturnLoaded", { name: visibleSummary.previousName })
                    : t("profilesSettings.summaryReturnLoadedNone")
                  : visibleSummary.previousName
                    ? t("profilesSettings.summaryReturnStayed", { previous: visibleSummary.previousName, name: visibleSummary.name })
                    : t("profilesSettings.summaryReturnStayedNone", { name: visibleSummary.name })}
              </p>
            </div>
          </Banner>
        </div>
      )}
      {profiles.isLoading ? <Skeleton lines={3} /> : profiles.error ? <EmptyState title={t("profilesSettings.unreadable")} hint={errorText(profiles.error)} /> : (
        <ul className="k-list k-profiles" aria-label={t("profilesSettings.saved")}>
          {list.map((p) => {
            const n = totalCount(p.counts);
            const here = p.id === loaded;
            const inst = crucible ? instances.byProfile.get(p.id) ?? null : null;
            const upd = inst ? updates.data?.find((u) => u.profile === p.id) ?? null : null;
            return (
              <li key={p.id} className="k-list-item" style={{ padding: "8px 0" }}>
                <span className="k-stack" style={{ gap: 1, flex: 1, minWidth: 0 }}>
                  <span className="k-item-title k-ellipsis">
                    {p.name}
                    {inst && <span className="kcr-tag" data-testid="crucible-tag">{t("crucible.profiles.tag")}</span>}
                    {p.isolatedSaves && <span className="k-pill k-tone-info" style={{ marginLeft: 6 }} data-testid="own-saves-pill">{t("profilesSettings.ownSaves")}</span>}
                  </span>
                  {inst && <PackLine instance={inst} update={upd} profileId={p.id} />}
                  <span className="k-item-sub">{p.server
                    ? t("profilesSettings.lineServer", { count: n, server: p.server.name ?? p.server.id, ago: fmtAgo(p.updated) })
                    : t("profilesSettings.line", { count: n, ago: fmtAgo(p.updated) })}</span>
                </span>
                {here ? <span className="k-pill k-tone-gold">{t("profilesSettings.loaded")}</span> : (
                  <Button size="s" disabled={blocked} title={why} loading={load.isPending && load.variables === p.id} onClick={() => load.mutate(p.id)}>{t("profilesSettings.load")}</Button>
                )}
                <Menu label={t("profilesSettings.more", { name: p.name })} icon={<MoreHorizontal />} size="s" items={[
                  { label: t("profilesSettings.rename"), onSelect: () => setRename(p) },
                  { label: t("profilesSettings.folders"), onSelect: () => setFolders(p.id) },
                  { label: t("profilesSettings.savesIsolation"), onSelect: () => setIsolationFor(p) },
                  ...(inst ? packMenu(p.id, inst, upd, game?.id ?? null, qc, p.active.length > 0, () => setUninstall({ id: p.id, instance: inst }), lacking.get(p.id)) : []),
                  ...(inst ? [] : [{ label: t("common.delete"), danger: true, disabled: p.active.length > 0, title: p.active.length ? t("contextMenu.loaded") : undefined, onSelect: () => setDel(p) }]),
                ]} />
              </li>
            );
          })}
          <li className="k-list-item" style={{ padding: "8px 0" }}>
            <span className="k-stack" style={{ gap: 1, flex: 1, minWidth: 0 }}>
              <span className="k-item-title">{t("profilesSettings.noProfile")}</span>
              <span className="k-item-sub">{t("profilesSettings.noProfileSub")}</span>
            </span>
            {game && !loaded && active.isSuccess ? <span className="k-pill k-tone-gold">{t("profilesSettings.loaded")}</span> : (
              <Button size="s" disabled={blocked || !loaded} title={why} loading={load.isPending && load.variables === null} onClick={() => load.mutate(null)}>{t("profilesSettings.load")}</Button>
            )}
            <span style={{ width: 32, flex: "none" }} aria-hidden />
          </li>
        </ul>
      )}
      {saveAs && <SaveAsModal creation={saveAs} onClose={() => setSaveAs(null)} onSaved={(p, outcome, errs) => {
        qc.invalidateQueries({ queryKey: qk.profiles });
        setSummary(outcome);
        if (errs.isolationError) {
          toast.error(errs.isolationError, t("profilesSettings.ownSavesFailed", { name: p.name }));
          return;
        }
        if (errs.loadError) {
          toast.error(errs.loadError, t("profilesSettings.loadNowFailed", { name: p.name }));
          return;
        }
        if (outcome.loadedNow) {
          toast.ok(t("profilesSettings.loadedToast", { name: p.name }), status.data?.start === "direct" ? t("profilesSettings.loadedDetailDirect") : t("profilesSettings.loadedDetail"));
        } else if (saveAs.kind === "empty") {
          toast.ok(t("profilesSettings.createdLocal", { name: p.name }), t("profilesSettings.createdLocalDetail"));
        } else {
          toast.ok(t("profilesSettings.savedAs", { name: p.name }), cur ? t("profilesSettings.staysLoaded", { name: cur.name }) : t("profilesSettings.loadedStaysLoaded"),
            { actions: game && game.id === saveAs.gameId && !status.data?.otherFolderProfile ? [{ label: t("profilesSettings.loadIt"), onClick: () => load.mutate(p.id) }] : [] });
        }
      }} />}
      <RenameModal profile={rename} onClose={() => setRename(null)} />
      {uninstall && <UninstallPackModal profileId={uninstall.id} instance={uninstall.instance} onClose={() => setUninstall(null)} />}
      {folders && (
        <FoldersModal
          id={folders}
          onClose={() => setFolders(null)}
          onOpenIsolation={() => {
            const target = list.find((x) => x.id === folders) ?? null;
            setFolders(null);
            if (target) setIsolationFor(target);
          }}
        />
      )}
      {isolationFor && (
        <ProfileIsolationModal
          open
          onClose={() => setIsolationFor(null)}
          profileId={isolationFor.id}
          profileName={isolationFor.name}
          gameId={game?.id ?? null}
          currentlyIsolated={!!isolationFor.isolatedSaves}
          hasExistingStash={!!profileSaves.data?.stashedProfiles.some((s) => s.profileId === isolationFor.id)}
          existingStashFiles={profileSaves.data?.stashedProfiles.find((s) => s.profileId === isolationFor.id)?.files ?? 0}
          steamCloud={!!profileSaves.data?.steamCloud}
          running={running}
          onApplied={(res) => setSummary((s) => (s?.profileId === res.profile.id ? null : s))}
        />
      )}
      <ConfirmDanger open={!!del} onClose={() => setDel(null)} title={t("profilesSettings.deleteAsk", { name: del?.name ?? "" })} message={t("profilesSettings.deleteMessage", { folder: profileBackupsFolder(dataFolder.data?.path) })} word={del?.id ?? ""}
        action={t("common.delete")} onConfirm={async () => {
          try {
            const id = del!.id;
            await api.profileDelete(id);
            // nothing of it stays: a profile made again under the same name (the same id) starts from its own files
            forgetProfileEdits(id);
            qc.removeQueries({ queryKey: qk.profile(id) });
            qc.removeQueries({ queryKey: ["profile_resolve", id] });
            toast.ok(t("profilesSettings.deleted"));
            setSummary((s) => (s && (s.profileId === id || s.previousId === id) ? null : s));
            qc.invalidateQueries({ queryKey: qk.profiles });
            qc.invalidateQueries({ queryKey: ["saves_profile_status"] });
          }
          catch (e) { toast.error(e); throw e; }
        }} />
    </>
  );

  if (standalone) {
    return (
      <>
        <PageHeader title={t("profilesSettings.title")} sub={sub} actions={actions} />
        {installed && <ProfileMemoryCard profileId={loaded} standalone />}
        <Card id="profiles" aria-label={t("profilesSettings.saved")} title={t("profilesSettings.saved")}>
          {body}
        </Card>
      </>
    );
  }

  return (
    <Card id="profiles" aria-label={t("profilesSettings.title")} title={t("profilesSettings.title")} sub={sub} actions={actions}>
      {body}
      {installed && <ProfileMemoryCard profileId={loaded} />}
    </Card>
  );
}

function SaveAsModal({
  creation,
  onClose,
  onSaved,
}: {
  creation: SaveProfile;
  onClose: () => void;
  onSaved: (p: api.Profile, outcome: CreationSummary, errs: { isolationError: unknown; loadError: unknown }) => void;
}) {
  const t = useT();
  const qc = useQueryClient();
  const from = creation.kind === "copy" ? creation.from : null;
  const { game: liveGame } = useGame();
  const gameStatus = useGameStatus(creation.gameId ?? undefined);
  const running = !!gameStatus.data?.running;
  const installed = !!gameStatus.data?.runtime.installed;
  const foreign = !!gameStatus.data?.otherFolderProfile;
  const sameGame = !!creation.gameId && !!liveGame && liveGame.id === creation.gameId;
  const canToggleLoadNow = sameGame && installed && !foreign;
  const canLoadNow = canToggleLoadNow && !running;
  const loadWhy = !creation.gameId || !liveGame
    ? t("profilesSettings.findGame")
    : foreign
      ? otherFolderProfile()
      : !installed
        ? t("profilesSettings.installKiln")
        : running
          ? t("profilesSettings.closeGame")
          : undefined;

  const [name, setName] = useState("");
  const [savesChoice, setSavesChoice] = useState<SavesChoice>("shared");
  const [loadNow, setLoadNow] = useState(false);

  const wantLoadNow = loadNow && canToggleLoadNow;
  const runningBlocked = running && ((savesChoice !== "shared" && !!creation.gameId) || wantLoadNow);
  const copySavesDisabled = !creation.gameId;

  const save = useMutation({
    mutationFn: async () => {
      const requestedSaves = savesChoice;
      const made = await api.profileCreate(name.trim(), from ? from.id : null);
      let finalProfile = made;
      let isolationStatus: api.ProfileSavesStatus | null = null;
      let backupId: string | null = null;
      let effectiveSavesChoice: SavesChoice = requestedSaves;
      let isolationError: unknown = null;

      if (requestedSaves !== "shared") {
        const effectiveSeed: api.SeedMode = creation.gameId ? requestedSaves : "empty";
        try {
          const res = await api.savesProfileSetIsolation(made.id, creation.gameId, true, effectiveSeed);
          finalProfile = res.profile;
          isolationStatus = res.status ?? null;
          backupId = res.backupId ?? null;
        } catch (e) {
          isolationError = e;
          effectiveSavesChoice = "shared";
        }
      }

      let activation: api.Activation | null = null;
      let loadError: unknown = null;
      if (!isolationError && wantLoadNow && canLoadNow && creation.gameId) {
        try {
          activation = await api.profileActivate(finalProfile.id, creation.gameId);
        } catch (e) {
          loadError = e;
        }
      }

      return {
        profile: finalProfile,
        requestedSaves,
        isolationStatus,
        backupId,
        effectiveSavesChoice,
        isolationError,
        activation,
        loadError,
      };
    },
    onSuccess: ({ profile, requestedSaves, isolationStatus, backupId, effectiveSavesChoice, isolationError, activation, loadError }) => {
      qc.setQueryData(qk.profile(profile.id), profile);
      if (creation.gameId) {
        if (isolationStatus && !activation && !loadError) qc.setQueryData(qk.profileSaves(creation.gameId), isolationStatus);
        else if (requestedSaves !== "shared" || loadError) qc.invalidateQueries({ queryKey: qk.profileSaves(creation.gameId) });
        if (backupId || activation || requestedSaves !== "shared" || loadError) qc.invalidateQueries({ queryKey: qk.backups(creation.gameId) });
        if (loadError) {
          qc.invalidateQueries({ queryKey: qk.gameStatus(creation.gameId) });
          qc.invalidateQueries({ queryKey: qk.active(creation.gameId) });
        }
        if (activation) {
          qc.setQueryData(qk.active(creation.gameId), activation);
          invalidateGame(qc, creation.gameId);
          notifyActivation(activation);
        }
      } else if (requestedSaves !== "shared") {
        qc.invalidateQueries({ queryKey: ["saves_profile_status"] });
      }
      const outcome: CreationSummary = {
        profileId: profile.id,
        kind: creation.kind,
        name: profile.name,
        fromName: from?.name ?? null,
        savesChoice: effectiveSavesChoice,
        backupMade: !!backupId || (!!activation && !!creation.prev?.isolatedSaves),
        loadedNow: !!activation,
        previousId: creation.prev?.id ?? null,
        previousName: creation.prev?.name ?? null,
        gameId: creation.gameId,
        issue: isolationError
          ? { kind: "isolation", detail: errorText(isolationError) }
          : loadError
            ? { kind: "load", detail: errorText(loadError) }
            : null,
      };
      setName("");
      onClose();
      onSaved(profile, outcome, { isolationError, loadError });
    },
    onError: (e) => toast.error(e),
  });
  const canSubmit = !!name.trim() && !runningBlocked && !save.isPending;

  const choices: { id: SavesChoice; title: string; hint: string; disabled?: boolean; titleAttr?: string }[] = [
    {
      id: "shared",
      title: t("profilesSettings.savesChoiceShared"),
      hint: t("profilesSettings.savesChoiceSharedHint"),
    },
    {
      id: "copy-current",
      title: t("profilesSettings.savesChoiceCopy"),
      hint: t("profilesSettings.savesChoiceCopyHint"),
      disabled: copySavesDisabled,
      titleAttr: copySavesDisabled ? t("profilesSettings.findGame") : undefined,
    },
    {
      id: "empty",
      title: t("profilesSettings.savesChoiceEmpty"),
      hint: t("profilesSettings.savesChoiceEmptyHint"),
    },
  ];

  return (
    <Modal open onClose={onClose} locked={save.isPending} title={t(from ? "profilesSettings.saveAsTitle" : "profilesSettings.createEmptyTitle")} width={560}
      footer={<>
        <Button variant="ghost" disabled={save.isPending} onClick={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" disabled={!name.trim() || runningBlocked} title={runningBlocked ? t("saveArchives.closeGame") : undefined} loading={save.isPending} onClick={() => save.mutate()}>{t("common.save")}</Button>
      </>}>
      <div className="k-stack" style={{ gap: 16 }}>
        <Field
          label={t("profilesSettings.name")}
          hint={from
            ? t("profilesSettings.copyOf", { name: from.name })
            : t(wantLoadNow && canLoadNow ? "profilesSettings.createEmptyLoadHint" : "profilesSettings.createEmptyHint")}
          htmlFor="pf-save-as"
        >
          <TextInput id="pf-save-as" data-autofocus disabled={save.isPending} value={name} onChange={(e) => setName(e.target.value)} placeholder={from ? t("profilesSettings.copyName", { name: from.name }) : ""}
            onKeyDown={(e) => { if (e.key === "Enter" && canSubmit) save.mutate(); }} />
        </Field>

        <Field label={t("profileSaves.fieldLabel")} hint={t("profilesSettings.savesChoiceHint")}>
          <div className="k-choice-list" role="radiogroup" aria-label={t("profileSaves.fieldLabel")} data-testid="profile-create-saves-choice">
            {choices.map((c) => {
              const selected = savesChoice === c.id;
              return (
                <label
                  key={c.id}
                  className={"k-choice" + (selected ? " on" : "") + (c.disabled ? " disabled" : "")}
                  title={c.titleAttr}
                  data-choice={c.id}
                >
                  <input
                    type="radio"
                    name="pf-create-saves"
                    value={c.id}
                    checked={selected}
                    disabled={c.disabled || save.isPending}
                    onChange={() => setSavesChoice(c.id)}
                  />
                  <span className="k-choice-body">
                    <span className="k-choice-title">{c.title}</span>
                    <span className="k-choice-hint">{c.hint}</span>
                  </span>
                </label>
              );
            })}
          </div>
          {savesChoice !== "shared" && !!creation.gameId && (
            <p className="k-hint" style={{ margin: "6px 0 0" }} data-testid="profile-create-backup-note">
              {t("profilesSettings.autoBackupNote")}
            </p>
          )}
        </Field>

        <Toggle
          id="pf-load-now"
          checked={wantLoadNow}
          disabled={(!canLoadNow && !wantLoadNow) || save.isPending}
          onChange={setLoadNow}
          label={t("profilesSettings.loadNow")}
          hint={canLoadNow
            ? (from ? t("profilesSettings.loadNowHintCopy", { name: from.name }) : t("profilesSettings.loadNowHint"))
            : loadWhy}
        />

        {runningBlocked && <Banner tone="warn">{t("saves.runningSaves")}</Banner>}
      </div>
    </Modal>
  );
}

function RenameModal({ profile, onClose }: { profile: ProfileSummary | null; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const [name, setName] = useState("");
  const [seen, setSeen] = useState<string | null>(null);
  if ((profile?.id ?? null) !== seen) { setSeen(profile?.id ?? null); setName(profile?.name ?? ""); }
  const save = useMutation({
    mutationFn: async () => { const p = await api.profileGet(profile!.id); return api.profileSave({ ...p, name: name.trim() }); },
    onSuccess: (p) => { qc.setQueryData(qk.profile(p.id), p); qc.invalidateQueries({ queryKey: qk.profiles }); toast.ok(t("profilesSettings.renamed", { name: p.name })); onClose(); },
    onError: (e) => toast.error(e),
  });
  return (
    <Modal open={!!profile} onClose={onClose} title={t("profilesSettings.renameTitle", { name: profile?.name ?? "" })} width={480}
      footer={<><Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button><Button variant="primary" disabled={!name.trim() || name.trim() === profile?.name} loading={save.isPending} onClick={() => save.mutate()}>{t("profilesSettings.rename")}</Button></>}>
      <Field label={t("profilesSettings.name")} htmlFor="pf-rename">
        <TextInput id="pf-rename" data-autofocus value={name} onChange={(e) => setName(e.target.value)} onKeyDown={(e) => { if (e.key === "Enter" && name.trim()) save.mutate(); }} />
      </Field>
    </Modal>
  );
}

/** The profile's folders and notes (name, mod data, drop-in folders, notes): the dialog the mods' views open too. */
function FoldersModal({ id, onClose, onOpenIsolation }: { id: string; onClose: () => void; onOpenIsolation: () => void }) {
  const q = useProfile(id);
  const { update } = useProfileEdit(id);
  const p = q.data;
  if (!p) return null;
  return (
    <ProfileSettingsModal
      open
      onClose={onClose}
      name={p.name}
      notes={p.notes}
      dropins={dropinKinds(p)}
      dataDir={p.dataDir}
      isolatedSaves={!!p.isolatedSaves}
      onConfigureSaves={onOpenIsolation}
      onSave={(v) => { update((x) => { x.name = v.name; x.notes = v.notes; setDropins(x, v.dropins); x.dataDir = v.dataDir; }); onClose(); }}
    />
  );
}
