# SPDX-License-Identifier: MIT
"""The game's character look lists (0.2.0-dev.33.17, char-1a-look): presets, colours, voices, hair and beard styles in the
creator's order, from keen::CharacterPresetCollection (both sides have it) and the client's
FbUiBundle.characterCustomizationOptions (a keen::CharacterCustomizationResource; a dedicated server has no UI bundle). Kiln
ships this table (managed/services/Kiln.Visuals/Data/character-looks.tsv) so CharacterCatalog knows, on a server too, which
list a colour is in and the creator's number of each entry ("Skin 03", "Preset 12").

    kfc.py character-looks [-o FILE] [--build STEAM_BUILD]
    kfc.py character-parts [-o FILE] [--build STEAM_BUILD]   (char-3-parts: Data/character-parts.tsv, build_parts below)

One row per entry, tab-separated: kind, number, id, knowledge, then the kind's own columns.
  kind       preset, skin, hair, eyes, eyebrows, voice, hairstyle, beard
  number     the creator's 1-based number in its list (0: a preset the creator doesn't offer, an NPC's)
  id         8 hex digits: the presetId, colorPresetId, voicePackId (FNV-1a-32 of the voice's GUID) or ItemId
             (FNV-1a-32 of the item's GUID); a hairstyle or beard of id 0 is the creator's "None"
  knowledge  the entry's knowledgeRequirementQuery.knowledgeOrQueryId in 8 hex digits (0: always offered)
  preset     body (female|male), voice, hair, beard, hairColor, beardColor, skin, eyebrows, eyes (8 hex digits each)
  colours    swatch RRGGBB (uiDisplayColor, as the creator draws it), tint RRGGBB (color; hair: 000000), gradient GUID or -
  voice      the VoicePackResource GUID
  styles     the item's debugName (or -)
"""
import uuid

from .blob import Decoder
from .mapmarkers import fnv1a32

COLLECTION = "a1bea7fc-2122-4dd3-a471-2b815a65134b"
UI_BUNDLE = "46e14df6-fb8f-4f66-9463-e23b9e19e48e"
ZERO = "00000000-0000-0000-0000-000000000000"


def guid_id(g):
    """The game's id of a GUID reference: FNV-1a-32 of its 16 bytes as stored (.NET order); 0 for the empty GUID."""
    if not g or g == ZERO:
        return 0
    h = 0x811C9DC5
    for b in uuid.UUID(g).bytes_le:
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h


def _v(x):
    return x["value"] if isinstance(x, dict) else int(x or 0)


def _rgb(c):
    if not c:
        return "000000"
    k = float(c.get("intensity", 1.0) or 1.0)
    return "".join(f"{max(0, min(255, round(float(c[ch]) * k * 255))):02x}" for ch in ("red", "green", "blue"))


def _decode_by_guid(kfc, dec, type_name, guid):
    th = fnv1a32(type_name.encode())
    for key in kfc.resources_of_type(th):
        if str(key.guid).lower() == guid:
            return dec.decode(type_name, kfc.read(key))
    raise SystemExit(f"character-looks: no {type_name} {guid} in this game")


def build(kfc, types):
    """[(kind, number, id, knowledge, [extra columns])] in the creator's order, then NPC presets."""
    dec = Decoder(types)
    coll = _decode_by_guid(kfc, dec, "keen::CharacterPresetCollection", COLLECTION)
    ui = _decode_by_guid(kfc, dec, "keen::FbUiBundle", UI_BUNDLE)["characterCustomizationOptions"]
    rows = []
    offered = [guid_id(p["presetObject"]) for p in ui["presets"]]
    by_id = {_v(p["presetId"]): p for p in coll["presets"]}
    numbered = {pid: n for n, pid in enumerate(offered, 1)}
    for pid in offered + [_v(p["presetId"]) for p in coll["presets"] if _v(p["presetId"]) not in numbered]:
        p = by_id.get(pid)
        if p is None:
            continue
        extra = [str(p["gender"]).lower()] + [f"{_v(p[f]):08x}" for f in (
            "voicePackId", "hair", "beard", "hairColorPresetId", "beardColorPresetId", "skinColorPresetId",
            "eyeBrowColorPresetId", "eyeColorPresetId")]
        rows.append(("preset", numbered.get(pid, 0), pid, 0, extra))
    for kind, field in (("skin", "skinColors"), ("hair", "hairColors"), ("eyes", "eyeColors"), ("eyebrows", "eyeBrowColors")):
        for n, c in enumerate(ui[field], 1):
            grad = c.get("colorGradient") or ZERO
            rows.append((kind, n, _v(c["colorPresetId"]), _v(c["knowledgeRequirementQuery"]["knowledgeOrQueryId"]),
                         [_rgb(c.get("uiDisplayColor")), _rgb(c.get("color")), "-" if grad == ZERO else grad]))
    for n, v in enumerate(ui["voices"], 1):
        rows.append(("voice", n, guid_id(v["voice"]), _v(v["knowledgeRequirementQuery"]["knowledgeOrQueryId"]), [v["voice"]]))
    styles = {}
    for kind, field in (("hairstyle", "hairItems"), ("beard", "beardItems")):
        for n, s in enumerate(ui[field], 1):
            styles.setdefault(s["itemReference"], None)
            rows.append((kind, n, guid_id(s["itemReference"]), _v(s["knowledgeRequirementQuery"]["knowledgeOrQueryId"]),
                         [s["itemReference"]]))
    names = _item_names(kfc, dec, {g for g in styles if g != ZERO})
    return [(k, n, i, q, [names.get(x[0], "-")] if k in ("hairstyle", "beard") else x) for k, n, i, q, x in rows]


def _item_names(kfc, dec, guids):
    th = fnv1a32(b"keen::ItemInfo")
    out = {}
    for key in kfc.resources_of_type(th):
        g = str(key.guid).lower()
        if g in guids:
            out[g] = (dec.decode("keen::ItemInfo", kfc.read(key)).get("debugName") or "-").replace("\t", " ")
    return out


def write(rows, path, build_id="", svn=""):
    client = f"client {build_id}, " if build_id else ""
    lines = ["# kind\tnumber\tid\tknowledge\t...  (the client's CharacterPresetCollection and "
             f"FbUiBundle.characterCustomizationOptions, {client}svn={svn}; tools/kfc/kfc/characterlooks.py)"]
    for kind, n, i, q, extra in rows:
        lines.append("\t".join([kind, str(n), f"{i:08x}", f"{q:08x}", *extra]))
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    counts = {}
    for r in rows:
        counts[r[0]] = counts.get(r[0], 0) + 1
    return {"rows": len(rows), "kinds": counts, "out": str(path)}


_BODY_PART_SLOTS = (
    ("head", "BodyPart_Head"),
    ("eyebrow", "BodyPart_EyeBrow"),
    ("neck", "BodyPart_Neck"),
    ("collar", "BodyPart_Collar"),
    ("chest", "BodyPart_Chest"),
    ("waist", "BodyPart_Waist"),
    ("crotch", "BodyPart_Crotch"),
    ("upperarms", "BodyPart_UpperArms"),
    ("lowerarms", "BodyPart_LowerArms"),
    ("hands", "BodyPart_Hands"),
    ("upperlegs", "BodyPart_UpperLegs"),
    ("lowerlegs", "BodyPart_LowerLegs"),
    ("feet", "BodyPart_Feet"),
)


def build_parts(kfc, types):
    """[(part, number, id, debugName)] for non-Dummy VC_Body_* items in keen::ItemInfo (char-3-parts)."""
    dec = Decoder(types)
    th = fnv1a32(b"keen::ItemInfo")
    slot_map = {equip: part for part, equip in _BODY_PART_SLOTS}
    by_part = {part: [] for part, _ in _BODY_PART_SLOTS}
    for key in kfc.resources_of_type(th):
        item = dec.decode("keen::ItemInfo", kfc.read(key))
        dbg = (item.get("debugName") or "").replace("\t", " ")
        if not dbg.startswith("VC_Body_") or "Dummy" in dbg:
            continue
        equip = (item.get("equipment") or {}).get("slot")
        part = slot_map.get(str(equip))
        if part is not None:
            by_part[part].append((guid_id(str(key.guid)), dbg))
    rows = []
    for part, _ in _BODY_PART_SLOTS:
        ordered = sorted(by_part[part], key=lambda x: (0 if x[1].endswith("_01") else 1, x[1]))
        for n, (item_id, dbg) in enumerate(ordered, 1):
            rows.append((part, n, item_id, dbg))
    return rows


def write_parts(rows, path, build_id="", svn=""):
    client = f"client {build_id}, " if build_id else ""
    lines = ["# part\tnumber\tid\tdebugName  (game humanoid body part items from keen::ItemInfo VC_Body_*; non-Dummy; "
             f"{client}svn={svn}; tools/kfc/kfc/characterlooks.py)"]
    for part, n, i, dbg in rows:
        lines.append("\t".join([part, str(n), f"{i:08x}", dbg]))
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return {"rows": len(rows), "out": str(path)}
