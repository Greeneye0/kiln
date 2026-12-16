# SPDX-License-Identifier: MIT
"""Run the Windows apphost, CLI and archive replacement controls on runner scratch."""
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import zipfile


def run(*args, capture=False):
    result = subprocess.run(args, text=True, stdout=subprocess.PIPE if capture else None)
    if result.returncode and result.stdout:
        print(result.stdout, file=sys.stderr, flush=True)
    result.check_returncode()
    return result.stdout


def verify(root):
    stage = root / "stage"
    companion = stage / "library-check"
    tools = root / "standalone CLI"
    tools.mkdir()
    selections = root / "example groups"
    os.environ.update(CARGO_INCREMENTAL="0", CARGO_PROFILE_DEV_DEBUG="0", CARGO_BUILD_JOBS="3")
    lines = run("cargo", "build", "--locked", "-p", "kiln-cli", "--bin", "kiln",
                "--message-format=json-render-diagnostics", capture=True)
    binary, = (row["executable"] for row in map(json.loads, lines.splitlines())
               if row.get("executable") and row["target"]["name"] == "kiln")
    shutil.copy2(binary, tools / "kiln.exe")
    # Publish a portable payload with the SDK's own Windows apphost.
    run("dotnet", "publish", "managed/Kiln.LibraryCheck", "-c", "Release", "-m:4",
        "--no-self-contained", "-p:UseAppHost=true", "-p:DebugType=none", "-p:DebugSymbols=false",
        "-p:AllowedReferenceRelatedFileExtensions=none", "--artifacts-path", root / "obj",
        "--nologo", "-v", "quiet", "-o", companion)
    for pattern in ("*.pdb", "*.xml"):
        for file in companion.glob(pattern):
            file.unlink()
    identity = json.loads(run(companion / "Kiln.LibraryCheck.exe", "--identity", capture=True))
    assert identity["blocksAvailable"] and identity["hooksAvailable"] and identity["bindingPin"] == "csharp/1/1/0.2.63", identity
    for command in ("finalize", "check"):
        run(sys.executable, "-I", "tools/package/library_check.py", command, "--repo", Path.cwd(),
            "--sdk", stage, "--version", identity["kiln"], "--platforms", "windows-x86_64")
    fixture = Path(__file__).with_name("local-selections.py")
    tests = runpy.run_path(str(fixture), init_globals={"TOOLS": tools, "OUT": selections})
    kiln = tests["kiln"]
    assert not kiln("checker", "--verify-bundle", expect=1)["ok"]
    with zipfile.ZipFile(stage / f"kiln-library-check-{identity['kiln']}.zip") as package:
        package.extractall(tools)
    checker = kiln("checker", "--verify-bundle")
    assert checker["platform"] == "windows-x86_64" and checker["manifestVerified"] and checker["hooksAvailable"], checker
    print("PASS Windows apphost, extracted SDK and copied CLI agree", identity, flush=True)
    for index, group in enumerate(("blocks", "prices", "orchard")):
        directory = selections / group
        run(sys.executable, "-I", "mods/samples/Community/Local/selection.py", "build", group, directory)
        tests["exercise"](directory / "libraries.lock.json", index)
    # This is a copy in the test workspace. The other archives stay intact.
    hooks = tools / "library-check/Kiln.Hooks.dll"
    hold = tools / "hooks-on-hold"
    hooks.rename(hold)
    try:
        unavailable = json.loads(run(hooks.with_name("Kiln.LibraryCheck.exe"), "--identity", capture=True))
        assert unavailable["hooksAvailable"] is False, unavailable
        assert "Kiln.Hooks.dll" in kiln("checker", "--verify-bundle", expect=1)["error"]["message"]
    finally:
        hold.rename(hooks)
    (tools / "library-check/Kiln.Blocks.dll").unlink()
    assert "Kiln.Blocks.dll" in kiln("checker", "--verify-bundle", expect=1)["error"]["message"]
    print("PASS Windows missing-service refusal")


if __name__ == "__main__":
    if sys.platform != "win32":
        raise SystemExit("Use tools/run exec with --need windows.")
    with tempfile.TemporaryDirectory(dir=os.environ["KILN_OUT"], prefix="wc-") as scratch:
        verify(Path(scratch))
    case = "An_identity_only_handle_does_not_block_a_rename"
    result = run("dotnet", "test", "managed/tests/Kiln.Host.Tests", "-c", "Release", "-m:4", "--nologo",
                 "-v", "quiet", "--filter", f"FullyQualifiedName~{case}",
                 "--logger", "console;verbosity=normal", capture=True)
    print(result)
    assert len([line for line in result.splitlines() if "  Passed " in line and case in line]) == 1
