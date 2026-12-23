# SPDX-License-Identifier: MIT
"""The game's hit materials with a word, a name and whether they are armour, for Kiln.Combat's Data/hit-materials.tsv
(HitMaterial). A keen::MaterialFeedbackId has no name of its own; the game's data names it in two places:

- the collection's pair matrix says what is played when a blade, a blunt weapon, an arrow or a fist hits a material, and
  names that effect "hit_weapon_blade_on_<word>": <word> is what the game treats the target as;
- a material nothing hits that way (a spell's), and the four that strike, are named by their own effects
  ("hit_weapon_blade_default").

Armour means plate or chain mail, and the armoured foggers: what the game's own names call armoured. Leather is not: a
player with no chest armour carries the same default leather as one in leather."""
import collections

# the weapon materials whose pair entries name a target, by their own effects' names, in the order a tie is settled
STRIKERS = ("hit_weapon_blade_default", "hit_weapon_blunt_default", "hit_projectile_arrow_wood_default",
            "hit_weapon_unarmed_default")
NAMES = {
    "armor_flesh": "Flesh",
    "armor_leather": "Leather",
    "armor_plate": "Plate armour",
    "armor_fogger_armored": "Armoured fogger",
    "armor_fogger_armored_shield": "Armoured fogger shield",
    "player_armor_cloth": "Cloth armour",
    "player_armor_leather": "Leather armour",
    "player_armor_chainmail": "Chain mail",
    "player_armor_plate": "Plate armour",
    "skeleton_unarmored": "Bare bone",
}


def effect_names(value, into):
    """Every effect's description under `value`, up to its ':' (the material or pair it was made for)."""
    if isinstance(value, dict):
        d = value.get("description")
        if isinstance(d, str) and d:
            into[d.split(":")[0].strip()] += 1
        for v in value.values():
            effect_names(v, into)
    elif isinstance(value, list):
        for v in value:
            effect_names(v, into)


def own_word(name):
    """A material's word from its own effects' name: hit_weapon_blade_default -> weapon_blade."""
    w = name.strip().lower()
    w = w.removeprefix("test ").removeprefix("hit_")
    w = w.removesuffix("_default")
    if w.startswith("armor_player_"):
        w = "player_armor_" + w.removeprefix("armor_player_")
    return w.replace(" ", "_")


def target_word(pair_names):
    """The word of a target from the names of what hits it, in STRIKERS' order: the most common "_on_<word>"."""
    words = []
    for n in pair_names:
        if "_on_" in n:
            words.append(n.split("_on_", 1)[1].strip().lower().replace("foggerarmored", "fogger_armored"))
    if not words:
        return None
    return max(words, key=lambda w: (words.count(w), -words.index(w)))


def display(word):
    if word in NAMES:
        return NAMES[word]
    rest = word
    for prefix in ("armor_", "prop_", "terrain_", "building_", "material_", "weapon_", "tool_"):
        if rest.startswith(prefix):
            rest = rest[len(prefix):]
            break
    rest = rest.replace("_", " ").strip() or word
    return rest[0].upper() + rest[1:]


def is_armour(word):
    return "plate" in word or "chainmail" in word or word.endswith(("_armored", "_armored_shield"))


def rows(materials, pairs):
    """[(id, word, display name, armour)] sorted by (word, id). `materials`: {id: effect name Counter};
    `pairs`: {(striking id, target id): effect name Counter}. A material with no name anywhere is left out."""
    own = {i: (c.most_common(1)[0][0] if c else "") for i, c in materials.items()}
    strikers = [[i for i in sorted(own) if own[i] == name] for name in STRIKERS]
    out = []
    for i in sorted(materials):
        hits = []
        for ids in strikers:
            for a in ids:
                c = pairs.get((a, i))
                if c:
                    hits.append(c.most_common(1)[0][0])
                    break
        # a weapon's material is what strikes: its own name (weapon_blade), not what a blade on a blade is called
        word = own_word(own[i]) if own[i] in STRIKERS else target_word(hits) or (own_word(own[i]) if own[i] else None)
        if word:
            out.append((i, word, display(word), is_armour(word)))
    return sorted(out, key=lambda r: (r[1], r[0]))


def extract(kfc, types, decoder):
    """rows() of the game in `kfc`."""
    def one(value):
        c = collections.Counter()
        effect_names(value, c)
        return c

    th = types.get("keen::MaterialFeedback")["hash"]
    materials = {}
    for key in kfc.resources_of_type(th):
        v = decoder.decode(th, kfc.read(key))
        materials[v["id"]["value"]] = one(v)
    ct = types.get("keen::MaterialFeedbackCollectionResource")["hash"]
    pairs = {}
    for key in kfc.resources_of_type(ct):
        for e in decoder.decode(ct, kfc.read(key))["collisionEffectMatrixEntry"]:
            pairs[(e["materialPairId"] >> 32, e["materialPairId"] & 0xFFFFFFFF)] = one(e["effects"])
    return rows(materials, pairs)


def tsv(table, source):
    head = ("# The game's hit materials (keen::MaterialFeedbackId): id, the game's word, a name for players, armour (1/0).\n"
            f"# Made by tools/kfc: kfc.py hit-materials, from {source}.\n")
    return head + "".join(f"{i:08x}\t{w}\t{n}\t{int(a)}\n" for i, w, n, a in table)
