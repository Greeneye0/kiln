# SPDX-License-Identifier: MIT
"""Where a cook may write. The same file in every cook tool (modelcook/cook, animcook/anicook, soundcook/sndcook, impact/impact:
tools/modelcook/tests/test_server_cook.py holds the four copies to one text), stdlib only.

A cook writes what it makes from the game into the mod's assets/cooked folder and nowhere else: that folder is what a mod never ships
and what does not count as the mod (the mod's identity, docs/kiln/launcher/contracts.md 5.11, leaves out exactly `assets/cooked`). So
every folder and file a cook is about to write is checked here before the first one is written:

- by its spelling: below <mod>/assets/cooked with no ".." on the way, the two folders spelled exactly so (where names ignore case, as on
  Windows, "Cooked" would be made as another folder than the one the identity leaves out);
- physically: no link at any component from the mod's folder down, so a link named assets/cooked (or a link in place of an output) cannot
  send the files elsewhere. Links above the mod's folder are the system's and the player's (a Steam library reached through one).

Outside assets/cooked a cook writes two files of the mod, and only by their exact place: assets/assets.json (the manifest) and
blocks/<name>.materials.json (the material blocks made from a glTF). The machine-local NPC body manifest is
assets/cooked/npc-bodies.v1.json, so identity excludes it and a failed cook restores it with the cooked tree.

A path is judged as it is written: a ".." right after a link would climb out of wherever the link leads, so it is refused before the
path is normalised. A cook writes to the path a check returned (normalised, every component checked), never to the one it was given,
and through write(): a temporary file beside it, renamed over it, so a link put in an output's place is replaced, never followed.

receipt() records, in the game's kiln/state/cook-receipts, what one cook wrote into a mod's assets/cooked and the SHA-256 of each file,
when Kiln ran the cook (KILN_COOK_RECEIPT=1). kiln.assets loads a file of a mod's assets/cooked only when a receipt of that game lists its
bytes (docs/kiln/modding/cooking.md): a cooked file a player was given (an archive, a modpack, a copy) is never loaded, only what a cook on
this machine made from this game.
"""
import hashlib
import json
import os
import re
import time
from pathlib import Path

COOKED = ("assets", "cooked")
MANIFEST = ("assets", "assets.json")
BLOCKS = "blocks"
GAME_FILES = ("enshrouded.exe", "enshrouded_server.exe", "enshrouded.kfc", "enshrouded_server.kfc")
OUT_HINT = ' Use "out": "cooked" in assets/cook.json, or "../assets/cooked/<name>" in a recipe of another folder.'
NAME_HINT = ' Give the step a plain name or stem: no "/", no "..".'


class Refused(Exception):
    pass


def fs_path(path):
    """Use Windows' extended spelling only for disk access. Keep receipts and relative asset names portable."""
    p = Path(path)
    if os.name != "nt":
        return p
    absolute = os.path.abspath(p)
    # Directory creation can hit MAX_PATH earlier than file creation. Windows counts UTF-16 code units.
    if len(absolute.encode("utf-16-le", "surrogatepass")) < 248 * 2 or absolute.startswith(("\\\\?\\", "\\\\.\\")):
        return p
    if absolute.startswith("\\\\"):
        return Path("\\\\?\\UNC\\" + absolute[2:])
    return Path("\\\\?\\" + absolute)


def file_sha256(path):
    """Hash a source or output without keeping a whole model or clip in memory."""
    digest = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(256 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def matches(path, digest):
    """Does a previous cook output still match the report?"""
    f = fs_path(path)
    return f.is_file() and file_sha256(f) == digest


def mod_root(recipe_path):
    """The folder of the mod a recipe belongs to, as the path is written (no link is followed): the nearest folder with a kiln.mod.json
    above it, or the recipe's parent's parent, as <mod>/assets/cook.json is."""
    p = Path(os.path.abspath(recipe_path))
    for d in p.parents:
        if fs_path(d / "kiln.mod.json").is_file():
            return d
    return p.parent.parent


def installed(recipe_path):
    """Whether the mod of this recipe is a player's or a server's copy, not its author's project: the launcher cooks it (KILN_COOK_REPLACED,
    crates/kiln-manage/src/cook.rs), or it lies in a game's kiln folder or in the folder a .kiln package is unpacked into. There a cook writes
    into the mod's own files only what every release's cook writes: the other machines of a session may run another one, and the mod's
    identity has to stay the same on all of them. A link to a project is the project."""
    if os.environ.get("KILN_COOK_REPLACED"):
        return True
    for d in Path(os.path.realpath(mod_root(recipe_path))).parents:
        if d.name == ".kiln-content" or d.name.lower() == "kiln" and any(fs_path(d.parent / f).is_file() for f in GAME_FILES):
            return True
    return False


def _no_climb_out_of_a_link(target):
    """Refuses a path in which a ".." follows a link: the system resolves that ".." from where the link leads, while normalising the path
    as written drops both, so the two would name different places (cooked/link/../x is not cooked/x when link points elsewhere)."""
    raw = target if os.path.isabs(target) else os.path.join(os.getcwd(), target)
    drive, rest = os.path.splitdrive(raw)
    cur = drive + os.sep
    for part in rest.replace("\\", "/").split("/") if os.sep == "\\" else rest.split("/"):
        if part in ("", "."):
            continue
        if part == "..":
            if os.path.islink(fs_path(cur)):
                raise Refused(f"{raw} climbs out of the link {cur} with \"..\". A cook writes into the mod's own folders only, never through a link")
            cur = os.path.dirname(cur.rstrip("/\\")) or cur
            continue
        cur = os.path.join(cur, part)


def _under(mod, target):
    """`target` as (parts below the mod's folder, its full path); parts None when it is not below it."""
    _no_climb_out_of_a_link(target)
    full = os.path.normpath(os.path.abspath(target))
    pfull = Path(full)
    for base in (os.path.normpath(os.path.abspath(mod)), None):
        try:
            parts = pfull.relative_to(os.path.realpath(mod) if base is None else base).parts
        except ValueError:
            continue
        return (None if ".." in parts else parts), full
    return None, full


def _spelled(mod, parts):
    """`parts` below the mod's folder as the disk spells them (a part that is not there yet as written); refuses a link at any of them."""
    cur, out = Path(mod), []
    for part in parts:
        actual = part
        cand = fs_path(cur / part)
        # Never reuse an earlier lookup: check every component on disk, without O(N) os.listdir per existing file.
        if os.path.lexists(cand):
            if os.path.islink(cand):
                raise Refused(f"{cur / part} is a link. A cook writes into the mod's own folders only, never through a link")
            need_list = False
            if os.name == "nt":
                try:
                    real = os.path.basename(os.path.realpath(cand))
                    if real.lower() == part.lower():
                        actual = real
                    else:
                        need_list = True
                except OSError:
                    need_list = True
            else:
                alt = part.swapcase()
                need_list = alt != part and os.path.lexists(fs_path(cur / alt))
            if need_list:
                try:
                    names = os.listdir(fs_path(cur))
                except OSError:
                    names = []
                if part not in names:
                    actual = next((n for n in names if n.lower() == part.lower()), part)
        cur = cur / actual
        if os.path.islink(fs_path(cur)):
            raise Refused(f"{cur} is a link. A cook writes into the mod's own folders only, never through a link")
        out.append(actual)
    return out


def cooked(recipe_path, target, what, hint=NAME_HINT):
    """`target` (a folder or file the cook is about to write; relative to the recipe's folder when not absolute) lies in the mod's
    assets/cooked folder, by spelling and physically. -> its path. `what` names it in the refusal."""
    mod = mod_root(recipe_path)
    target = os.path.join(os.path.dirname(os.path.abspath(recipe_path)), target)
    parts, full = _under(mod, target)
    root = Path(mod).joinpath(*COOKED)
    outside = (f"{what} is {full}, outside the mod's assets/cooked folder ({root}). A cook writes only there: it is what a mod never ships and what "
               f"a server and a player's game each make for themselves.")
    if parts is None or len(parts) < len(COOKED):
        raise Refused(outside + hint)
    spelled = _spelled(mod, parts)
    if tuple(spelled[:2]) != COOKED:
        if tuple(s.lower() for s in spelled[:2]) == COOKED:
            outside += f" The folder is spelled {'/'.join(spelled[:2])} there: it has to be assets/cooked, in lower case (a mod's hash leaves out exactly that folder)."
        raise Refused(outside + hint)
    return Path(mod).joinpath(*spelled)


def out_dir(recipe_path, out, default):
    """A recipe's "out" (relative to the recipe): the mod's assets/cooked folder or a folder in it. -> its path."""
    if not isinstance(out, str) or not out:
        raise Refused(f"\"out\" is the folder the cook writes to, relative to this file (\"{default}\")")
    return cooked(recipe_path, out, f"\"out\": \"{out}\"", OUT_HINT)


def manifest(recipe_path, target):
    """`target` is the mod's assets/assets.json, the one manifest kiln.assets reads, and no link. -> its path."""
    mod = mod_root(recipe_path)
    target = os.path.join(os.path.dirname(os.path.abspath(recipe_path)), target)
    parts, full = _under(mod, target)
    if parts is None or tuple(_spelled(mod, parts)) != MANIFEST:
        raise Refused(f"the manifest is {full}: a cook writes its entries into the mod's assets/assets.json only ({Path(mod).joinpath(*MANIFEST)}), the file kiln.assets reads")
    return Path(mod).joinpath(*MANIFEST)


def compare(listed, cooked, same=lambda entry, own: entry == own):
    """assets.json's entries against the cooked ones. -> (missing, wrong, others): the cooked entries whose file is not listed at all, those that
    are listed otherwise, and what an update keeps beside the cooked entries. A mod may list a cooked file under a second id: such an entry is
    kept while the file's own id is listed too. Without that one nobody can tell an id of the author from an old one of the cook."""
    def place(entry):
        return entry.get("kind"), entry.get("file")
    def serves(entry):
        return str(entry.get("guid") or "").replace("-", "").lower(), entry.get("type"), entry.get("part") or 0
    want, own = {place(e): serves(e) for e in cooked}, {}
    for i, e in enumerate(listed):  # the last with the cook's id, else the last that names the file
        p = place(e)
        if p in want and (serves(e) == want[p] or not own.get(p, (0, False))[1]):
            own[p] = i, serves(e) == want[p]
    missing = [e for e in cooked if place(e) not in own]
    wrong = [e for e in cooked if place(e) in own and not same(listed[own[place(e)][0]], e)]
    return missing, wrong, [e for e in listed if place(e) not in want or own[place(e)][1] and serves(e) != want[place(e)]]


def source(recipe_path, relative):
    """A read-only dependency under this mod, without links or parent traversal; never an output permission."""
    mod = mod_root(recipe_path)
    if not isinstance(relative, str) or Path(relative).is_absolute() or ".." in relative.replace("\\", "/").split("/"):
        raise Refused(f"{relative!r}: an NPC dependency must be a mod-relative path without parent traversal")
    parts, full = _under(mod, Path(mod) / relative)
    if parts is None:
        raise Refused(f"{full}: an NPC dependency must belong to this mod")
    return Path(mod).joinpath(*_spelled(mod, parts))


def npc_manifest(recipe_path):
    """The machine-local body manifest, excluded from identity and restored with the cooked tree; no links."""
    mod = mod_root(recipe_path)
    target = Path(mod) / "assets" / "cooked" / "npc-bodies.v1.json"
    parts, full = _under(mod, target)
    expected = ("assets", "cooked", "npc-bodies.v1.json")
    if parts is None or tuple(_spelled(mod, parts)) != expected:
        raise Refused(f"the NPC body manifest is {full}: it must be the mod's own assets/cooked/npc-bodies.v1.json, without links")
    return Path(mod).joinpath(*expected)


def blocks_file(recipe_path, target):
    """`target` is a file blocks/<name>.materials.json directly in the mod's blocks folder, and no link. -> its path."""
    mod = mod_root(recipe_path)
    target = os.path.join(os.path.dirname(os.path.abspath(recipe_path)), target)
    parts, full = _under(mod, target)
    spelled = _spelled(mod, parts) if parts is not None else []
    if len(spelled) != 2 or spelled[0] != BLOCKS or not spelled[1].endswith(".materials.json"):
        raise Refused(f"the material blocks of a glTF would be written to {full}: they go to blocks/<stem>.materials.json in the mod's folder ({mod}), nowhere else." + NAME_HINT)
    return Path(mod).joinpath(*spelled)


def _keep_own_file(path, data):
    """Before a cook Kiln runs replaces one of the mod's own files (all but assets/cooked): what the file holds goes into the folder
    KILN_COOK_REPLACED names, under its SHA-256, and "<that SHA-256, or - for no file> <the SHA-256 of `data`> <the file's name>" into `writes`
    there. When the cook fails, Kiln puts back what its tools replaced and leaves what the author saved meanwhile
    (crates/kiln-manage/src/cook.rs `SetAside::undo`)."""
    kept = os.environ.get("KILN_COOK_REPLACED")
    if not kept or not (path.name in (MANIFEST[-1], "cook.json") or path.name.endswith(".materials.json")):
        return
    try:
        try:
            old = path.read_bytes()
        except FileNotFoundError:
            was = "-"
        else:
            was = hashlib.sha256(old).hexdigest()
            Path(kept, was).write_bytes(old)
        with open(Path(kept, "writes"), "ab") as f:
            f.write(f"{was} {hashlib.sha256(data).hexdigest()} {path.name}\n".encode("utf-8", "replace"))
    except OSError:
        pass  # a full disk, say: the cook goes on, and after a failure Kiln leaves a file without a note as it is and names it


def write(path, data):
    """Writes `data` to `path` (a path a check above returned) through a temporary file beside it that is renamed over it: a link that
    took an output's place after the check is replaced, never written through, and a cook stopped halfway leaves no cut file."""
    logical = Path(path)
    path = fs_path(logical)
    if path.is_symlink():
        raise Refused(f"{path} is a link. A cook writes into the mod's own folders only, never through a link")
    path.parent.mkdir(parents=True, exist_ok=True)
    for _ in range(16):
        # A package already has a 64-character identity folder. Don't append a suffix to a long asset name.
        tmp = fs_path(path.parent / f".{os.urandom(6).hex()}.cook-tmp")
        try:
            fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0), 0o644)
        except FileExistsError:
            continue
        try:
            with os.fdopen(fd, "wb") as f:
                f.write(data)
            _keep_own_file(path, data)
            os.replace(tmp, path)
        except BaseException:
            try:
                os.unlink(tmp)
            except OSError:
                pass
            raise
        return logical
    raise Refused(f"{path.parent}: no free temporary file name")


def named(path):
    """A file of a mod as a report names it: its path in the mod's folder ("assets/cook.json")."""
    full = Path(os.path.abspath(path))
    try:
        return full.relative_to(mod_root(full)).as_posix()
    except ValueError:
        return full.name


def private(report, recipe_path, game=None):
    """`report` with no folder of this computer in its text: a mod that ships its cooked files ships the reports with them, and the account's
    name is part of those folders. In a message the mod's folder is left out ("src/a.glb"), the game's reads "<game>", the cook tools' "<kiln>"
    and the home folder "~". Keys (a report's "sources" are read back) and what is no text stay as they are."""
    folders = []
    for folder, token in ((mod_root(recipe_path), ""), (game, "<game>"), (Path(__file__).resolve().parents[2], "<kiln>"), (os.path.expanduser("~"), "~")):
        if folder is None:
            continue
        for full in {os.path.abspath(folder), os.path.realpath(folder)}:
            if os.path.dirname(full) == full:
                continue  # a root ("/", "C:\\") is part of every path and says nothing about anyone
            folders.append((full, token))
    return _without_folders(report, folders, os.name == "nt")


def _without_folders(report, folders, ignore_case):
    """private() for these (full path, what stands for it), a Windows drive's and a network share's too."""
    # as written, with forward slashes, and as an OSError quotes a Windows path
    rules = {(form, token) for full, token in folders for form in (full, full.replace("\\", "/"), full.replace("\\", "\\\\"))}
    # The longest first: the mod and the game may lie in the home folder. A folder's name ends at a separator or at the end of the word, and
    # begins where the path does: "/mods/a" is no part of "/backup/mods/a". The home folder goes wherever it stands, the account's name is in it
    rules = [(re.compile(("" if token == "~" else r"(?<![\w-])") + re.escape(form) + r"(\\\\|[\\/])?(?(1)|(?=$|[\s'\":,;()\[\]<>]|\.(?:\s|$)))",
                         re.IGNORECASE if ignore_case else 0), token)
             for form, token in sorted(rules, key=lambda r: (-len(r[0]), r))]

    def scrub(value):
        if isinstance(value, str):
            for pattern, token in rules:
                value = pattern.sub(lambda m: (token + m[1] if token else "") if m[1] else token or ".", value)
            return value
        if isinstance(value, (list, tuple)):
            return [scrub(x) for x in value]
        if isinstance(value, dict):
            return {k: scrub(v) for k, v in value.items()}
        return value

    return scrub(report)


RECEIPTS = ("kiln", "state", "cook-receipts")


def game_dir_of(kfc_path):
    """The game folder a cook read: the folder of its archive's index (`<game>/enshrouded.kfc`)."""
    return Path(kfc_path).parent if kfc_path else None


def kiln_version():
    """The Kiln whose cook tools are running (KILN_COOK_VERSION, crates/kiln-manage/src/cooktools.rs), or None."""
    v = os.environ.get("KILN_COOK_VERSION", "").strip()
    return v or None


def tool_id():
    """The cook tools' fingerprint (KILN_COOK_TOOL_ID, crates/kiln-manage/src/cooktools.rs), or None."""
    v = os.environ.get("KILN_COOK_TOOL_ID", "").strip()
    return v or None


def output_hasher():
    """Share report and receipt hashes of the same immutable output buffers for one cook.
    Keep the object alive while its id is a key. Never reuse a hash by file name or timestamp."""
    seen = {}

    def digest(data):
        if type(data) is not bytes:
            return hashlib.sha256(data).hexdigest()
        key = id(data)
        if key not in seen:
            seen[key] = data, hashlib.sha256(data).hexdigest()
        return seen[key][1]

    return digest


def receipt(game, recipe_path, tool, written, digest=None):
    """Records what one cook wrote into the mod's assets/cooked, in the game's kiln/state/cook-receipts (one file per mod folder, recipe
    and tool, replaced by that recipe's next cook): each file by its path below the mod's assets folder (as assets.json names it) and
    its SHA-256. kiln.assets of that game loads a cooked file only when a receipt lists its bytes; the launcher checks the files of the
    folders it cooks against them. `written`: {path a check returned: bytes}. Only a cook Kiln runs asks for it (KILN_COOK_RECEIPT=1:
    kiln cook, kiln build, the launcher); a tool run by hand writes nothing into the game's folder. Nothing is recorded for a cook that
    read no game, or a game folder without Kiln (nothing there loads the mod). -> the receipt's path, or None."""
    if game is None or os.environ.get("KILN_COOK_RECEIPT") != "1":
        return None
    kiln = Path(game) / RECEIPTS[0]
    if not fs_path(kiln).is_dir() or fs_path(kiln).is_symlink():
        return None
    mod = Path(mod_root(recipe_path))
    assets = mod / "assets"
    files = {}
    for f, data in written.items():
        rel = Path(os.path.normpath(os.path.abspath(f))).relative_to(os.path.normpath(os.path.abspath(assets))).as_posix()
        files[rel] = digest(data) if digest is not None else hashlib.sha256(data).hexdigest()
    try:
        recipe = Path(os.path.abspath(recipe_path)).relative_to(os.path.abspath(mod)).as_posix()
    except ValueError:
        recipe = Path(recipe_path).name
    where = os.path.normcase(os.path.normpath(os.path.abspath(mod)))
    key = hashlib.sha256(f"{where}\n{recipe}\n{tool}".encode()).hexdigest()[:24]
    folder = kiln.joinpath(*RECEIPTS[1:])
    for d in (kiln / RECEIPTS[1], folder):
        if fs_path(d).is_symlink():
            raise Refused(f"{d} is a link: the cook's receipt is not written through one")
    doc = {"format": 1, "tool": tool, "mod": str(mod), "recipe": recipe, "at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
           "files": dict(sorted(files.items()))}
    if tool != "impact":
        if v := kiln_version():
            doc["kiln"] = v
        if tid := tool_id():
            doc["tool_id"] = tid
    return write(folder / f"{key}.json", (json.dumps(doc, indent=1) + "\n").encode())
