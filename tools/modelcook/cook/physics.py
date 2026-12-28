# SPDX-License-Identifier: MIT
"""Physics format 1: the cloth and bone chains a mod asks the cook to write into its models (docs/kiln/modding/models.md#physics).

One input, one tree. A mod writes `assets/physics.json`, or gives a body block `cloth` and `chains` (Kiln.Blocks'
ModelClothBlock and ModelChainBlock, the same fields in blocks/*.json): both become this module's tree before the cook
reads a single vertex, and a model that both name is refused rather than one of them chosen.

    { "format": 1,
      "models": {
        "models/banner.gltf": {
          "cloth":  [ { "mesh": 0, "primitive": 0, "particleIds": [0, 1, 2, 3], "pin": [1, 1, 0, 0], "massKg": 0.3,
                        "colliders": [ { "type": "sphere", "x": 0, "y": 0.5, "z": 0.2, "radius": 0.1 } ] } ],
          "chains": [ { "rootJoint": "pendant_0", "tipJoint": "pendant_2" } ] } } }

- A model's key is its glTF file's path in the mod (forward slashes, no "." or ".." parts).
- A cloth entry picks a glTF mesh and one of its primitives by index, as the file numbers them.
- `particleIds`: one integer per POSITION element of that primitive. Equal ids weld the copies a UV or normal seam made
  (they must sit within 1e-6 m of each other and carry the same skin), and the first time an id appears gives its
  particle's place: particles are numbered densely in that order. Without it every vertex is its own particle.
- `pin`: one value in [0, 1] per particle (in that dense order). 1 holds the particle on the model (it moves with its
  joint, or stays put on an unskinned model); 0 lets it hang; values between make it heavier and limit its motion.
  Every connected piece of cloth needs a particle with pin 1.
- `massKg`: the whole cloth's mass, spread over the particles by the area around each.
- `colliders`: spheres and capsules the cloth does not pass through, in the model's bind pose, metres, glTF axes; on
  one named joint (`joint`) or rigid. The colliders of all cloth entries of a model are the model's one list. Above
  32 spheres (a capsule counts as two) the game uses none of them: the cook warns.
- A chain runs from `rootJoint` (the first joint that swings: its parent stays animated) to `tipJoint` along the
  skeleton, 2 to 8 joints, no branches.
- A chain's `colliders` (since 0.2.0-dev.33.28): spheres the chain does not pass through, written like a cloth's.
  Above 4 per chain the game uses none of them: the cook warns. It reads no capsules.
- A chain's `gravityScale`, `angleLimit`, `reach` and `inertia` (since 0.2.0-dev.33.34) set what the cook otherwise
  leaves at the values of CONFIG (cook/chains.py). A chain that gives none of them is written and hashed as before.
- A chain's `wind` (since 0.2.0-dev.33.42): how much of the game's breeze moves it. 0 is the same as none given.

Everything else of the game's cloth and chain tuning is fixed in v1 (models.md#physics lists it). What this format cannot say
(sleeves, simulated morph targets, per-vertex stiffness, a second cloth LOD) is refused where it would be asked for.
Each refusal starts with the field path, so an author finds the value: `assets/physics.json: models["x.gltf"].cloth[0].pin[3]: ...`.
"""
import hashlib
import json
import math
import struct
from dataclasses import dataclass, field
from pathlib import PurePosixPath

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+

FORMAT = 1
FILE = "assets/physics.json"

# Known-to-work ranges (docs/kiln/modding/models.md#physics): values outside these warn, never refuse, as long as the format can hold them.
MASS_KG = (0.001, 100.0)
GRAVITY = (0.0, 50.0)
CLOTH_DAMPING = (0.0, 0.99)
CLOTH_STIFFNESS_OPEN_LOW = (0.0, 1.0)  # (0, 1]
COLLIDER_RADIUS_OPEN_LOW = (0.0, 8.0)  # (0, 8] metres
CHAIN_DAMPING = (0.0, 0.99)
CHAIN_STIFFNESS = (1.0, 1_000_000.0)
CHAIN_BEND = (0.0, 1_000_000.0)
CHAIN_RADIUS = (0.0, 1.0)
CHAIN_WIND = (0.0, 10.0)

FLT_MAX = 3.4028234663852886e38  # keen::float32 field width
MAX_PARTICLE_RADIUS_M = 65.535  # ChainConfig2.particleRadius is u16 millimetres (max 65535 mm)

CLOTH_DEFAULTS = {"massKg": 1.0, "gravity": 9.81, "damping": 0.4, "stiffness": 0.8}
CHAIN_DEFAULTS = {"particleMassKg": 1.0, "damping": 0.01, "stiffness": 10000.0, "bendStiffness": 5.0, "particleRadius": 0.0}

# Hard writer bounds: field widths of the cooked containers (docs/re/models.md section 9), not what the game's own models reach.
MAX_CLOTH_MESHES = 255  # RenderModelMesh.clothMeshIndex is a u8, 0 meaning "not cloth"
MAX_PARTICLES = 65535  # skinnedVertexIndices and renderSimulationVertexIndices are u16
MAX_RENDER_VERTICES = 65535
MAX_PHASES = 65535  # the runtime's phase indices are u16
MAX_COLLIDERS = 255  # a collider instance's sphereIndices and capsuleIndices are u8
MAX_COLLIDER_SPHERES = 32  # spheres + 2 x capsules; above it the client uses none of them (client 0xe7360): said, not refused
MAX_ID = 2**31 - 1  # Kiln.Blocks' ModelClothBlock.ParticleIds are ints
CHAIN_JOINTS = (2, 8)  # both setup paths build fixed 8-particle storage; more overruns it (client 0xe7e30)
MAX_CHAIN_SPHERES = 4  # a chain with more gets none of them (client 0xee3d3): said, not refused. Capsules are never uploaded
MAX_GRAVITY_SCALE = 2.55  # ChainConfig2.gravityScale is a u8 of hundredths
MAX_INERTIA = 2.0  # ChainConfig2.linearInertia* is a u16 reading 0 to 2
REACH_LINKS = 7  # ChainConfig2.motionRadius has one place per joint after the root
WELD_M = 1e-6  # welded seam copies agree in bind position within this
MIN_AREA = 1e-12  # m^2: a triangle at or below it is degenerate (the fabric's rule)

CLOTH = "modelcook.cloth"
CHAINS = "modelcook.chains2"


class PhysicsError(Exception):
    """Bad physics input. The message starts with the field path."""


@dataclass(frozen=True)
class Sphere:
    x: float
    y: float
    z: float
    radius: float
    joint: str | None = None

    def to_json(self):
        return {"type": "sphere", "x": self.x, "y": self.y, "z": self.z, "radius": self.radius, "joint": self.joint}


@dataclass(frozen=True)
class Capsule:
    a: Sphere
    b: Sphere

    @property
    def joint(self):
        return self.a.joint

    def to_json(self):
        return {"type": "capsule", "a": _sphere_fields(self.a), "b": _sphere_fields(self.b)}


def _sphere_fields(s):
    return {"x": s.x, "y": s.y, "z": s.z, "radius": s.radius, "joint": s.joint}


@dataclass(frozen=True)
class Cloth:
    mesh: int
    primitive: int
    pin: tuple
    particle_ids: tuple | None = None
    mass_kg: float = CLOTH_DEFAULTS["massKg"]
    gravity: float = CLOTH_DEFAULTS["gravity"]
    damping: float = CLOTH_DEFAULTS["damping"]
    stiffness: float = CLOTH_DEFAULTS["stiffness"]
    colliders: tuple = ()
    where: str = field(default="", compare=False)

    def to_json(self):
        return {"mesh": self.mesh, "primitive": self.primitive, "particleIds": list(self.particle_ids) if self.particle_ids is not None else None,
                "pin": list(self.pin), "massKg": self.mass_kg, "gravity": self.gravity, "damping": self.damping, "stiffness": self.stiffness,
                "colliders": [c.to_json() for c in self.colliders]}


@dataclass(frozen=True)
class Chain:
    root_joint: str
    tip_joint: str
    particle_mass_kg: float = CHAIN_DEFAULTS["particleMassKg"]
    damping: float = CHAIN_DEFAULTS["damping"]
    stiffness: float = CHAIN_DEFAULTS["stiffness"]
    bend_stiffness: float = CHAIN_DEFAULTS["bendStiffness"]
    particle_radius: float = CHAIN_DEFAULTS["particleRadius"]
    colliders: tuple = ()
    where: str = field(default="", compare=False)
    gravity_scale: float | None = None  # these four: None = not given, the game's usual value (cook/chains.py CONFIG)
    angle_limit: float | None = None
    reach: tuple | None = None
    inertia: float | None = None
    wind: float | None = None  # None: no wind (a given 0 is read as None)
    from_set: bool = field(default=False, compare=False)  # a bone set's swing line: written only into models with weight on it

    def tuning(self):
        """[(field, value)] of the optional fields that are given, in the order the spec hash writes them."""
        given = (("gravityScale", self.gravity_scale), ("angleLimit", self.angle_limit),
                 ("reach", None if self.reach is None else list(self.reach)), ("inertia", self.inertia), ("wind", self.wind))
        return [(k, v) for k, v in given if v is not None]

    def to_json(self):
        out = {"rootJoint": self.root_joint, "tipJoint": self.tip_joint, "particleMassKg": self.particle_mass_kg, "damping": self.damping,
               "stiffness": self.stiffness, "bendStiffness": self.bend_stiffness, "particleRadius": self.particle_radius}
        if self.colliders:  # left out when there are none, as before there were any
            out["colliders"] = [c.to_json() for c in self.colliders]
        out.update(self.tuning())  # and these, the same way
        return out


@dataclass(frozen=True)
class ModelPhysics:
    """What one model asks for. `source` names where it was declared (a file, or a block)."""
    model: str
    cloth: tuple = ()
    chains: tuple = ()
    source: str = field(default=FILE, compare=False)
    where: str = field(default="", compare=False)

    def features(self):
        """The cook features this model needs (cook/features.py)."""
        return ([CLOTH] if self.cloth else []) + ([CHAINS] if self.chains else [])

    def colliders(self):
        """The model's one collider list: every cloth entry's, in order, each once."""
        out = []
        for c in self.cloth:
            for x in c.colliders:
                if x not in out:
                    out.append(x)
        return tuple(out)

    def to_json(self):
        return {"cloth": [c.to_json() for c in self.cloth], "chains": [c.to_json() for c in self.chains]}


@dataclass
class Physics:
    """The tree: {model path: ModelPhysics}."""
    models: dict = field(default_factory=dict)

    def get(self, model):
        return self.models.get(model)

    def to_json(self):
        return {"format": FORMAT, "models": {k: self.models[k].to_json() for k in sorted(self.models)}}


# ------------------------------------------------------------------------------------------------- reading ----

def _at(where, key):
    return f"{where}[{key}]" if isinstance(key, int) else f"{where}.{key}" if where else key


def _refuse(message):
    raise PhysicsError(message)


def _strict_pairs(where):
    def hook(pairs):
        out = {}
        for k, v in pairs:
            if k in out:
                raise PhysicsError(f"{where}: the key {k!r} appears twice in one object")
            out[k] = v
        return out
    return hook


def loads(text, source=FILE):
    """Physics from the text of a physics.json. Duplicate keys and NaN/Infinity are refused, as the C# reader does."""
    try:
        doc = json.loads(text, object_pairs_hook=_strict_pairs(source), parse_constant=lambda c: _refuse(f"{source}: {c} is not a JSON number"))
    except ValueError as e:
        if isinstance(e, PhysicsError):
            raise
        raise PhysicsError(f"{source}: not JSON ({e})") from e
    except RecursionError as e:
        raise PhysicsError(f"{source}: nested too deep to read") from e
    return parse(doc, source)


def load(path, source=FILE):
    try:
        with open(path, encoding="utf-8") as f:
            text = f.read()
    except UnicodeDecodeError as e:
        raise PhysicsError(f"{source}: not UTF-8 text ({e})") from e
    except OSError as e:
        raise PhysicsError(f"{source}: cannot be read ({e.strerror or e})") from e
    return loads(text, source)


def _keys(v, where, allowed, required=()):
    if not isinstance(v, dict):
        raise PhysicsError(f"{where}: expected an object")
    bad = [k for k in v if k not in allowed]
    if bad:
        raise PhysicsError(f"{_at(where, bad[0])}: not a field here (known: {', '.join(allowed)})")
    for k in required:
        if k not in v:
            raise PhysicsError(f"{_at(where, k)}: missing")


def _int(v, where, lo=0, hi=MAX_ID):
    if type(v) is not int:  # bool is an int to Python, not to the format
        raise PhysicsError(f"{where}: {v!r} is not an integer")
    if not lo <= v <= hi:
        raise PhysicsError(f"{where}: {v} is outside [{lo}, {hi}]")
    return v


def _float(v, where):
    if isinstance(v, bool) or not isinstance(v, (int, float)):
        raise PhysicsError(f"{where}: {v!r} is not a number")
    try:
        return float(v)
    except OverflowError:  # a whole number no double holds
        return math.inf if v > 0 else -math.inf


def _num(v, where, rng, open_low=False):
    v = _float(v, where)
    lo, hi = rng
    if not math.isfinite(v) or (v <= lo if open_low else v < lo) or v > hi:
        raise PhysicsError(f"{where}: {v!r} is outside {'(' if open_low else '['}{lo:g}, {hi:g}]")
    return v


def _f32(v, where, positive=False, nonneg=False, max_val=None, max_why=None, reciprocal=False):
    """A finite float32 value; refuses only what the format cannot hold or what divides by zero."""
    v = _float(v, where)
    if not math.isfinite(v) or abs(v) > FLT_MAX:
        raise PhysicsError(f"{where}: {v!r} does not fit a 32-bit float")
    if positive and v <= 0:
        raise PhysicsError(f"{where}: {v!r} must be above 0")
    if nonneg and v < 0:
        raise PhysicsError(f"{where}: {v!r} must be 0 or more")
    if max_val is not None and v > max_val:
        raise PhysicsError(f"{where}: {v!r} is above {max_val:g}" + (f" ({max_why})" if max_why else ""))
    if reciprocal:
        inv = 1.0 / v
        if not math.isfinite(inv) or abs(inv) > FLT_MAX:
            raise PhysicsError(f"{where}: 1 / {v!r} does not fit a 32-bit float")
    return v


def _name(v, where, optional=False):
    if v is None and optional:
        return None
    if not isinstance(v, str) or not v:
        raise PhysicsError(f"{where}: {v!r} is not a joint name" + (" (or null for a rigid collider)" if optional else ""))
    return v


def model_key(key, where):
    """A model's key, checked: the glTF file's path in the mod, as Kiln.Blocks and the cook spell it."""
    if not isinstance(key, str) or not key:
        raise PhysicsError(f"{where}: a model is named by its glTF file's path in the mod")
    p = PurePosixPath(key)
    if ("\\" in key or key.startswith("/") or (len(key) > 1 and key[1] == ":") or any(part in ("", ".", "..") for part in key.split("/"))
            or p.as_posix() != key):
        raise PhysicsError(f"{where}: {key!r} is not a path in the mod (forward slashes, no leading /, no \".\" or \"..\" parts)")
    if p.suffix.lower() not in (".gltf", ".glb"):
        raise PhysicsError(f"{where}: {key!r} is not a glTF file (.gltf or .glb)")
    return key


def parse_sphere(v, where, typed=True):
    """A sphere collider ({"type": "sphere", ...}), or an end of a capsule (typed=False: no "type", as Kiln.Blocks' ClothCapsuleBlock.A and B)."""
    allowed = ("type", "x", "y", "z", "radius", "joint") if typed else ("x", "y", "z", "radius", "joint")
    _keys(v, where, allowed, ("x", "y", "z", "radius"))
    return Sphere(_f32(v["x"], _at(where, "x")), _f32(v["y"], _at(where, "y")), _f32(v["z"], _at(where, "z")),
                  _f32(v["radius"], _at(where, "radius"), positive=True), _name(v.get("joint"), _at(where, "joint"), optional=True))


def parse_collider(v, where):
    if not isinstance(v, dict):
        raise PhysicsError(f"{where}: expected an object with \"type\": \"sphere\" or \"capsule\"")
    kind = v.get("type")
    if kind == "sphere":
        return parse_sphere(v, where)
    if kind == "capsule":
        _keys(v, where, ("type", "a", "b"), ("a", "b"))
        a, b = parse_sphere(v["a"], _at(where, "a"), typed=False), parse_sphere(v["b"], _at(where, "b"), typed=False)
        if a.joint != b.joint:
            raise PhysicsError(f"{_at(where, 'b')}.joint: {b.joint!r}: both ends of a capsule follow one joint ({a.joint!r}), the format has one skin record per capsule")
        if math.dist((a.x, a.y, a.z), (b.x, b.y, b.z)) <= WELD_M:
            raise PhysicsError(f"{where}: both ends of the capsule are at one point: make it a sphere")
        return Capsule(a, b)
    raise PhysicsError(f"{_at(where, 'type')}: {kind!r}: a collider is \"sphere\" or \"capsule\"")


def expanded_spheres(colliders):
    """How many spheres a collider list is to the client: a capsule is two."""
    return sum(2 if isinstance(c, Capsule) else 1 for c in colliders)


def parse_cloth(v, where):
    _keys(v, where, ("mesh", "primitive", "particleIds", "pin", "massKg", "gravity", "damping", "stiffness", "colliders"), ("mesh", "primitive", "pin"))
    ids = v.get("particleIds")
    if ids is not None:
        if not isinstance(ids, list) or not ids:
            raise PhysicsError(f"{_at(where, 'particleIds')}: one integer per POSITION element of the primitive")
        if len(ids) > MAX_RENDER_VERTICES:
            raise PhysicsError(f"{_at(where, 'particleIds')}: {len(ids)} vertices: a cloth mesh has at most {MAX_RENDER_VERTICES}")
        ids = tuple(_int(x, f"{_at(where, 'particleIds')}[{i}]") for i, x in enumerate(ids))
    pin = v["pin"]
    if not isinstance(pin, list) or not pin:
        raise PhysicsError(f"{_at(where, 'pin')}: one value in [0, 1] per particle")
    pin = tuple(_num(x, f"{_at(where, 'pin')}[{i}]", (0.0, 1.0)) for i, x in enumerate(pin))
    if len(pin) > MAX_PARTICLES:
        raise PhysicsError(f"{_at(where, 'pin')}: {len(pin)} particles: a cloth mesh has at most {MAX_PARTICLES}")
    if ids is not None and len(set(ids)) != len(pin):
        raise PhysicsError(f"{_at(where, 'pin')}: {len(pin)} values for {len(set(ids))} particles (distinct particleIds)")
    cols = v.get("colliders", [])
    if not isinstance(cols, list):
        raise PhysicsError(f"{_at(where, 'colliders')}: a list of spheres and capsules")
    cols = tuple(parse_collider(c, f"{_at(where, 'colliders')}[{i}]") for i, c in enumerate(cols))
    return Cloth(mesh=_int(v["mesh"], _at(where, "mesh")), primitive=_int(v["primitive"], _at(where, "primitive")), pin=pin, particle_ids=ids,
                 mass_kg=_f32(v.get("massKg", CLOTH_DEFAULTS["massKg"]), _at(where, "massKg"), positive=True, reciprocal=True),
                 gravity=_f32(v.get("gravity", CLOTH_DEFAULTS["gravity"]), _at(where, "gravity")),
                 damping=_f32(v.get("damping", CLOTH_DEFAULTS["damping"]), _at(where, "damping")),
                 stiffness=_f32(v.get("stiffness", CLOTH_DEFAULTS["stiffness"]), _at(where, "stiffness")),
                 colliders=cols, where=where)


def parse_chain_colliders(v, where):
    if not isinstance(v, list):
        raise PhysicsError(f"{where}: a list of spheres")
    out = []
    for i, c in enumerate(v):
        at = f"{where}[{i}]"
        if isinstance(c, dict) and c.get("type") == "capsule":
            raise PhysicsError(f"{at}.type: a chain collides with spheres only, the game reads no capsule for it: use two or more spheres")
        out.append(parse_collider(c, at))
    return tuple(out)


def _held(v, where, hi, why):
    """A value of 0 to `hi`, which is all its field holds."""
    v = _float(v, where)
    if not math.isfinite(v) or not 0 <= v <= hi:
        raise PhysicsError(f"{where}: {v:g} is outside [0, {hi:g}]: {why}")
    return v


def _reach(v, where):
    """One number for every link, or one per link from the root; the last stands for the links after it."""
    values = v if isinstance(v, list) else [v]
    if not 1 <= len(values) <= REACH_LINKS:
        raise PhysicsError(f"{where}: {len(values)} values: one number, or a list of 1 to {REACH_LINKS} (one per joint after the root)")
    return tuple(_f32(x, f"{where}[{i}]" if isinstance(v, list) else where, nonneg=True) for i, x in enumerate(values))


def parse_chain(v, where):
    _keys(v, where, ("rootJoint", "tipJoint", "particleMassKg", "damping", "stiffness", "bendStiffness", "particleRadius", "colliders",
                     "gravityScale", "angleLimit", "reach", "inertia", "wind"), ("rootJoint", "tipJoint"))
    root, tip = _name(v["rootJoint"], _at(where, "rootJoint")), _name(v["tipJoint"], _at(where, "tipJoint"))
    if root == tip:
        raise PhysicsError(f"{_at(where, 'tipJoint')}: {tip!r} is the root too: a chain has {CHAIN_JOINTS[0]} to {CHAIN_JOINTS[1]} joints")
    return Chain(root, tip,
                 particle_mass_kg=_f32(v.get("particleMassKg", CHAIN_DEFAULTS["particleMassKg"]), _at(where, "particleMassKg"), positive=True, reciprocal=True),
                 damping=_f32(v.get("damping", CHAIN_DEFAULTS["damping"]), _at(where, "damping")),
                 stiffness=_f32(v.get("stiffness", CHAIN_DEFAULTS["stiffness"]), _at(where, "stiffness")),
                 bend_stiffness=_f32(v.get("bendStiffness", CHAIN_DEFAULTS["bendStiffness"]), _at(where, "bendStiffness")),
                 particle_radius=_f32(v.get("particleRadius", CHAIN_DEFAULTS["particleRadius"]), _at(where, "particleRadius"), nonneg=True,
                                      max_val=MAX_PARTICLE_RADIUS_M, max_why="particleRadius is u16 millimetres, at most 65535 mm"),
                 colliders=parse_chain_colliders(v.get("colliders", []), _at(where, "colliders")),
                 where=where,
                 gravity_scale=None if v.get("gravityScale") is None else _held(v["gravityScale"], _at(where, "gravityScale"), MAX_GRAVITY_SCALE,
                                                                                "the game keeps it as a byte of hundredths"),
                 angle_limit=None if v.get("angleLimit") is None else _held(v["angleLimit"], _at(where, "angleLimit"), 180.0,
                                                                            "degrees a joint may bend away from its rest"),
                 reach=None if v.get("reach") is None else _reach(v["reach"], _at(where, "reach")),
                 inertia=None if v.get("inertia") is None else _held(v["inertia"], _at(where, "inertia"), MAX_INERTIA,
                                                                     "how much of the body's own motion the joints take over"),
                 wind=None if v.get("wind") is None else _f32(v["wind"], _at(where, "wind"), nonneg=True) or None)


def parse_model(key, v, source, where=None):
    """One model's entry ({"cloth": [...], "chains": [...]}). `source` names the file or block it came from."""
    where = where if where is not None else f"{source}: models[{json.dumps(key)}]"
    model_key(key, where)
    _keys(v, where, ("cloth", "chains"))
    cloth_v, chains_v = v.get("cloth", []), v.get("chains", [])
    for k, x in (("cloth", cloth_v), ("chains", chains_v)):
        if not isinstance(x, list):
            raise PhysicsError(f"{_at(where, k)}: a list")
    if not cloth_v and not chains_v:
        raise PhysicsError(f"{where}: no cloth and no chain: leave the model out")
    if len(cloth_v) > MAX_CLOTH_MESHES:
        raise PhysicsError(f"{_at(where, 'cloth')}: {len(cloth_v)} cloth meshes: a model has at most {MAX_CLOTH_MESHES}")
    cloth = tuple(parse_cloth(c, f"{_at(where, 'cloth')}[{i}]") for i, c in enumerate(cloth_v))
    seen = {}
    for c in cloth:
        k = (c.mesh, c.primitive)
        if k in seen:
            raise PhysicsError(f"{c.where}: mesh {c.mesh} primitive {c.primitive} is already cloth in {seen[k]}")
        seen[k] = c.where
    chains = tuple(parse_chain(c, f"{_at(where, 'chains')}[{i}]") for i, c in enumerate(chains_v))
    pairs = {}
    for c in chains:
        if (c.root_joint, c.tip_joint) in pairs:
            raise PhysicsError(f"{c.where}: the chain {c.root_joint!r} to {c.tip_joint!r} is already declared in {pairs[(c.root_joint, c.tip_joint)]}")
        pairs[(c.root_joint, c.tip_joint)] = c.where
    mp = ModelPhysics(key, cloth, chains, source, where)
    if len(mp.colliders()) > MAX_COLLIDERS:
        raise PhysicsError(f"{_at(where, 'cloth')}: {len(mp.colliders())} colliders: a model's are counted in 8 bits, at most {MAX_COLLIDERS}")
    return mp


def ignored(mp):
    """What the game will not use of a model's physics, as warnings: it is written as asked, and the game leaves it out."""
    said = []
    n = expanded_spheres(mp.colliders())
    if n > MAX_COLLIDER_SPHERES:
        said.append(f"{_at(mp.where, 'cloth')}: the model's colliders come to {n} spheres (a capsule is two, each collider counted once): above {MAX_COLLIDER_SPHERES} the game "
                    "uses none of them, so the cloth passes through the model")
    for c in mp.chains:
        if len(c.colliders) > MAX_CHAIN_SPHERES:
            said.append(f"{c.where}.colliders: {len(c.colliders)} spheres: above {MAX_CHAIN_SPHERES} the game uses none of them, so the chain passes through the model")
    return said


def _check_range(said, where, v, rng, detail, open_low=False):
    lo, hi = rng
    if (v <= lo if open_low else v < lo) or v > hi:
        said.append(f"{where}: {v:g} is outside {'(' if open_low else '['}{lo:g}, {hi:g}]: {detail}")


def range_warnings(mp):
    """Values outside the known-to-work ranges: written as asked, warned so authors know what is untested."""
    said = []
    for c in mp.cloth:
        _check_range(said, _at(c.where, "massKg"), c.mass_kg, MASS_KG, "known to work in [0.001, 100] kg; outside that range the cloth solver may blow up or go rigid")
        _check_range(said, _at(c.where, "gravity"), c.gravity, GRAVITY, "known to work in [0, 50] m/s^2; negative pulls upward and large values may destabilize the solver")
        _check_range(said, _at(c.where, "damping"), c.damping, CLOTH_DAMPING, "known to work in [0, 0.99]; outside that range the cloth solver may freeze or destabilize")
        _check_range(said, _at(c.where, "stiffness"), c.stiffness, CLOTH_STIFFNESS_OPEN_LOW, "known to work in (0, 1]; outside that range the cloth solver may collapse or destabilize", open_low=True)
        for i, col in enumerate(c.colliders):
            cw = f"{_at(c.where, 'colliders')}[{i}]"
            if isinstance(col, Sphere):
                _check_range(said, _at(cw, "radius"), col.radius, COLLIDER_RADIUS_OPEN_LOW, "known to work up to 8 m; larger collider radii are untested", open_low=True)
            else:
                _check_range(said, f"{cw}.a.radius", col.a.radius, COLLIDER_RADIUS_OPEN_LOW, "known to work up to 8 m; larger collider radii are untested", open_low=True)
                _check_range(said, f"{cw}.b.radius", col.b.radius, COLLIDER_RADIUS_OPEN_LOW, "known to work up to 8 m; larger collider radii are untested", open_low=True)
    for c in mp.chains:
        _check_range(said, _at(c.where, "particleMassKg"), c.particle_mass_kg, MASS_KG, "known to work in [0.001, 100] kg; outside that range the chain solver may blow up or go rigid")
        _check_range(said, _at(c.where, "damping"), c.damping, CHAIN_DAMPING, "known to work in [0, 0.99]; outside that range the chain solver may freeze or destabilize")
        _check_range(said, _at(c.where, "stiffness"), c.stiffness, CHAIN_STIFFNESS, "known to work in [1, 1000000]; values outside that are untested")
        _check_range(said, _at(c.where, "bendStiffness"), c.bend_stiffness, CHAIN_BEND, "known to work in [0, 1000000]; values outside that are untested")
        _check_range(said, _at(c.where, "particleRadius"), c.particle_radius, CHAIN_RADIUS, "known to work in [0, 1] m; larger radii up to 65.535 m (u16 mm) are untested")
        if c.wind is not None:
            _check_range(said, _at(c.where, "wind"), c.wind, CHAIN_WIND, "tried in numbers from 0 to 10; a stronger one only holds the chain closer to the moving air")
        for i, col in enumerate(c.colliders):
            _check_range(said, f"{_at(c.where, 'colliders')}[{i}].radius", col.radius, COLLIDER_RADIUS_OPEN_LOW, "known to work up to 8 m; larger collider radii are untested", open_low=True)
    return said


def warnings(mp):
    """All cook warnings for one model's physics: what the game ignores and values outside known-to-work ranges."""
    return ignored(mp) + range_warnings(mp)


def parse(doc, source=FILE):
    """Physics from a parsed physics.json."""
    _keys(doc, source, ("format", "models", "comment"), ("format", "models"))
    if doc["format"] != FORMAT or type(doc["format"]) is not int:
        raise PhysicsError(f"{source}: format {doc['format']!r}: this cook reads format {FORMAT}")
    models = doc["models"]
    if not isinstance(models, dict):
        raise PhysicsError(f"{source}: models: an object, glTF path -> {{\"cloth\": [...], \"chains\": [...]}}")
    return merge(*[Physics({k: parse_model(k, v, source)}) for k, v in models.items()])


def merge(*parts):
    """One tree from the file and the blocks. A model declared twice (also in another spelling of its case: one file on
    Windows) is refused with both places named: nothing decides which one wins."""
    out, folded = {}, {}
    for part in parts:
        for key, mp in part.models.items():
            other = folded.get(key.lower())
            if other is not None:
                raise PhysicsError(f"{mp.where}: {key!r} already has physics from {other.where}: declare a model's cloth and chains in one place")
            folded[key.lower()] = mp
            out[key] = mp
    return Physics(out)


# ------------------------------------------------------------------------------------------------ spec hash ----
#
# What a model's physics asks for, as bytes both the cook and Kiln.Blocks write the same way (Npc/NpcPhysics.cs SpecHash): the cook stores the
# hash in <stem>.model.json, and a body block that carries cloth or chains is checked against it when it is defined (a request the build did not
# cook is refused, never cooked at run time). Every value with its kind: i<int>; d<IEEE-754 bits of the double, 16 hex digits>; s<UTF-8 byte
# count>:<bytes>; n; null, l<count>[<items>]. A model is l2[cloth, chains]; a cloth entry l9[mesh, primitive, particleIds|n, pin, massKg,
# gravity, damping, stiffness, colliders]; a sphere l6[s"sphere", x, y, z, radius, joint|n]; a capsule l3[s"capsule", end a, end b], an end
# l5[x, y, z, radius, joint|n]; a chain l7[rootJoint, tipJoint, particleMassKg, damping, stiffness, bendStiffness, particleRadius], and l8
# with a list of its spheres (l5[x, y, z, radius, joint|n]) when it has any. A chain that gives gravityScale, angleLimit, reach, inertia or wind is
# l9: the seven, the list of its spheres (l0 when none) and a list of l2[name, value] of the given ones in that order (reach: a list).

SPEC = "kiln-physics-1;"


def _spec(v, out):
    if v is None:
        out += b"n;"
    elif isinstance(v, bool):
        raise TypeError("a bool has no spec form")
    elif isinstance(v, int):
        out += f"i{v};".encode()
    elif isinstance(v, float):
        out += f"d{struct.unpack('>Q', struct.pack('>d', v))[0]:016x};".encode()
    elif isinstance(v, str):
        b = v.encode("utf-8")
        out += f"s{len(b)}:".encode() + b + b";"
    else:
        out += f"l{len(v)}[".encode()
        for x in v:
            _spec(x, out)
        out += b"]"


def _sphere_spec(s):
    return [s.x, s.y, s.z, s.radius, s.joint]


def spec_bytes(mp):
    """The spec form of one model's physics (see above)."""
    cloth = [[c.mesh, c.primitive, list(c.particle_ids) if c.particle_ids is not None else None, list(c.pin), c.mass_kg, c.gravity, c.damping, c.stiffness,
              [["sphere"] + _sphere_spec(x) if isinstance(x, Sphere) else ["capsule", _sphere_spec(x.a), _sphere_spec(x.b)] for x in c.colliders]]
             for c in mp.cloth]
    chains = []
    for c in mp.chains:
        row = [c.root_joint, c.tip_joint, c.particle_mass_kg, c.damping, c.stiffness, c.bend_stiffness, c.particle_radius]
        spheres, tuning = [_sphere_spec(x) for x in c.colliders], [list(x) for x in c.tuning()]
        if tuning:
            row += [spheres, tuning]
        elif spheres:
            row.append(spheres)
        chains.append(row)
    out = bytearray(SPEC.encode())
    _spec([cloth, chains], out)
    return bytes(out)


def spec_hash(mp):
    """sha256 of spec_bytes, lower-case hex: what <stem>.model.json's "physics"."spec" holds."""
    return hashlib.sha256(spec_bytes(mp)).hexdigest()


# --------------------------------------------------------------------------------------------- the mesh rules ----

@dataclass
class PhysicalMesh:
    """A cloth entry applied to its primitive: the particles and triangles the fabric is cooked from.
    ids[v]: the particle of original vertex v (render -> simulation); positions, pin, influences: per particle;
    triangles: over particles, in the primitive's order."""
    ids: list
    positions: list
    pin: tuple
    triangles: list
    influences: list | None = None


def physical_mesh(cloth, positions, indices, influences=None, where=None):
    """Applies `cloth` to a primitive's bind-pose `positions` (one per POSITION element) and triangle `indices`, with
    its quantized skin `influences` per vertex ([(joint, u8 weight)], or None for an unskinned primitive). Every rule of
    docs/kiln/modding/models.md#physics that needs the mesh is checked here: ids, welds, pins, faces, isolated particles, pinned pieces."""
    where = where or cloth.where
    nv = len(positions)
    if not 1 <= nv <= MAX_RENDER_VERTICES:
        raise PhysicsError(f"{where}: the primitive has {nv} vertices: a cloth mesh has 1 to {MAX_RENDER_VERTICES}")
    if len(indices) % 3 or not indices:
        raise PhysicsError(f"{where}: the primitive has {len(indices)} indices: a cloth mesh is a list of triangles")
    raw = cloth.particle_ids if cloth.particle_ids is not None else tuple(range(nv))
    if len(raw) != nv:
        raise PhysicsError(f"{_at(where, 'particleIds')}: {len(raw)} ids for the primitive's {nv} POSITION elements: one each")
    dense, ids, first = {}, [], []
    for v, pid in enumerate(raw):
        if pid not in dense:
            dense[pid] = len(first)
            first.append(v)
        ids.append(dense[pid])
    n = len(first)
    if n > MAX_PARTICLES:
        raise PhysicsError(f"{_at(where, 'particleIds')}: {n} particles: a cloth mesh has at most {MAX_PARTICLES}")
    if len(cloth.pin) != n:
        raise PhysicsError(f"{_at(where, 'pin')}: {len(cloth.pin)} values for {n} particles: one each, in the order the particles first appear")
    for v, p in enumerate(ids):
        f = first[p]
        if f == v:
            continue
        d = math.dist(positions[v], positions[f])
        if d > WELD_M:
            raise PhysicsError(f"{_at(where, 'particleIds')}[{v}]: vertex {v} welds to vertex {f} (id {raw[v]}) but lies {d:.3g} m from it: welded copies sit within {WELD_M:g} m")
        if influences is not None and sorted(influences[v]) != sorted(influences[f]):
            raise PhysicsError(f"{_at(where, 'particleIds')}[{v}]: vertex {v} welds to vertex {f} (id {raw[v]}) but has another skin ({influences[v]} against {influences[f]})")
    pos = [tuple(float(c) for c in positions[f]) for f in first]
    tris, seen, edges = [], {}, {}
    for t in range(0, len(indices), 3):
        tw = f"{where}: triangle {t // 3} (indices {indices[t]}, {indices[t + 1]}, {indices[t + 2]})"
        if any(not 0 <= i < nv for i in indices[t:t + 3]):
            raise PhysicsError(f"{tw}: an index outside the primitive's {nv} vertices")
        a, b, c = (ids[i] for i in indices[t:t + 3])
        if len({a, b, c}) != 3:
            raise PhysicsError(f"{tw}: degenerate: it uses particle {a if a in (b, c) else b} twice (after welding)")
        e1 = [pos[b][k] - pos[a][k] for k in range(3)]
        e2 = [pos[c][k] - pos[a][k] for k in range(3)]
        cr = (e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0])
        if math.sqrt(sum(x * x for x in cr)) / 2 <= MIN_AREA:
            raise PhysicsError(f"{tw}: degenerate: it has no area")
        key = tuple(sorted((a, b, c)))
        if key in seen:
            raise PhysicsError(f"{tw}: the same particles as triangle {seen[key]} (a duplicate or back face): cloth is one-sided, one triangle per face")
        seen[key] = t // 3
        for i, j in ((a, b), (b, c), (c, a)):
            edges.setdefault((min(i, j), max(i, j)), []).append(t // 3)
        tris.append((a, b, c))
    for (i, j), ts in sorted(edges.items()):
        if len(ts) > 2:
            raise PhysicsError(f"{where}: particles {i} and {j} share an edge of {len(ts)} triangles ({', '.join(map(str, ts))}): non-manifold, an edge has at most two")
    used = {p for t in tris for p in t}
    if len(used) != n:
        lone = min(set(range(n)) - used)
        raise PhysicsError(f"{where}: particle {lone} (vertex {first[lone]}) is in no triangle: an isolated particle has nothing to hang from")
    parent = list(range(n))

    def root(x):
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x
    for i, j in edges:
        parent[root(i)] = root(j)
    pinned = {root(p) for p in range(n) if cloth.pin[p] == 1.0}
    for p in range(n):
        if root(p) not in pinned:
            raise PhysicsError(f"{_at(where, 'pin')}: the piece of cloth with particle {p} (vertex {first[p]}) has no particle with pin 1: it would fall away")
    infl = [list(influences[f]) for f in first] if influences is not None else None
    return PhysicalMesh(ids, pos, cloth.pin, tris, infl)
