# SPDX-License-Identifier: MIT
"""The game VFX parameter catalog (docs/re/vfx.md 2.6): for every keen::VfxResource of the client, the user parameters it
describes (VfxUserEffectParameterDescription: name hash, DsTypeId, byte range in the 64-byte block) and its
defaultParameterData, plus the name of a template that carries it. A dedicated server has no VFX resources, so Kiln
ships this table (managed/services/Kiln.Vfx/Data/game-vfx-params.tsv) to lay out a game VFX's block on the server.

    kfc.py vfx-params [-o FILE] [--build STEAM_BUILD]

Raw reads at the offsets the game's reflection gives (no full decode: the parameter stream of a big VFX is megabytes):
keen::VfxResource.parameters, a BlobArray {i32 rel, u32 count} of keen::VfxUserEffectParameterDescription (nameHash,
typeId, dataRange {u8 start, u8 count}), and .defaultParameterData, u32[16] (0x6c, 0x74 and 12 bytes on game data
1321983). A layout that no longer has those fields stops the tool rather than read the wrong bytes.

The header says the game data build the catalog was read from, "svn=<n>" (the first part of the .kfc version):
Kiln.Vfx uses the catalog only in a game of that data build (VfxLayouts.Unusable). After a game update, run this again;
when its rows come out the same, "svn=<old>,<new>" in the header keeps the catalog for both.
"""
import struct
from functools import reduce

from .adding import sum  # match Python 3.14 float rounding across 3.10+

# Names the game hashes for its parameters. A hash with no name here stays a hash ("#1a2b3c4d"); the server takes
# either. Recovered by hashing: docs/re/vfx.md 2.6 lists the common ones.
NAMES = """
color color2 color3 colour tint tintColor emissiveColor glowColor fireColor smokeColor lightColor particleColor baseColor
radius radius2 innerRadius outerRadius duration speed count lifetime targetPosition targetPos target distance length height
direction brightness size scale alpha spawnRate rate intensity strength amount width depth angle rotation offset position
startPosition endPosition sourcePosition velocity force progress fade fadeIn fadeOut delay time timer value factor
emissive emission light lightIntensity lightRadius range maxDistance minDistance mesh model joint jointCollection
seed random level percentage charge chargeLevel power density opacity thickness spread gravity drag noise frequency
amplitude turbulence volume area areaSize boxSize boxExtents extents halfSize sizeX sizeY sizeZ positionOffset
directionVector normal up forward right impactNormal impactPosition hitPosition hitNormal origin beamLength beamEnd
beamStart endPoint startPoint target_position target_distance num numParticles particleCount spawnCount emitterCount
minSize maxSize minSpeed maxSpeed minLifetime maxLifetime sizeMultiplier speedMultiplier countMultiplier
lifetimeMultiplier colorMultiplier alphaMultiplier scaleMultiplier radiusMultiplier
aura_active_extents bounding_box debris_ice debris_leaves debug_draw decal_alpha decal_enabled decal_index decal_lifetime
decal_normal_fade decal_scale decay_time emitter_mesh enable_ring_shape enabled fire_brightness fire_color fire_fog_enabled
fire_smoke_lifetime fog_color_emission fog_density fog_shape_box fuel_percentage hookshot_level joint_collection lerp_speed
light_color light_enabled light_intensity light_position_offset light_radius loops loot_static noise_frequency noise_speed
noise_strength overlay_enabled position_offset roll rotation_offset smoke_enabled snow_amount source_position spawnMultiplier
velocityConeAngle velocityConeDirection velocityConeRadius waterDepth modelIndex dimension spawnProbability
""".split()

# Names recovered by a dictionary search over the catalog's unnamed hashes (0.2.0-dev.32.37): words from the game's own strings
# and its parameter names, joined snake_case, camelCase or PascalCase up to three deep, with a/b/c and digit suffixes. A
# search that wide also finds nonsense preimages (any 32-bit hash has some), so a name is kept only when its type fits the
# parameter's (a colour for a gradient, a bool for "enabled") and the VFX that use it fit its words (spell_charge_duration
# only on the casting VFX, zone_radius_* only on zones). Every preimage writes the same bytes: a name here only makes the
# parameter readable. The rest stay "#hash".
RECOVERED = """
color_gradient_a color_gradient_b color_gradient_c flame_gradient_a flame_gradient_b flame_gradient_c
joint_collection_b joint_collection_c pivot_offset spell_charge_duration zone_radius_alpha zone_radius_enabled
fog_density_falloff fog_absorption isWaterHit shockwaveEnabled debris_crystals data_animation_id building_trigger_type_is_box
""".split()

# A parameter's DsTypeId is FNV-1a of "VfxEffectParameter<Type>" (as kiln-manage's catalog reads them,
# crates/kiln-manage/src/catalog/extract.rs). Kiln.Vfx's VfxParameterType has the first twelve; the vector forms of
# int, uint and bool (a few dozen uses in all) are written as "#typeid" so the C# side keeps them as Unknown.
_TYPE_NAMES = {"Float": "float", "Float2": "float2", "Float3": "float3", "Float4": "float4", "Color": "color", "Int": "int",
               "Uint": "uint", "Bool": "bool", "Quaternion": "quaternion", "Model": "model", "Mesh": "mesh",
               "JointCollection": "joint-collection"}


def fnv1a(s):
    return reduce(lambda h, b: ((h ^ b) * 0x01000193) & 0xFFFFFFFF, s.encode(), 0x811C9DC5)


TYPES = {fnv1a("VfxEffectParameter" + k): v for k, v in _TYPE_NAMES.items()}

# The offsets of game data 1321983; layout() checks them against the running reflection and takes its numbers.
DESC_OFF, DEFAULTS_OFF, DESC_SIZE = 0x6C, 0x74, 12
STATES_OFF, STATE_SIZE, MEMBER_SIZE = 0x1C, 12, 20  # stateInfos BlobArray<VfxParticleStateBufferInfo {members BlobArray<VfxBufferMember {name, ...}>}>


def layout(types):
    """Sets DESC_OFF, DEFAULTS_OFF, DESC_SIZE and STATES_OFF from the reflection of keen::VfxResource and
    keen::VfxUserEffectParameterDescription; raises when a field the reads need is gone or moved inside a description."""
    global DESC_OFF, DEFAULTS_OFF, DESC_SIZE, STATES_OFF
    res = types.get("keen::VfxResource")
    desc = types.get("keen::VfxUserEffectParameterDescription")
    if not res or not desc:
        raise SystemExit("vfx-params: the reflection has no keen::VfxResource or keen::VfxUserEffectParameterDescription")
    rf = {f["name"]: f for f in types.all_fields(res)}
    df = {f["name"]: f["offset"] for f in types.all_fields(desc)}
    need = {"parameters": "BlobArray<keen::VfxUserEffectParameterDescription>", "defaultParameterData": "VfxUserEffectParameterDataBlock",
            "stateInfos": "BlobArray<keen::VfxParticleStateBufferInfo>"}
    for name, ty in need.items():
        if name not in rf or ty not in rf[name]["type"]:
            raise SystemExit(f"vfx-params: keen::VfxResource.{name} is not a {ty} on this build: read the layout again (docs/re/vfx.md 2.6)")
    if (df.get("nameHash"), df.get("typeId"), df.get("dataRange")) != (0, 4, 8):
        raise SystemExit(f"vfx-params: keen::VfxUserEffectParameterDescription moved its fields on this build: {df}")
    DESC_OFF, DEFAULTS_OFF, STATES_OFF = rf["parameters"]["offset"], rf["defaultParameterData"]["offset"], rf["stateInfos"]["offset"]
    DESC_SIZE = desc["size"]


def parse(raw):
    """(descriptions [(hash, type, start, count)], defaults [16 u32]) of one VfxResource's bytes."""
    rel, n = struct.unpack_from("<iI", raw, DESC_OFF)
    at = DESC_OFF + rel
    descs = []
    for i in range(n):
        h, t, start, count = struct.unpack_from("<IIBB", raw, at + i * DESC_SIZE)
        descs.append((h, t, start, count))
    defaults = list(struct.unpack_from("<16I", raw, DEFAULTS_OFF))
    return descs, defaults


def state_names(raw):
    """The names of a VfxResource's particle state members: the parameters a VFX passes on to its particles are often
    named the same, so they recover names the hash alone hides (kiln-manage does the same)."""
    out = set()
    rel, n = struct.unpack_from("<iI", raw, STATES_OFF)
    base = STATES_OFF + rel
    for i in range(min(n, 256)):
        at = base + i * STATE_SIZE
        mrel, mn = struct.unpack_from("<iI", raw, at)
        mbase = at + mrel
        for j in range(min(mn, 256)):
            m = mbase + j * MEMBER_SIZE
            srel, slen = struct.unpack_from("<iI", raw, m)
            if 0 < slen < 64:
                out.add(raw[m + srel:m + srel + slen].decode("utf-8", "replace"))
    return out


def carriers(kfc, types, vfx_guids):
    """VFX GUID -> the shortest-named template whose bytes hold it (VfxComponentResource.vfx and the like)."""
    from .cli import blob_string_at
    th = types.get("keen::ecs::TemplateResource")
    name_off = next(f["offset"] for f in types.all_fields(th) if f["name"] == "name")
    want = {bytes(g): g for g in vfx_guids}
    found = {}
    for key in kfc.resources_of_type(th["hash"]):
        data = kfc.read(key)
        hits = {data[i:i + 16] for i in range(0, len(data) - 15, 4)} & want.keys()
        if not hits:
            continue
        name = blob_string_at(data, name_off)
        for g in hits:
            old = found.get(g)
            if old is None or (len(name), name) < (len(old), old):
                found[g] = name
    return found


def build(kfc, types):
    layout(types)
    th = types.get("keen::VfxResource")["hash"]
    rows = {}
    found = set()
    for key in kfc.resources_of_type(th):
        raw = kfc.read(key)
        descs, defaults = parse(raw)
        if descs:
            rows[key[0]] = (key.guid, descs, defaults)
            found |= state_names(raw)
    names = carriers(kfc, types, rows.keys())
    return [(guid, names.get(g, ""), descs, defaults) for g, (guid, descs, defaults) in sorted(rows.items(), key=lambda r: r[1][0])], found


def write(rows, path, build_id="", extra_names=(), svn=""):
    """The catalog. `svn` is the game data build (kfc.version's first part): without one Kiln.Vfx never uses the catalog in a game."""
    by_hash = {fnv1a(n): n for n in list(extra_names) + NAMES + RECOVERED}
    client = f"client {build_id}, " if build_id else ""
    lines = ["# guid\tcarrier template\tdefaults (16 hex words)\tparameters: name-or-#hash:type-or-#typeid:start:count, ..."
             f"  (the client's keen::VfxResource data, {client}svn={svn}; tools/kfc/kfc/vfxparams.py)"]
    for guid, carrier, descs, defaults in rows:
        ps = ",".join(f"{by_hash.get(h, f'#{h:08x}')}:{TYPES.get(t, f'#{t:08x}')}:{s}:{c}" for h, t, s, c in descs)
        lines.append(f"{guid}\t{carrier}\t{''.join(f'{w:08x}' for w in defaults)}\t{ps}")
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    named = sum(1 for _, _, ds, _ in rows for h, *_ in ds if h in by_hash)
    total = sum(len(ds) for _, _, ds, _ in rows)
    return {"vfx": len(rows), "parameters": total, "named": named, "carried": sum(1 for r in rows if r[1]), "out": str(path)}
