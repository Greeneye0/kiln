#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""From the staged runtime (runtime-stage) to the zip that a release ships, with the signatures in between.

    release-stage.py split    adds the licences, takes the debug symbols of Kiln's native code out, and lays apart what is to be signed:
                              unsigned/ (Kiln's own Windows files), rest/ (all others), symbols/, and THIRD-PARTY-NOTICES.txt
    release-stage.py names    (a check) are the DLLs that the sources make on the list of what a release signs? split asks again with the real files, but
                              that is in the middle of a release
    release-stage.py join     puts signed/ (sign.py runtime) and rest/ together again, and zips them: release/runtime/kiln-runtime-VERSION.zip

A name in unsigned/, rest/ and signed/ begins with its component, as in the stage."""
import glob
import os
import re
import shutil
import subprocess
import sys

NAMES = "pipeline/run/signed-names.txt"
EML_INSPECT, SHROUDFORGE = "eml/kiln/tools/eml-inspect", "shroudforge/kiln/plugins/shroudforge"


def stop(text):
    sys.exit(f"release-stage: {text}")


def need(name):
    return os.environ.get(name) or stop(f"{name} is not set: `pipe run release` sets it from the release's data file")


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def files(root):
    return sorted(os.path.relpath(os.path.join(d, n), root) for d, _, names in os.walk(root) for n in names)


def is_program(path):
    """What a release signs: every DLL and program but Microsoft's own .NET runtime, which has their signatures."""
    return path.lower().endswith((".dll", ".exe")) and "/kiln/dotnet/" not in f"/{path}"


def notices(stage, version):
    """The notices of notices.sh with the release's version, and the licences that lie in the runtime itself."""
    out = [read(f"{os.environ['PIPE_DEP']}/notices/notices.txt").replace("@VERSION@", version)]
    if os.path.isfile(f"{stage}/eml/kiln/plugins/kiln-eml.dll"):
        what = "kiln-eml and its archive inspector (kiln/tools/eml-inspect)" if os.path.isdir(f"{stage}/{EML_INSPECT}") else "kiln-eml"
        out.append(f"\n{what} corresponding source: source/kiln-{version}-src.tar.gz, directory gpl/kiln-eml/.\n")
    sf = f"{stage}/{SHROUDFORGE}"
    if os.path.isdir(sf):   # the GPL-3 component's notice; its own licences ship in its LICENSES folder
        pin = read("third_party/shroudforge.commit").strip()
        out.append(f'\nShroudForge runtime (component "shroudforge", kiln/plugins/shroudforge/)\n{read(f"{sf}/NOTICE.txt")}')
        out += [f"\n--- {n}\n{read(f'{sf}/LICENSES/{n}')}" for n in sorted(os.listdir(f"{sf}/LICENSES"), key=str.lower)]
        out.append(f"Corresponding source: source/shroudforge-kiln-{pin[:12]}-src.tar.gz in this release, and\n"
                   f"https://github.com/frostdev-ops/shroudforge at commit {pin}.\n")
    lua = f"{stage}/emf/kiln/plugins/emf-lua"
    if os.path.isdir(lua):
        out.append(f'\nEMF Lua host (component "emf", kiln/plugins/emf-lua/)\n{read(f"{lua}/SOURCE.txt")}')
        out += [f"\n--- {n}\n{read(f'{lua}/{n}')}" for n in ("EMF-LICENSE.txt", "Lua-LICENSE.txt")]
    return "".join(out)


def listed():
    return {x for x in read(NAMES).split("\n") if x and not x.startswith("#")}


def names():
    lab = set(re.findall(r"--exclude='(kiln-[a-z0-9-]+)\.\*'", read("tools/package/stage.sh")))   # built, and never in a runtime
    made = {f"kiln/host/{os.path.basename(p)[:-len('.csproj')]}.dll": p for p in glob.glob("managed/services/*/*.csproj")}
    for kind in ("service", "plugin"):
        for p in glob.glob(f"native/{kind}s/*/CMakeLists.txt"):
            made |= {f"kiln/{kind}s/kiln-{n}.dll": p for n in re.findall(rf"^\s*kiln_{kind}\(([a-z0-9-]+)", read(p), re.M) if f"kiln-{n}" not in lab}
    kinds = {os.path.dirname(x) for x in made}
    if len(kinds) != 3:
        stop(f"no DLL found but in {', '.join(sorted(kinds)) or 'no folder'}: this check does not know any more how the sources name them")
    lacks = sorted(made.keys() - listed())
    if lacks:
        stop("a release would stop at files that it does not know as Kiln's own:\n" + "\n".join(f"  {x} ({made[x]})" for x in lacks) + f"\nAdd them to {NAMES} (sorted)")
    print(f"{len(made)} DLLs of services and plugins, each on the list")


def split():
    out, stage = os.environ["PIPE_OUT"], f"{os.environ['PIPE_DEP']}/runtime-stage"
    known = listed()
    text = notices(stage, need("KILN_RELEASE_VERSION"))
    for name in ("THIRD-PARTY-NOTICES.txt", "rest/core/kiln/THIRD-PARTY-NOTICES.txt"):
        os.makedirs(os.path.dirname(f"{out}/{name}"), exist_ok=True)
        with open(f"{out}/{name}", "w", encoding="utf-8") as f:
            f.write(text)
    shutil.copyfile("LICENSE", f"{out}/rest/core/kiln/LICENSE.txt")
    names, symbols, signed = files(stage), 0, set()
    for name in names:
        to = "rest"
        if is_program(name):
            to = "unsigned"
            signed.add(name.partition("/")[2])
        elif name.endswith(".xml") and name[:-4] + ".dll" in names:
            with open(f"{stage}/{name}", "rb") as f:
                if b"<doc>" in f.read():   # the SDK keeps the XML documentation
                    continue
        elif name.endswith(".pdb") and name[:-4] + ".dll" in names:
            with open(f"{stage}/{name[:-4]}.dll", "rb") as f:
                dll = f.read()
            if b"RSDS" in dll and b"LLD" in dll:   # the native code's: kept for crash reports of this build, not shipped
                to, symbols = "symbols", symbols + 1
        os.makedirs(os.path.dirname(f"{out}/{to}/{name}"), exist_ok=True)
        shutil.copy2(f"{stage}/{name}", f"{out}/{to}/{name}")
    if signed - known:
        stop(f"the runtime has Windows files that no release signed before: {', '.join(sorted(signed - known))}\n"
             f"  If they are Kiln's own, add them to {NAMES} (sorted). Nothing else gets Kiln's signature.")
    if known - signed:
        print(f"release-stage: in {NAMES}, but not in this runtime: {', '.join(sorted(known - signed))}")
    if not symbols:
        stop("no debug symbols beside the native DLLs: a crash of this build could never be read")
    print(f"release-stage: {len(signed)} files to sign, {symbols} files with debug symbols kept out of the release")


def join():
    dep, version = os.environ["PIPE_DEP"], need("KILN_RELEASE_VERSION")
    src, stage, work = f"{os.environ['TMPDIR']}/src", f"{os.environ['TMPDIR']}/stage", os.environ["TMPDIR"]
    wanted = {f"{dep}/sign-runtime/signed/{n}" for n in files(f"{dep}/release-stage/unsigned")}
    have = {f"{dep}/sign-runtime/signed/{n}" for n in files(f"{dep}/sign-runtime/signed")}
    if wanted != have:
        stop(f"signed/ does not have the files of unsigned/: {', '.join(sorted(os.path.basename(x) for x in wanted ^ have)[:10])}")
    for part in (f"{dep}/release-stage/rest", f"{dep}/sign-runtime/signed"):
        shutil.copytree(part, stage, dirs_exist_ok=True)
        subprocess.run(["chmod", "-R", "u+w", stage], check=True)   # what lies in $PIPE_DEP is read only, its folders too
    shutil.copytree(".", src, symlinks=True)
    subprocess.run(["chmod", "-R", "u+w", src], check=True)
    with open(f"{src}/VERSION", "w", encoding="utf-8") as f:
        f.write(version + "\n")
    tool = [sys.executable, "-I", f"{src}/tools/sfi/sfi_stage.py"]
    # each version.json binds its helper's SHA-256 (the launcher and kilnctl refuse a helper that does not match), and signing changed
    # the Windows one
    for platform in sorted(os.listdir(f"{stage}/{EML_INSPECT}")):
        if subprocess.run([*tool, "version", src, f"{stage}/{EML_INSPECT}/{platform}", platform]).returncode:
            stop(f"kiln-eml's archive inspector: cannot write {platform}/version.json")
    if subprocess.run([*tool, "check", src, stage]).returncode:
        stop("the sfi component or kiln-eml's archive inspector is incomplete after signing (see above)")
    commit, when = os.environ["PIPE_COMMIT"], os.environ["PIPE_DATE"]
    kilnctl, = [f"{dep}/{d}/cli/kilnctl" for d in os.listdir(dep) if os.path.isfile(f"{dep}/{d}/cli/kilnctl")]
    subprocess.run([kilnctl, "bundle", "create", stage, "--out", f"{work}/dist", "--git", commit[:7], "--epoch", when], check=True)
    made, = os.listdir(f"{work}/dist")
    beta = os.environ.get("KILN_BUILD_BETA")
    ending = f".beta.{beta}" if beta else ""
    if not re.fullmatch(re.escape(f"kiln-runtime-{version}+") + r"[0-9]+\." + commit[:7] + re.escape(ending + ".zip"), made) and made != f"kiln-runtime-{version}.zip":
        stop(f"kilnctl made {made}, and this is the release {version} of {commit[:7]}")
    # Kiln is the universal loader: every compatibility plugin must be in the runtime, in a default component for both sides. plugins.py asks
    # whether ShroudForge's source is checked out, by its build script (runtime-stage.sh does the same)
    if os.path.isfile(f"{stage}/{SHROUDFORGE}/shroudforge-runtime.dll"):
        os.makedirs(f"{src}/third_party/shroudforge/kiln", exist_ok=True)
        os.close(os.open(f"{src}/third_party/shroudforge/kiln/build.sh", os.O_CREAT | os.O_WRONLY, 0o755))
    if subprocess.run([sys.executable, "-I", f"{src}/tools/release/lib/plugins.py", "check", "--src", src, f"{work}/dist/{made}"]).returncode:
        stop("the runtime misses plugins (see above)")
    os.makedirs(f"{os.environ['PIPE_OUT']}/release/runtime")
    shutil.copyfile(f"{work}/dist/{made}", f"{os.environ['PIPE_OUT']}/release/runtime/kiln-runtime-{version}.zip")


if __name__ == "__main__":
    {"names": names, "split": split, "join": join}.get(" ".join(sys.argv[1:]), lambda: sys.exit(__doc__))()
