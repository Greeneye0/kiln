# Building Kiln on Linux

Every Windows x64 binary in this repository cross-builds on Linux. No Visual Studio, no Windows VM.

```sh
native/build.sh [targets…]          # Kiln's native DLLs: proxy, core, services, plugins (incremental)
dotnet build managed/…              # managed side (see docs/kiln/modding/mdk.md)
cargo build                         # kilnctl, kiln-manage, the launcher backend (root Cargo workspace)
```

## Toolchain
| Need | Arch package / command |
|---|---|
| Rust + MSVC target | `rustup target add x86_64-pc-windows-msvc` |
| cargo-xwin (downloads the MSVC CRT + Windows SDK to `~/.cache/cargo-xwin/xwin`) | `cargo install cargo-xwin` |
| clang-cl, lld-link, llvm-rc, llvm-lib, llvm-mt, llvm-readobj | `clang lld llvm` |
| CMake + Ninja | `cmake ninja` |
| Node + bun (the launcher's frontend, vite) | `nodejs`, and [bun](https://bun.sh) |
| .NET SDK 10 (managed side) | `dotnet-sdk` |

Make sure `llvm-readobj` is also on `PATH` (used by `sigdb` and Linux build scripts).

The xwin cache only has the release CRT, so everything links the static release runtime (`/MT`). Verified Linux cross-build toolchain versions: `clang-cl` 23.1.5, `cargo-xwin` 0.23.1, MSVC CRT 14.44.17.14, and Windows SDK 10.0.26100.

## A fresh worktree
`tools/deploy-server.sh` (and `tools/client/client.sh deploy`) lay Kiln's private .NET runtime into `kiln/dotnet/` from
`.cache/dotnet-win-x64/root`. That folder is not in git, so a new worktree has none. Both scripts now run
`tools/package/fetch-dotnet.sh` themselves, before anything is built, when the cache is missing or is not the pinned .NET
(a message says so): a cached pinned zip is used as is, and nothing is downloaded when it is there, so the first deploy in a
worktree needs the network once and every later one does not. Before this, a fresh worktree built everything and then
stopped at the end with `rsync ... (code 23)` for the missing folder. Run `tools/package/fetch-dotnet.sh` by hand to
fetch it ahead (`--check` only verifies). `tools/lab/lab.sh` and `tools/labstart` keep nothing per worktree: they need the
machine's lab base, Wine prefix and GE-Proton (`docs/kiln/linux-server.md`, "Lab base"), and say which one is missing.

## What version a local build reports
A release says its own version (`0.2.0-dev.32.37`). A tree's committed `VERSION` is the working version `0.2.0-dev`, which
sorts below every release in semver, so a mod's `"kiln": ">=0.2.0-dev.32.36"` was refused by a local integration build.
A build of a committed tree now calls itself **the release it follows plus `.local`**: `0.2.0-dev.32.37.local`, from the
`**Current:** Kiln ...` line of `agent/skills/kiln-modding/references/versions.md` (the line a release's docs commit
updates), with the build's day and commit after it as for every build (`0.2.0-dev.32.37.local+20261211.1442dba`, in
`kiln.log`'s first line and `Kiln.Build`). Semver puts it above `0.2.0-dev.32.37` and below `0.2.0-dev.32.38`, so it
satisfies `>=0.2.0-dev.32.36` and `>=0.2.0-dev.32.37`, not a later release's range.

| Build | Version it reports |
|---|---|
| a release (its export's `VERSION` is `0.2.0-dev.32.37`, `0.2.0`, a quick fix `0.2.0-dev.32.37.1`) | exactly that, unchanged |
| a local build of a committed tree (`VERSION` is `0.2.0-dev`) | `<current release>.local`, e.g. `0.2.0-dev.32.37.local` |
| a tree whose versions.md line is missing or is not a numbered release (`TBD`, `0.2.0-dev`) | `VERSION` as it is, and every build warns (`version.sh build` and CMake on stderr, cargo, MSBuild) |
| a tree whose versions.md line names `VERSION`'s own stable release (`Kiln 1.0.0`, `VERSION` still `1.0.0-dev`) | the next patch's working version, `1.0.1-dev` (above `1.0.0`, so `>=1.0.0` takes it) |
| a tree whose versions.md line names another `X.Y.Z` than `VERSION` (after a stable release, `VERSION` raised) | `VERSION` as it is (already above that release) |

One rule, `tools/release/version.sh build`, so every place that stamps the version agrees: `native/cmake/kiln_version.cmake`
(the core's `KilnCore/1` marker, the proxy's marker, `kiln_build_stamp()`), kiln-sfi's stamp (it must equal the core's),
`tools/package/stage.sh` (`kiln-runtime.json`), `managed/KilnVersion.props` (the assemblies, `Kiln.Api`'s `Kiln.Build` stamp)
and `crates/kiln-manage/build_version.rs` (`kiln_manage::version()`, what `kiln` and `kilnctl` check `kiln` ranges against);
the last two cannot run a script, so they say the same in their own language. In Rust only the programs hold the version:
each one's `main.rs` hands it over in its first call (`kiln_stamp::version!()`; without it the program does not compile) and
the libraries ask `kiln_manage::version()`, so a new number compiles those few lines and no library. Tests: `python3 -I tools/release/test_version.py`
(version.sh, CMake and MSBuild on one table, `tools/release/testdata/effective-version.json`), `crates/kiln-manage/tests/contracts.rs`
(the Rust one on the same table), Kiln.Host.Tests `LocalBuildVersionTests` (the order, and this build's own version). The launcher's
own version (self-update) is not this one. A mod author who builds a lab server from a worktree needs no change: the lab reports a
version after the one the mod names.

Two things follow from "after the release". A game with a local runtime installed is not offered that release as an update
(`0.2.0-dev.32.37` is older than `0.2.0-dev.32.37.local`; the launcher compares versions first, `kiln_manage::bundle::compare`),
only the next one (`0.2.0-dev.32.38`); install the release from the Runtime page to go back to it. And a mod compiled against
a local tree's Kiln.Api carries `kilnBuild` `0.2.0-dev.32.37.local+...`, newer than a 32.37 runtime: on that runtime Kiln.Host
logs that the mod was built against a newer Kiln and the launcher names it on Play (it still loads; docs/kiln/modding/manifest.md,
`kilnBuild`), which is true when the tree has API the release lacks. Mods built with a released Kiln.Sdk are not affected.
