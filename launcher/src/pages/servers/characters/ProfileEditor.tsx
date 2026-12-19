import { useQuery } from "@tanstack/react-query";
import { callAdmin } from "../../../api/admin";
import { useEffect, useRef, useState } from "react";
import { useT } from "../../../i18n";
import { Banner, Button, Modal, Segmented, Select, Toggle, errorText } from "../../../ui";
// @ts-ignore Existing JavaScript editor.
import Skills from "../../../editor/kiln/Skills.jsx";
// @ts-ignore Existing JavaScript editor.
import { VANILLA_LEVEL_CAP } from "../../../editor/kiln/character-level.js";
// @ts-ignore Existing JavaScript editor.
import { checkTree } from "../../../editor/src/treecheck.js";
// @ts-ignore Existing JavaScript editor.
import { ProfileLook, ProfileLookSummary } from "../../../editor/kiln/Appearance.jsx";
import skillPoints from "../../../editor/data/skill-points.json";
import "../../../editor/kiln/editor.css";
import capacities from "../../../editor/data/backpack-capacities.json";
import { skillId, skillName, type Draft } from "./capture";
import { ItemPicker, Range } from "./ItemPicker";
import { appearanceEmpty, parts, type Mod, type Part, type Profile, type Rule, type Rules, type Target, type Values } from "./profiles";

type Mode = Rule | "set";
const seed: Partial<Values> = {
  level: { level: 1, xp: 0 }, skills: { nodes: [] }, inventory: { main: [], mainPages: 5, extra: [], backpackPages: 0 },
  equipment: { slots: {} }, modData: {}, spawn: { kind: "start" },
  // a look of the creator's names needs no capture: it applies over the joining player's own
  appearance: {},
};

function startingValues(rules: Rules) {
  const values = { ...seed };
  for (const part of parts) {
    const rule = rules[part];
    if (typeof rule === "object") Object.assign(values, { [part]: rule.set });
  }
  return values;
}

export function ProfileEditor({ target, levelCap, skillPointsPerLevel, draft, mods, busy, onClose, onSave }: {
  target: Target; levelCap?: number | null; skillPointsPerLevel?: number | null; draft: Draft; mods: Mod[]; busy: boolean; onClose: () => void; onSave: (profile: Profile) => Promise<void>;
}) {
  const t = useT();
  const [values, setValues] = useState(() => startingValues(draft.profile.parts));
  const [modes, setModes] = useState<Record<Part, Mode>>(() => Object.fromEntries(parts.map(p => {
    const rule = draft.profile.parts[p];
    return [p, typeof rule === "string" ? rule : "set"];
  })) as Record<Part, Mode>);
  const [active, setActive] = useState<Part>("level");
  const [error, setError] = useState("");
  const [reviewed, setReviewed] = useState(false);
  // the look gets the dialog's whole body (the character's view and the creator's tabs); Escape goes back to the parts
  const [lookOpen, setLookOpen] = useState(false);
  const update = (changes: Partial<Values>) => { setValues({ ...values, ...changes }); setError(""); };
  const missing = parts.filter(p => modes[p] === "set" && (!values[p] || (p === "appearance" && appearanceEmpty(values.appearance!))));
  const level = modes.level === "set" ? values.level!.level : 1;
  // A different local game install can have unrelated balance mods. Use the vanilla
  // slider range offline, retaining higher levels already stored in a custom profile.
  const originalLevel = draft.profile.parts.level;
  const cap = levelCap && levelCap > 0 ? levelCap : Math.max(VANILLA_LEVEL_CAP,
    typeof originalLevel === "object" ? originalLevel.set.level : 1);
  const knownBudget = modes.level !== "keep" && modes.quests === "reset" && modes.knowledge === "reset";
  const perLevel = target.live ? skillPointsPerLevel : skillPoints.perLevel;
  const budget = knownBudget && perLevel != null ? (level - 1) * perLevel : null;
  const skillModel = { path: "profile", level, knowledge: [],
    skills: values.skills!.nodes.map(node => ({ id: skillId(node.name), level: node.level ?? 1 })) };
  const unknownSkills = skillModel.skills.some(node => !node.id);
  const badTree = modes.skills === "set" && !unknownSkills && checkTree(skillModel, target.live || level === 1 ? budget : null).problems.length > 0;
  const limit = useQuery({
    queryKey: ["character-profile-level", target.id, level], enabled: target.live && modes.level === "set" && !!levelCap,
    queryFn: () => callAdmin<{ maxXp: number }>(target.id, "character_profile_level", { level }), retry: false, gcTime: 0,
  });
  const xp = values.level!.xp ?? 0;
  const badLevel = modes.level === "set" && ((!!levelCap && level > levelCap) || (limit.data && xp > limit.data.maxXp));
  const pack = modes.equipment === "set" ? values.equipment!.slots.Backpack : null;
  const size = pack && (capacities as Record<string, number>)[pack.name];
  const bag = values.inventory!;
  const originalGear = draft.profile.parts.equipment;
  const originalPack = typeof originalGear === "object" ? originalGear.set.slots.Backpack : null;
  // Preserve actual page counts from modded saves. Only resize after changing the pack.
  const unchanged = modes.equipment === (typeof originalGear === "object" ? "set" : originalGear)
    && pack?.name === originalPack?.name && bag.backpackPages != null;
  const pages = unchanged || modes.equipment === "keep" || (pack && size == null)
    ? bag.backpackPages ?? 0 : Math.ceil((size || 0) / 8);
  const overflow = modes.inventory === "set" && bag.extra?.some((item, i) => (item.slot ?? i) >= pages * 8);
  const save = async () => {
    const rules = Object.fromEntries(parts.map(p => [p, modes[p] === "set"
      ? { set: p === "inventory" ? { ...bag, backpackPages: pages } : values[p] } : modes[p]])) as Rules;
    // A captured point balance is a consistency check on that exact build. When a dependency
    // changes, let the server recompute it from the selected skill tree, level and knowledge.
    if (typeof rules.skills === "object" && ["level", "knowledge", "quests"].some(p =>
      JSON.stringify(rules[p as Part]) !== JSON.stringify(draft.profile.parts[p as Part])))
      rules.skills = { set: { nodes: rules.skills.set.nodes } };
    try { await onSave({ ...draft.profile, parts: rules }); }
    catch (e) { setError(errorText(e)); }
  };
  const choices = (["keep", "reset", "set"] as const).map(id => ({ id, label: t(`servers.characters.${id}`) }));
  const panel = () => {
    if (modes[active] !== "set") return <p className="k-hint">{t(`servers.characters.${modes[active]}Hint`)}</p>;
    if (!values[active]) return <Banner tone="warn" title={t("servers.characters.needCapture")} />;
    switch (active) {
      case "level":
        return <>
          <Range label={t("servers.characters.level")} min={1} max={cap} value={level}
            onChange={n => update({ level: { level: n, xp: 0 } })} />
          {limit.data ? <Range label={t("editor.equipment.xp")} min={0} max={limit.data.maxXp} value={xp}
            onChange={xp => update({ level: { level, xp } })} />
            : <span className="k-hint">{t("servers.characters.xpOffline", { xp })}</span>}
          {limit.error && <Banner tone="warn" title={errorText(limit.error)} />}
          {xp > 0 && <Button onClick={() => update({ level: { level, xp: 0 } })}>{t("servers.characters.zeroXp")}</Button>}
        </>;
      case "inventory":
        return <ItemPicker level={level} inventory={{ ...bag, backpackPages: pages }} onChange={inventory => update({ inventory })} />;
      case "equipment":
        return <ItemPicker level={level} equipment={values.equipment!} onChange={equipment => update({ equipment })} />;
      case "skills": {
        if (unknownSkills) return <Banner tone="warn" title={t("servers.characters.unknownNodes")} />;
        return <>
          <span className="k-hint">{t(budget == null ? "servers.characters.points" : target.live
            ? "servers.characters.serverPoints" : "servers.characters.vanillaPoints", { n: perLevel ?? 0 })}</span>
          <div className="kc-skills ke">
            <Skills model={skillModel} profileBudget={budget}
              setModel={(m: { skills: { id: number; level: number }[] }) =>
                update({ skills: { nodes: m.skills.filter(s => s.level > 0).map(s => ({ name: skillName(s.id), level: s.level })) } })} />
          </div>
        </>;
      }
      case "modData": {
        const map = values.modData!;
        const ids = [...new Set([...Object.keys(map), ...mods.map(m => m.id)])];
        return <>
          <span className="k-hint">{t("servers.characters.modsHint")}</span>
          {ids.map(id => {
            const entry = map[id];
            const captured = draft.profile.parts.modData;
            const original = typeof captured === "object" && captured.set[id];
            const name = mods.find(m => m.id === id)?.name || id;
            return <div className="kc-part" key={id}><span>{name}</span>
              <Select aria-label={name} value={typeof entry === "object" ? "set" : entry ?? "reset"}
                options={choices.filter(c => c.id !== "set" || typeof original === "object").map(c => ({ value: c.id, label: c.label }))}
                onChange={v => update({ modData: { ...map, [id]: v === "set" && typeof original === "object" ? original : v as Rule } })} />
            </div>;
          })}
        </>;
      }
      case "spawn": {
        const original = draft.profile.parts.spawn;
        const spawn = typeof original === "object" ? original.set : null;
        return <Select aria-label={t("servers.characters.spawn")} value={values.spawn!.kind}
          options={[{ value: "start", label: t("servers.characters.start") },
            ...(spawn && spawn.kind !== "start" ? [{ value: spawn.kind, label: t("servers.characters.savedSpot", spawn) }] : [])]}
          onChange={kind => update({ spawn: kind === "start" ? { kind } : spawn! })} />;
      }
      case "quests":
      case "knowledge": {
        const value = values[active]!;
        const names = [...Object.keys(value.values), ...Object.keys(value.records ?? {})];
        return <>
          <span>{t("servers.characters.capturedEntries", { n: names.length })}</span>
          <ul className="kc-names">{names.map(name => <li key={name}>{name}</li>)}</ul>
        </>;
      }
      case "appearance":
        return <ProfileLookSummary value={values.appearance} disabled={busy} onEdit={() => setLookOpen(true)} />;
      case "buffs":
        return <span className="k-hint">{t("servers.characters.capturedPart")}</span>;
    }
  };
  const look = lookOpen && modes.appearance === "set" && !!values.appearance;
  // focus follows the swap: into the look editor's chosen tab, and back to "Edit look" (the button that opened it)
  const wasOpen = useRef(false);
  useEffect(() => {
    if (look === wasOpen.current) return;
    wasOpen.current = look;
    requestAnimationFrame(() => {
      const target = look ? document.querySelector<HTMLElement>(".kc-look-full [role=tab][aria-selected=true]")
        : document.querySelector<HTMLElement>("[data-testid=profile-look-summary] [data-autofocus]");
      target?.focus();
    });
  }, [look]);
  return <Modal open title={t("servers.characters.editTitle", { name: draft.profile.displayName, revision: draft.profile.revision })}
    onClose={look ? () => setLookOpen(false) : onClose} locked={busy} width={look ? 1280 : 1080} footer={look
      ? <Button variant="primary" onClick={() => setLookOpen(false)} disabled={busy}>{t("servers.characters.lookDone")}</Button>
      : <>
      <Button onClick={onClose} disabled={busy}>{t("servers.characters.cancel")}</Button>
      <Button variant="primary" loading={busy} disabled={!!missing.length || !!overflow || !!badLevel || badTree || limit.isFetching || (!!draft.warnings && !reviewed)} onClick={save}>
        {t("servers.characters.upload")}
      </Button>
    </>}>
    {look ? <div className="kc-look-full">
      <button type="button" className="k-link kc-look-back" onClick={() => setLookOpen(false)}><span aria-hidden="true">‹ </span>{t("servers.characters.lookBack")}</button>
      <ProfileLook value={values.appearance} mods={mods} disabled={busy}
        onChange={(appearance: Values["appearance"]) => update({ appearance })} />
    </div> : <div className="kc-stack">
      {draft.from && <strong>{t("servers.characters.capturedFrom", { name: draft.from })}</strong>}
      {draft.warnings && <div className="kc-stack kc-well">
        <strong>{t("servers.characters.unavailable")}</strong>
        {Object.entries(draft.warnings).map(([part, text]) => <span className="k-hint" key={part}>
          <b>{t(`servers.characters.${part}`)}</b> · {text}
        </span>)}
        <Toggle label={t("servers.characters.reviewed")} checked={reviewed} onChange={setReviewed} />
      </div>}
      <div className="kc-editor">
        <div>
          {parts.map(part => <div key={part} className={`kc-part ${part === active ? "kc-active" : ""}`}>
            <button type="button" className="kc-part-name" aria-pressed={part === active} onClick={() => setActive(part)}>
              {t(`servers.characters.${part}`)}{missing.includes(part) && " *"}
            </button>
            <Segmented<Mode> aria-label={t(`servers.characters.${part}`)} value={modes[part]} options={choices}
              onChange={mode => { setActive(part); setModes({ ...modes, [part]: mode }); setError(""); }} />
          </div>)}
        </div>
        <div className="kc-stack kc-well" key={active}>
          <strong>{t(`servers.characters.${active}`)}</strong>
          {panel()}
        </div>
      </div>
      {missing.length > 0 && <div className="k-error-text">{t("servers.characters.missing", { names: missing.map(p => t(`servers.characters.${p}`)).join(", ") })}</div>}
      {badTree && <div className="k-error-text" role="alert">{t("servers.characters.badTree")}</div>}
      {badLevel && <div className="k-error-text">{t("servers.characters.badLevel")}</div>}
      {overflow && <div className="k-error-text">{t("servers.characters.overflow")}</div>}
      {error && <Banner tone="warn" title={error} />}
    </div>}
  </Modal>;
}
