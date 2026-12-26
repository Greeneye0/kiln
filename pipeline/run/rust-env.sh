# shellcheck shell=bash
# SPDX-License-Identifier: MIT
# What the steps of the Rust programs share (rust-deps.sh, rust.sh, rust-stamped.sh): sourced with the system, linux or windows.
#
# One compile in three parts, each a step of its own. All three make the same cargo calls with the same settings, so each finds
# what the one before it made:
#   rust-deps      every crate of others        again only for another Cargo.lock, a manifest of ours, the image
#   rust           Kiln's own libraries         again for a changed source or a file they embed (the list: rust-sources)
#   rust-stamped   the four programs            again for every version and commit
# What a part has not got yet is an empty file in its place (rust-stubs.py), and what cargo made of an empty file is removed
# again (cargo clean). So nothing of ours is ever judged by cargo from the time of a file: it is there from a step whose key
# holds its sources, or it is compiled.
. pipeline/run/runtime-env.sh
system=${1:?linux or windows}
export KILN_RUST=$system CARGO_TERM_COLOR=never CARGO_INCREMENTAL=0
# The commit's date is for no Rust program, and it must not be here: the crates that compile C (cc: ring, zstd) are made again for
# another one, and with them kiln-manage. The steps before the programs have no commit, so that was every time.
unset SOURCE_DATE_EPOCH
export KILN_COOK_HELPERS=$CARGO_TARGET_DIR/cook-helpers   # rust.sh fills it, rust-stamped.sh finds it in what rust.sh made
case $system in
  linux) cargo_build=(cargo build) cargo_clean=(cargo clean) made=$CARGO_TARGET_DIR/release x= ;;
  windows)
    steady_links
    win=x86_64-pc-windows-msvc
    cargo_build=(cargo xwin build --target $win) cargo_clean=(cargo clean --target $win) made=$CARGO_TARGET_DIR/$win/release x=.exe ;;
  *) echo "rust: unknown system $system" >&2; exit 2 ;;
esac
cd "$src"
if [[ -f $PIPE_DEP/rust-sources/sources.tar ]]; then tar -xf "$PIPE_DEP/rust-sources/sources.tar"; fi   # rust-deps has none
repo=$src
. tools/launcher/shipped-runtime.sh   # nexus_features: the launcher's features but the self-update

# The release's calls (tools/release/release.sh, "kilnctl and kiln"; Tauri's own for the launcher, which adds custom-protocol).
# The command-line programs and the launcher want kiln-manage with other features, so it is compiled twice. Never a third time:
# the launcher's library is the same for both kinds (tools/launcher/test_one_library.py).
programs=(-p kilnctl -p kiln-cli)
direct=(-p kiln-launcher --features tauri/custom-protocol)
nexus=(-p kiln-launcher --no-default-features --features "$(nexus_features),tauri/custom-protocol")
compile() { "${cargo_build[@]}" --release --locked --offline "$@" 2>&1 | tee -a "$work/cargo.log"; }

# Into the step's report: what cargo compiled here, and how often each package of ours (`pipe status --json`, facts.compiled).
# PACKAGE=TIMES: red unless it was so often.
compiled() { # [PACKAGE=TIMES...]
  python3 pipeline/run/rust-stubs.py compiled "$work/cargo.log" "$@" >"$PIPE_REPORT"
  cat "$PIPE_REPORT"
}

# What another step brings, by what is in it, not by its name: a release has steps of its own with the signed sound helper
# (sign-cook-helper, rust-windows-signed) beside those with the unsigned one. Exactly one of the two may be among a step's deps.
brought() { # PATTERN below $PIPE_DEP
  local found
  mapfile -t found < <(compgen -G "$PIPE_DEP/$1")
  ((${#found[@]} == 1)) || { echo "rust: ${#found[@]} of this step's deps have $1, not one" >&2; return 1; }
  printf '%s\n' "${found[0]}"
}

# The folder of an earlier part. All its files get one time, now: later than every source, earlier than all that is compiled next.
take() { # target.tar.zst...
  local tar
  mkdir -p "$CARGO_TARGET_DIR"
  for tar in "$@"; do tar --zstd -xf "$tar" -C "$CARGO_TARGET_DIR"; done
  touch "$work/taken"
  find "$CARGO_TARGET_DIR" -exec touch -h -r "$work/taken" {} +
  sleep 0.05
}

# What this part made, without what it had taken. The same bytes for the same files: names sorted, no times, no owners.
give() {
  local new=()
  [[ ! -e $work/taken ]] || new=(-newer "$work/taken")
  (cd "$CARGO_TARGET_DIR" && find . -type f "${new[@]}" ! -name .cargo-lock ! -name .rustc_info.json -print0 | LC_ALL=C sort -z) >"$work/files"
  [[ -s $work/files ]] || { echo "rust: nothing was compiled" >&2; exit 1; }
  tar -C "$CARGO_TARGET_DIR" --null --no-recursion -T "$work/files" --format=gnu --owner=0 --group=0 --numeric-owner --mtime=@0 \
    --mode=u+w,go-w --hard-dereference -cf - | zstd -q -3 -T4 -o "$PIPE_OUT/target.tar.zst"
}
