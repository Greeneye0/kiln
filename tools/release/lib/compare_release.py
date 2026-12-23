#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""compare_release.py A B [--names-only] [--show=N]: is release folder B the same release as A, built elsewhere? For
checking a build of tools/release/remote-build.sh (or KILN_BUILD_REMOTE=win1) against one of this PC, same commit and version.

Per file of both folders (a name in one only is a difference):
  identical            the same bytes
  pe-equivalent        a PE file (.exe .dll) equal once its Authenticode signature is cut off and what lib/pe_equiv.py
                       blanks (COFF time stamp, checksum, debug directory: PDB id and path; MVID) is blanked
  members-equivalent   an archive (.zip .nupkg .vsix .kiln, .tar.gz/.tgz, .tar.zst, .deb, an AppImage's squashfs, an NSIS setup
                       unpacked with 7z) whose member lists are equal and whose members are equivalent by these rules. The
                       program in front of an AppImage's or a setup's files is a member too: "(the program itself)"
  signature            .sig (an updater signature: a new one per signing run) - expected to differ
  derived              SHA256SUMS, latest.json (the manifests hold the .sig), README.txt and nexus/README.txt (sizes,
                       SHA-256 of signed files), kiln.gametypes.json (its DLL's MVID) - compared after dropping
                       those parts
  DIFFERENT            anything else
A direct launcher holds the hashes of the signed runtime it downloads, so its program is DIFFERENT between two signed builds.
Every file and archive member that is not byte for byte the same is printed with its class (members of an archive below it).
Exit 0 when nothing is DIFFERENT. Reads only; unpacks AppImages and setups into a temporary folder."""
import io, json, os, re, shutil, struct, subprocess, sys, tarfile, tempfile, zipfile
from collections import Counter
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import pe_equiv

stats = Counter()
problems = []
pdbs = []
notes = []   # (name, class) of everything that is not identical, members before their archive

def is_pe(name, data):
    return name.lower().endswith((".dll", ".exe")) and data[:2] == b"MZ"

def pe_same(a, b):
    try:
        return pe_equiv.normalize(pe_equiv.unsigned(a)) == pe_equiv.normalize(pe_equiv.unsigned(b))
    except Exception:
        return False

def zip_members(data):
    z = zipfile.ZipFile(io.BytesIO(data))
    return {i.filename: z.read(i) for i in z.infolist() if not i.is_dir()}

def tar_members(data):
    t = tarfile.open(fileobj=io.BytesIO(data))
    return {m.name: t.extractfile(m).read() for m in t.getmembers() if m.isfile()}

def zst_members(data):
    return tar_members(subprocess.run(["zstd", "-dcq"], input=data, stdout=subprocess.PIPE, check=True).stdout)

def ar_members(data):
    assert data[:8] == b"!<arch>\n"
    out, p = {}, 8
    while p + 60 <= len(data):
        h = data[p:p + 60]
        name = h[:16].decode().strip().rstrip("/")
        size = int(h[48:58].decode().strip())
        out[name] = data[p + 60:p + 60 + size]
        p += 60 + size + (size & 1)
    return out

def deb_members(data):
    out = {}
    for n, d in ar_members(data).items():
        if n.startswith(("data.tar", "control.tar")):
            for m, b in tar_members(d).items():
                out[f"{n.split('.')[0]}/{m}"] = b
        else:
            out[n] = d
    return out

def unpack_dir(root):
    out = {}
    for d, _, files in os.walk(root):
        for n in files:
            p = os.path.join(d, n)
            if os.path.islink(p):
                out[os.path.relpath(p, root)] = b"->" + os.readlink(p).encode()
            elif os.path.isfile(p):
                out[os.path.relpath(p, root)] = open(p, "rb").read()
    return out

PROGRAM = "(the program itself)"

def elf_program(b):
    """An AppImage's runtime, without the MD5 of the whole file that its section .digest_md5 holds."""
    b = bytearray(b)
    shoff, size, n, names = struct.unpack_from("<Q", b, 0x28)[0], *struct.unpack_from("<HHH", b, 0x3A)
    sec = [struct.unpack_from("<IIQQQQ", b, shoff + i * size) for i in range(n)]
    for name, _, _, _, off, length in sec:
        s = sec[names][4] + name
        if bytes(b[s:b.index(0, s)]) == b".digest_md5":
            b[off:off + length] = bytes(length)
    return bytes(b)

def pe_program(b):
    """A setup up to the end of its last section: what stands before the packed files."""
    b = pe_equiv.normalize(pe_equiv.unsigned(b))
    pe = struct.unpack_from("<I", b, 0x3C)[0]
    n, opt = struct.unpack_from("<H", b, pe + 6)[0], struct.unpack_from("<H", b, pe + 20)[0]
    return b[:max(sum(struct.unpack_from("<II", b, pe + 24 + opt + 40 * i + 16)) for i in range(n))]

def appimage_members(path, tmp):
    import release  # lib/release.py: where the squashfs starts
    off = release.appimage_offset(path)
    dst = tempfile.mkdtemp(dir=tmp)
    subprocess.run(["unsquashfs", "-q", "-n", "-o", str(off), "-d", os.path.join(dst, "r"), path], check=True, stdout=subprocess.DEVNULL)
    m = unpack_dir(os.path.join(dst, "r"))
    m[PROGRAM] = elf_program(open(path, "rb").read(off))
    shutil.rmtree(dst)
    return m

def nsis_members(path, tmp):
    dst = tempfile.mkdtemp(dir=tmp)
    subprocess.run(["7z", "x", "-y", "-bso0", "-bsp0", f"-o{dst}", path], check=True)
    m = unpack_dir(dst)
    m[PROGRAM] = pe_program(open(path, "rb").read())
    shutil.rmtree(dst)
    return m

def derived(name, a, b):
    """Text whose differing parts follow from signatures and MVIDs: compared without them (None: not such a file)."""
    base = os.path.basename(name)
    if base in ("SHA256SUMS",) or name.endswith("/SHA256SUMS"):
        drop = lambda t: "\n".join(l for l in t.splitlines() if not re.search(r"\.(sig|exe|AppImage|zip|tar\.zst)$|setup|kiln-launcher", l))
    elif base == "latest.json":
        def drop(t):
            j = json.loads(t)
            for p in (j.get("platforms") or {}).values():
                p.pop("signature", None)
            return json.dumps(j, sort_keys=True)
    elif base == "README.txt":
        drop = lambda t: re.sub(r"[0-9a-f]{64}", "<sha256>", re.sub(r"\d+(\.\d+)?\s*(MB|KB)", "<size>", t))
    elif base == "kiln.gametypes.json":
        def drop(t):
            j = json.loads(t); j.pop("mvid", None); return json.dumps(j, sort_keys=True)
    else:
        return None
    try:
        return drop(a.decode("utf-8")) == drop(b.decode("utf-8"))
    except Exception:
        return False

def compare(name, a, b, tmp, a_path=None, b_path=None, top=False):
    """True when a and b are the same release file by the rules above; records the category of top-level files."""
    def mark(cat):
        if top:
            stats[cat] += 1
        if cat != "identical":
            notes.append((name, cat))
        return cat != "DIFFERENT"
    low = name.lower()
    if a == b:
        if not top:
            stats["members identical"] += 1
        return mark("identical")
    if low.endswith(".sig"):
        return mark("signature")
    if low.endswith(".pdb"):
        pdbs.append(name)
        return mark("pdb-differs")
    d = derived(name, a, b)
    if d is not None:
        if not d:
            problems.append(f"{name}: differs beyond signatures, sizes and MVIDs")
        return mark("derived" if d else "DIFFERENT")
    if is_pe(name, a) and is_pe(name, b):
        if pe_same(a, b):
            if not top:
                stats["members pe-equivalent"] += 1
            return mark("pe-equivalent")
        # an NSIS setup is a PE stub with the payload behind it
        if low.endswith("setup.exe") and a_path and b_path and shutil.which("7z"):
            return mark("members-equivalent" if members(name, nsis_members(a_path, tmp), nsis_members(b_path, tmp), tmp) else "DIFFERENT")
        problems.append(f"{name}: PE files differ beyond signature, time stamp, checksum, debug directory and MVID")
        return mark("DIFFERENT")
    try:
        if low.endswith((".zip", ".nupkg", ".vsix", ".kiln", ".kilnpack")):
            ma, mb = zip_members(a), zip_members(b)
        elif low.endswith((".tar.gz", ".tgz", ".tar")):
            ma, mb = tar_members(a), tar_members(b)
        elif low.endswith(".tar.zst"):
            ma, mb = zst_members(a), zst_members(b)
        elif low.endswith(".deb"):
            ma, mb = deb_members(a), deb_members(b)
        elif low.endswith(".appimage") and a_path and b_path:
            ma, mb = appimage_members(a_path, tmp), appimage_members(b_path, tmp)
        else:
            problems.append(f"{name}: differs")
            return mark("DIFFERENT")
    except Exception as e:
        problems.append(f"{name}: cannot unpack ({e})")
        return mark("DIFFERENT")
    return mark("members-equivalent" if members(name, ma, mb, tmp) else "DIFFERENT")

def members(name, ma, mb, tmp):
    ok = True
    if set(ma) != set(mb):
        problems.append(f"{name}: members differ: only in A {sorted(set(ma) - set(mb))[:20]}, only in B {sorted(set(mb) - set(ma))[:20]}")
        ok = False
    for m in sorted(set(ma) & set(mb)):
        ok &= compare(f"{name}!{m}", ma[m], mb[m], tmp)
    return ok

def files(root):
    out = []
    for d, dirs, fs in os.walk(root):
        dirs.sort()
        for n in sorted(fs):
            out.append(os.path.relpath(os.path.join(d, n), root))
    return out

def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    names_only = "--names-only" in sys.argv
    show = 40
    for a in sys.argv[1:]:
        if a.startswith("--show="):
            show = int(a.split("=", 1)[1])
    if len(args) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    A, B = args
    fa, fb = files(A), files(B)
    if set(fa) != set(fb):
        problems.append(f"file lists differ: only in A {sorted(set(fa) - set(fb))}, only in B {sorted(set(fb) - set(fa))}")
    common = sorted(set(fa) & set(fb))
    print(f"{len(fa)} files in A, {len(fb)} in B, {len(common)} in both")
    if names_only:
        for p in problems:
            print("DIFFERENT: " + p)
        return 1 if problems else 0
    tmp = tempfile.mkdtemp(prefix="compare-release-")
    try:
        per_dir = Counter()
        for rel in common:
            pa, pb = os.path.join(A, rel), os.path.join(B, rel)
            if os.path.getsize(pa) == os.path.getsize(pb) and open(pa, "rb").read() == open(pb, "rb").read():
                stats["identical"] += 1
                continue
            before = len(problems)
            compare(rel, open(pa, "rb").read(), open(pb, "rb").read(), tmp, pa, pb, top=True)
            if len(problems) > before:
                per_dir[rel.split(os.sep)[0]] += 1
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print("top-level files: " + ", ".join(f"{k} {v}" for k, v in sorted(stats.items()) if not k.startswith("members")))
    print("archive members: " + ", ".join(f"{k} {v}" for k, v in sorted(stats.items()) if k.startswith("members")) + f", pdb differs {len(pdbs)}")
    for n, cat in notes[:show * 10]:
        print(f"  {cat:20} {n}")
    for p in problems[:show]:
        print("DIFFERENT: " + p)
    if len(problems) > show:
        print(f"... {len(problems) - show} more")
    return 1 if problems else 0

if __name__ == "__main__":
    sys.exit(main())
