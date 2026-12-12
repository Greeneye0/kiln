// The same named item definitions, legal levels and instance defaults as the save editor. Paged icon
// choices keep thousands of game assets out of the DOM. A slot can be replaced without moving its peers.
import { useMemo, useState } from "react";
import { ItemIcon } from "../../../admin/pick/icons";
import "../../../admin/admin.css";
import { useT } from "../../../i18n";
import { Button, Field, Select } from "../../../ui";
// @ts-ignore JavaScript editor.
import { itemName, newEntry } from "../../../editor/src/gamedata.js";
// @ts-ignore JavaScript editor.
import { keptRange, setItemUpgrades } from "../../../editor/kiln/levels.js";
// @ts-ignore JavaScript editor.
import { categoryWord } from "../../../editor/kiln/parts.jsx";
import { catalog, namedItem, references, slots, wornItem } from "./capture";
import type { Equipment, Inventory, Item } from "./profiles";

export function Range({ label, min, max, value, onChange }: {
  label: string; min: number; max: number; value: number; onChange: (n: number) => void;
}) {
  return <label className="kc-range">
    <span className="k-label">{label}</span>
    <input className="k-range" type="range" aria-label={label} value={value} min={min} max={max} disabled={max === min}
      style={{ backgroundSize: `${max > min ? 100 * (value - min) / (max - min) : 0}% 100%` }}
      onChange={e => onChange(e.target.valueAsNumber)} />
    <output className="k-num">{value}</output>
  </label>;
}

const equipmentTypes = ["Armour_Head", "Armour_UpperBody", "Armour_Arms", "Armour_LowerBody", "Armour_Feet"];
const types = [...equipmentTypes, ...equipmentTypes, "Armour_Ring", "Armour_Ring", "Shield", "HookShot", "Glider", "Backpack"];
const labels = ["headVanity", "chestVanity", "armsVanity", "legsVanity", "feetVanity", "head", "chest", "arms", "legs", "feet",
  "ring", "ring", "shield", "hook", "glider", "backpack"];
const referenceTypes = ["RangeWeapon", "Arrow", "Spell", "FishingBait"];
function fits(item: Item, ref: string) {
  const id = lookup.get(item.name);
  return !!id && catalog[id].slot === referenceTypes[references.indexOf(ref)];
}
const PAGE = 24;
const categories = [...new Set(Object.values(catalog).map(it => it.category)
  .filter(c => c && !["Customization", "ColorPalette"].includes(c)))].sort();
const lookup = new Map(Object.keys(catalog).map(Number).map(id => [catalog[id].debug, id]));
const nameOf = (name: string) => lookup.has(name) ? itemName(lookup.get(name)) : name;

// An inventory reference points into the concatenated records, independent of the displayed slot.
// Adjust it when inserting into main in front of the backpack, or deleting a record from either bag.
function replaceItem(inv: Inventory, bag: "main" | "extra", slot: number, item?: Item): Inventory {
  const list = [...(inv[bag] ?? [])];
  const i = list.findIndex((entry, index) => (entry.slot ?? index) === slot);
  if (i >= 0 && item) {
    list[i] = item;
    const refs = { ...inv.references };
    for (const [key, n] of Object.entries(refs)) {
      if (n === i + (bag === "main" ? 0 : inv.main.length) && !fits(item, key)) delete refs[key];
    }
    return { ...inv, [bag]: list, references: refs };
  }
  if (i < 0 && !item) return inv;
  const index = (bag === "main" ? 0 : inv.main.length) + (i < 0 ? list.length : i);
  if (item) list.push(item);
  else {
    // Positional defaults must survive a deletion in front of them.
    list.forEach((entry, i) => { if (entry.slot == null) list[i] = { ...entry, slot: i }; });
    list.splice(i, 1);
  }
  const refs = Object.fromEntries(Object.entries(inv.references ?? {}).flatMap(([key, n]) =>
    !item && n === index ? [] : [[key, n < index ? n : n + (item ? 1 : -1)]]));
  return { ...inv, [bag]: list, references: refs };
}

type Props = { level: number } & (
  { equipment: Equipment; inventory?: never; onChange: (v: Equipment) => void }
  | { inventory: Inventory; equipment?: never; onChange: (v: Inventory) => void }
);
export function ItemPicker(props: Props) {
  const t = useT();
  const { inventory: inv, equipment: gear } = props;
  const [bag, setBag] = useState<"main" | "extra">("main");
  const [slot, setSlot] = useState(gear ? 5 : 0);
  const [category, setCategory] = useState("Consumables");
  const [page, setPage] = useState(0);
  const [initial, setInitial] = useState("");
  const slotLabel = (i: number) => t(`editor.equipment.slots.${labels[i]}`) + ([10, 11].includes(i) ? ` ${i - 9}` : "");
  const itemAt = (i: number) => gear ? gear.slots[slots[i]] : inv[bag]?.find((x, n) => (x.slot ?? n) === i);
  const current = itemAt(slot);
  const currentId = current && lookup.get(current.name);
  const type = gear ? types[slot] : null;
  const choices = useMemo(() => Object.keys(catalog).map(Number).filter(id =>
    type ? catalog[id].slot === type : catalog[id].category === category)
    .map(id => ({ id, label: String(itemName(id)), ...catalog[id] }))
    .sort((a, b) => a.label.localeCompare(b.label)), [type, category, t]);
  const initials = [...new Set(choices.map(c => c.label[0]?.toUpperCase()).filter(Boolean))];
  const filtered = initial ? choices.filter(c => c.label.toUpperCase().startsWith(initial)) : choices;
  const pages = Math.ceil(filtered.length / PAGE);
  const capacity = inv ? (bag === "main" ? inv.mainPages ?? 5 : inv.backpackPages ?? 0) * 8 : 16;
  const named = current?.perks?.length ? current.perks : undefined;
  const item = current && { ...current, itemId: currentId,
    upgrades: current.upgrades ?? named?.length, maxUpgrades: current.maxUpgrades ?? named?.length };
  const range = item && keptRange(item);
  const all = inv ? [...inv.main, ...inv.extra ?? []] : [];
  const change = (next?: Item) => {
    if (props.inventory) props.onChange(replaceItem(props.inventory, bag, slot, next));
    else {
      const worn = Object.fromEntries(Object.entries(props.equipment.slots).map(([key, entry]) => [key, wornItem(entry)]));
      if (next) worn[slots[slot]] = wornItem(next);
      else delete worn[slots[slot]];
      props.onChange({ ...props.equipment, slots: worn });
    }
  };
  const restart = () => { setPage(0); setInitial(""); };
  return <div className="kc-stack">
    <div className="kc-flex">
      {inv && <Field label={t("servers.characters.bag")}>
        <Select aria-label={t("servers.characters.bag")} value={bag} options={[
          { value: "main", label: t("servers.characters.main") },
          ...(inv.backpackPages ? [{ value: "extra", label: t("editor.equipment.slots.backpack") }] : [])]}
          onChange={v => { setBag(v as typeof bag); setSlot(0); }} />
      </Field>}
      <Field label={t("servers.characters.slot")}>
        <Select aria-label={t("servers.characters.slot")} value={slot} onChange={s => { setSlot(Number(s)); restart(); }}
          options={Array.from({ length: capacity }, (_, i) => {
            const at = itemAt(i);
            return { value: String(i), label: `${gear ? slotLabel(i) : i + 1} · ${at ? nameOf(at.name) : t("servers.characters.empty")}` };
          })} />
      </Field>
      {current && <Button onClick={() => change()}>{t("servers.characters.remove")}</Button>}
    </div>
    {current && <div className="kc-stack kc-well">
      <div className="k-row"><ItemIcon name={current.name} rarity={currentId ? catalog[currentId].rarity : null} />
        <strong>{nameOf(current.name)}</strong>{current.socket?.name && <span> • {nameOf(current.socket.name)}</span>}</div>
      {currentId && catalog[currentId].maxStack > 1 && <Range label={t("servers.characters.count")} min={1}
        max={Math.max(catalog[currentId].maxStack, current.count ?? 1)} value={current.count ?? 1} onChange={count => change({ ...current, count })} />}
      {current.level != null && <Range label={t("servers.characters.gearLevel")} min={range?.lo ?? 1} max={range?.hi ?? 255}
        value={current.level} onChange={level => change({ ...current, level })} />}
      {named && <span className="k-hint">{named.join(" · ")}</span>}
      {!!item?.maxUpgrades && <Range label={t("servers.characters.upgrades")} min={0} max={item.maxUpgrades}
        value={item.upgrades ?? 0} onChange={n => {
          const result = setItemUpgrades(item, n);
          // Named perks are an ordered prefix. Beyond that list the type supplies its own perks.
          const perks = named && n <= named.length ? named.slice(0, n) : undefined;
          change({ ...current, perks, maxUpgrades: item.maxUpgrades, upgrades: result.upgrades,
            ...(result.level == null ? {} : { level: result.level }) });
        }} />}
    </div>}
    <div className="kc-flex">
      {!gear && <Select aria-label={t("servers.characters.category")} value={category}
        options={categories.map(value => ({ value, label: categoryWord(value) }))} onChange={v => { setCategory(v); restart(); }} />}
      <Select aria-label={t("servers.characters.initial")} value={initial}
        options={[{ value: "", label: t("servers.characters.anyLetter") }, ...initials]} onChange={s => { setInitial(s); setPage(0); }} />
      <Button disabled={!page} onClick={() => setPage(page - 1)} aria-label={t("servers.characters.prev")}>‹</Button>
      <span className="k-num">{page + 1} / {Math.max(1, pages)}</span>
      <Button disabled={page + 1 >= pages} onClick={() => setPage(page + 1)} aria-label={t("servers.characters.next")}>›</Button>
    </div>
    <div className="kc-catalog" key={page + category + initial + slot}>
      {filtered.slice(page * PAGE, (page + 1) * PAGE).map(it => (
        <button key={it.id} type="button" title={it.label} aria-pressed={current?.name === it.debug}
          disabled={!capacity || (!!inv && !current && all.length >= 248)}
          onClick={() => change(namedItem(newEntry(it.id, slot, 1, null, props.level)))}>
          <ItemIcon name={it.debug} category={it.category} rarity={it.rarity} />
          <span>{it.label}</span>
        </button>))}
    </div>
    {inv && all.length > 0 && <details><summary>{t("servers.characters.references")}</summary>
      <div className="kc-fields">
        {references.map(ref => <Field key={ref} label={t(`servers.characters.${ref}`)}>
          <Select aria-label={t(`servers.characters.${ref}`)} value={String(inv.references?.[ref] ?? "")}
            options={[{ value: "", label: t("servers.characters.empty") }, ...all.flatMap((it, i) =>
              i === inv.references?.[ref] || fits(it, ref) ? [{ value: String(i), label: nameOf(it.name) }] : [])]}
            onChange={s => {
              const next = { ...inv.references };
              if (!s) delete next[ref]; else next[ref] = Number(s);
              props.onChange({ ...inv, references: next });
            }} />
        </Field>)}
      </div>
    </details>}
  </div>;
}
