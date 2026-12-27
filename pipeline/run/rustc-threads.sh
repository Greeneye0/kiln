#!/usr/bin/env bash
# bash, not sh: Debian's sh drops an environment name with a hyphen, and CARGO_BIN_EXE_kiln-launcher is one that tests are compiled with.
# Cargo's RUSTC_WORKSPACE_WRAPPER for tests that nobody ships: rustc with several threads in its front end for Kiln's two big crates, each of
# which is one unit and most of the time one thread (kiln-manage: 46 s instead of 75). The option is still an unstable one, so whenever that
# compile ends badly or hangs, the ordinary one decides.
rustc=$1
shift
case " $* " in
  *" --crate-name kiln_manage "* | *" --crate-name kiln_launcher_lib "*)
    # The ordinary checks must still catch unstable source on stable Rust. Bootstrap is for the compiler option
    # alone. Without the empty allowlist, even #![feature(never_type)] would pass in these two crates.
    flags=("-Zthreads=${CARGO_BUILD_JOBS:-4}")
    [[ -z ${KILN_RUSTC_STABLE:-} ]] || flags+=(-Zallow-features=)
    RUSTC_BOOTSTRAP=1 timeout 300 "$rustc" "$@" "${flags[@]}" && exit
    echo "rustc-threads.sh: once more without threads" >&2 ;;
esac
exec "$rustc" "$@"
