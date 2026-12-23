#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The rented machine's side of a release build (tools/release/remote-build.sh, which runs this through tools/run there;
# docs/kiln/launcher/releasing.md, "Building on a rented machine"). Never run it on the PC.
#   remote-vm.sh prepare USER                 the toolchain in the PC's versions, once per machine; every download is
#                                             checked against the sum below. Prints what the PC still has to send.
#   remote-vm.sh build USER NAME              release.sh with the PC's environment (/srv/kiln-release/NAME/in/env, args: sent
#                                             by the PC): HOME is /home/USER as on the PC (made here), --work and
#                                             KILN_GLIBC_DIR are the PC's paths, so every path a build writes into a file is
#                                             the PC's. No key is here: signatures come from the PC (sign-relay.sh).
set -euo pipefail
base=/srv/kiln-release sdk=/srv/kiln-release/sdk
# the PC's versions (remote-build.sh compares them with the PC before it starts anything)
LLVM=23.1.5 LLVM_SHA=f72edb0b36580ece7f52e23858f00c18fad4e87395ea7ad05d7e55c39f8fc78a
DOTNET=10.0.114 DOTNET_SHA512=65d2ea31a31e2fc7e677aad7ac84a42f85dd8383cdd9060f75c469ac553a08fce18c1cb76db92ab0ae84505c72278fd55568f46d6595e6a121d2fd9f0bd024df
CMAKE=4.5.1 CMAKE_SHA=83b71181fb62b4fe8f26067a9321448572e7a43bd04ff6c7f54a24c33698f16d
NINJA=1.13.2 NINJA_SHA=5749cbc4e668273514150a80e387a957f933c6ed3f5f11e03fb30955e2bbead6
# checks.sh installs the Windows setups and runs the launcher's self-test under Wine: Ubuntu's Wine 9 crashes in it, so
# WineHQ's build of the PC's version (sums from its signed package lists), in a folder of its own beside the machine's.
WINE=11.23 WINE_DEBS=(
  "wine-staging-amd64 amd64 c0aa5cf2a5f5bb87e34299a519e18a5deefe48e4cac9c435fd6df4c207001b90"
  "wine-staging amd64 ce63839ed1e1217fdefe8194f73529ab4aaa318713eea9f6ee2b7c14d741aeac"
  "wine-staging-i386 i386 4136e836b4910ca74a4cfb2dda16e1c8344ad215c00ada218a3278bf02ad92a8")
# what `cargo` and `rustc` are on the PC, whatever RUSTUP_TOOLCHAIN says (mise's shims put its own version first; only a
# rust-toolchain.toml in the folder, as Enshwick's source has, goes before it: rust_wrappers): the Windows
# files of a release are built with it. The Linux files are built in the container, with the Dockerfile's RUST_VERSION.
RUST_WINDOWS=1.100.1
cmd=${1:-} home=/home/${2:-}
[[ ${2:-} =~ ^[a-z][a-z0-9_-]*$ && ($cmd == prepare || $cmd == build) ]] || { echo "usage: $0 prepare USER | build USER NAME" >&2; exit 2; }
if [[ ${3:-} == --versions ]]; then echo "$LLVM $DOTNET $CMAKE $RUST_WINDOWS"; exit 0; fi
say() { printf 'remote-vm: %s\n' "$*"; }
die() { printf 'remote-vm: %s\n' "$*" >&2; exit 3; }
runner_home=$HOME

fetch() { # URL SUM FILE: sha256 or sha512 by the sum's length
  curl -fsSL --retry 3 -o "$3" "$1" || return 1
  local t=sha256sum; ((${#2} == 128)) && t=sha512sum
  echo "$2  $3" | $t -c --quiet - || { rm -f "$3"; return 1; }
}
get_llvm() {
  [[ -f $sdk/llvm-$LLVM/ok ]] && return
  local d=$sdk/llvm-$LLVM f=$sdk/llvm.tar.xz
  rm -rf "$d" && mkdir -p "$d"
  fetch "https://github.com/llvm/llvm-project/releases/download/llvmorg-$LLVM/LLVM-$LLVM-Linux-X64.tar.xz" $LLVM_SHA "$f" || return 1
  xz -dc -T0 "$f" | tar -x -C "$d" --strip-components=1 --wildcards '*/bin/clang' '*/bin/clang-[0-9]*' '*/bin/clang-cl' \
    '*/bin/clang++' '*/bin/lld' '*/bin/lld-link' '*/bin/ld.lld' '*/bin/llvm-rc' '*/bin/llvm-lib' '*/bin/llvm-ar' '*/bin/llvm-mt' \
    '*/bin/llvm-ranlib' '*/bin/llvm-objcopy' '*/bin/llvm-strip' '*/bin/llvm-dlltool' '*/bin/llvm-cvtres' '*/bin/llvm-nm' \
    '*/bin/llvm-readobj' '*/bin/llvm-objdump' '*/bin/llvm-pdbutil' '*/lib/clang/*' || return 1
  rm -f "$f"
  "$d/bin/clang-cl" --version | head -1 | grep -qF "version $LLVM" && touch "$d/ok"
}
get_dotnet() {
  [[ -f $sdk/dotnet-$DOTNET/ok ]] && return
  local d=$sdk/dotnet-$DOTNET
  rm -rf "$d" && mkdir -p "$d"
  fetch "https://builds.dotnet.microsoft.com/dotnet/Sdk/$DOTNET/dotnet-sdk-$DOTNET-linux-x64.tar.gz" $DOTNET_SHA512 "$sdk/dotnet.tgz" || return 1
  tar -xzf "$sdk/dotnet.tgz" -C "$d" && rm -f "$sdk/dotnet.tgz" && touch "$d/ok"
}
get_cmake() {
  [[ -f $sdk/cmake-$CMAKE/ok ]] && return
  local d=$sdk/cmake-$CMAKE
  rm -rf "$d" && mkdir -p "$d/bin"
  fetch "https://github.com/Kitware/CMake/releases/download/v$CMAKE/cmake-$CMAKE-linux-x86_64.tar.gz" $CMAKE_SHA "$sdk/cmake.tgz" || return 1
  tar -xzf "$sdk/cmake.tgz" -C "$d" --strip-components=1 || return 1
  fetch "https://github.com/ninja-build/ninja/releases/download/v$NINJA/ninja-linux.zip" $NINJA_SHA "$sdk/ninja.zip" || return 1
  unzip -q -o "$sdk/ninja.zip" -d "$d/bin" && rm -f "$sdk/cmake.tgz" "$sdk/ninja.zip" && touch "$d/ok"
}
get_wine() {
  [[ -f $sdk/wine-$WINE/ok ]] && return
  local d=$sdk/wine-$WINE p n a sum
  rm -rf "$d" && mkdir -p "$d"
  for p in "${WINE_DEBS[@]}"; do
    read -r n a sum <<<"$p"
    fetch "https://dl.winehq.org/wine-builds/ubuntu/pool/main/w/wine-staging/${n}_$WINE~noble-1_$a.deb" "$sum" "$sdk/$n.deb" || return 1
    dpkg-deb -x "$sdk/$n.deb" "$d" && rm -f "$sdk/$n.deb" || return 1
  done
  [[ $("$d/opt/wine-staging/bin/wine" --version) == "wine-$WINE "* ]] && touch "$d/ok"
}
get_rust() {
  rustup run $RUST_WINDOWS rustc --version >/dev/null 2>&1 \
    && rustup target list --toolchain $RUST_WINDOWS --installed | grep -qx x86_64-pc-windows-msvc && return
  rustup toolchain install $RUST_WINDOWS --profile minimal --target x86_64-pc-windows-msvc --no-self-update >/dev/null 2>&1
}
get_apt() { # what checks.sh runs, and the PC's locale (sort orders)
  [[ -f $sdk/apt-ok ]] && return
  local apt=(sudo DEBIAN_FRONTEND=noninteractive NEEDRESTART_SUSPEND=1 apt-get)
  "${apt[@]}" update -q >/dev/null 2>&1 || true
  "${apt[@]}" install -y -q --no-install-recommends p7zip-full imagemagick rpm xvfb xauth dbus locales squashfs-tools fuse3 libfuse2t64 \
    docker.io docker-buildx acl libegl1 libgl1 libgbm1 libfontconfig1 libfribidi0 libharfbuzz0b libgtk-3-0t64 >"$sdk/apt.log" 2>&1 || return 1
  sudo locale-gen en_US.UTF-8 >/dev/null 2>&1 || return 1
  touch "$sdk/apt-ok"
}
ensure_docker() {
  docker info >/dev/null 2>&1 && return
  sudo systemctl start docker >/dev/null 2>&1 || true
  sudo setfacl -m "u:$(id -un):rw" /var/run/docker.sock && docker info >/dev/null 2>&1
}

# cargo, rustc, rustdoc in DIR, choosing the version as the PC's do; what cargo starts itself keeps cargo's version
rust_wrappers() { # DIR
  local t
  for t in cargo rustc rustdoc; do
    cat >"$1/$t" <<EOF
#!/bin/sh
if [ -z "\$KILN_RUST_PICKED" ]; then
  KILN_RUST_PICKED=$RUST_WINDOWS d=\$PWD
  while [ -n "\$d" ]; do
    if [ -f "\$d/rust-toolchain.toml" ]; then
      KILN_RUST_PICKED=\$(sed -n 's/^channel *= *"\(.*\)".*/\1/p' "\$d/rust-toolchain.toml"); break
    fi
    d=\${d%/*}
  done
  export KILN_RUST_PICKED
fi
RUSTUP_TOOLCHAIN=\$KILN_RUST_PICKED exec $runner_home/.cargo/bin/$t "\$@"
EOF
  done
  chmod 755 "$1"/{cargo,rustc,rustdoc}
}

if [[ $cmd == prepare ]]; then
  # (~/.local/state/kiln is there already: the runner's own setup makes it, as root, for a link of its own)
  own=("$base" "$sdk" "$home" "$home/.local" "$home/.local/state" "$home/.local/state/kiln")
  sudo mkdir -p "${own[@]}" && sudo chown "$(id -u):$(id -g)" "${own[@]}"
  exec {lk}>>"$sdk/.lock"; flock "$lk"
  t0=$SECONDS pids=() bad=0
  for p in llvm dotnet cmake wine rust apt; do { "get_$p" && say "$p ready ($((SECONDS - t0)) s)"; } & pids+=($!); done
  for p in "${pids[@]}"; do wait "$p" || bad=1; done
  ((bad == 0)) || die "a tool of the toolchain did not install (the ones not named above)"
  ensure_docker || die "docker does not answer"
  docker image ls --no-trunc --format 'have image {{.Repository}}:{{.Tag}}'
  say "prepared; $(df -h --output=avail / | tail -1 | tr -d ' ') free"
  exit 0
fi

name=${3:-}
[[ $name =~ ^[0-9A-Za-z.+-]+$ && -f $base/$name/in/env && -f $base/$name/in/args ]] || die "build USER NAME, after the PC sent $base/NAME/in"
mapfile -t args <"$base/$name/in/args"
mapfile -t pass <"$base/$name/in/env"   # NAME=value lines
for v in "${pass[@]}"; do case ${v%%=*} in KILN_VM_WORK|KILN_GLIBC_DIR|CARGO_BUILD_BUILD_DIR) declare "${v%%=*}=${v#*=}" ;; esac; done
for d in "llvm-$LLVM" "dotnet-$DOTNET" "cmake-$CMAKE" "wine-$WINE"; do [[ -f $sdk/$d/ok ]] || die "$d is missing: remote-vm.sh prepare first"; done
ensure_docker || die "docker does not answer"
work=${KILN_VM_WORK:?} glibc=${KILN_GLIBC_DIR:?} build_dir=${CARGO_BUILD_BUILD_DIR:-}
for d in "$work" "$glibc" ${build_dir:+"${build_dir%%/\{*}"}; do
  [[ $d == /mnt/?*/?* ]] || die "bad folder $d"
  [[ -d $d && -w $d ]] || { sudo mkdir -p "$d" && sudo chown "$(id -u):$(id -g)" "$d"; }
done
bin=$base/bin
mkdir -p "$bin" "$base/$name"
rust_wrappers "$bin"
printf '#!/bin/sh\nexec %s/.cargo/bin/rustup "$@"\n' "$runner_home" >"$bin/rustup"
for t in wine wineserver winepath; do printf '#!/bin/sh\nexec %s/opt/wine-staging/bin/%s "$@"\n' "$sdk/wine-$WINE" "$t" >"$bin/$t"; done
chmod 755 "$bin"/*
py=$(dirname "$(command -v python3)")
say "ShroudForge's source"
git submodule update --init --recursive -q third_party/shroudforge || die "cannot check out third_party/shroudforge"
# kiln-sfi is built with --offline, and the notices read shroudlink's crates the same way: on the PC they are in cargo's
# folder from earlier builds, here nothing is before the first one.
say "the crates of every Cargo.lock"
while read -r l; do
  for n in 1 2 3; do
    env -i HOME="$home" RUSTUP_HOME="$runner_home/.rustup" PATH="$bin:/usr/local/bin:/usr/bin:/bin" \
      cargo fetch -q --locked --manifest-path "${l%.lock}.toml" </dev/null && continue 2
  done
  die "cannot fetch the crates of $l"
done < <(git ls-files 'Cargo.lock' '*/Cargo.lock')
relay=$base/$name/relay
mkdir -p "$relay"/{req,resp}   # (the PC emptied it before this job started)
[[ -d $base/$name/in/tauri ]] && mkdir -p "$glibc/home/.cache/tauri" && rsync -a "$base/$name/in/tauri/" "$glibc/home/.cache/tauri/"
# Only what is named here and in in/env: nothing of the job's own settings (targets, package folders, job counts) gets in.
say "release.sh ${args[*]} ($(nproc) CPUs)"
rc=0
env -i HOME="$home" USER="$(id -un)" LOGNAME="$(id -un)" TERM=dumb RUSTUP_HOME="$runner_home/.rustup" \
  PATH="$bin:$sdk/llvm-$LLVM/bin:$sdk/dotnet-$DOTNET:$sdk/cmake-$CMAKE/bin:$home/.local/bin:$py:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin" \
  DOTNET_ROOT="$sdk/dotnet-$DOTNET" MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false \
  KILN_SIGN_RELAY="$relay" "${pass[@]}" \
  bash tools/release/release.sh "${args[@]}" --work "$work" --out "$base/$name/out" --no-nexus || rc=$?
say "release.sh exit $rc after $SECONDS s"
exit "$rc"
