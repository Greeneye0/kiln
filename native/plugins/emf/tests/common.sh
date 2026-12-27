# Sourced by kiln-emf's host test parts (the *_test.sh beside it that source it; run.sh starts them all): the folders,
# and native/core/tests/par.sh, which runs the programs of a part side by side.
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/emf-host-test
mkdir -p "$out"
. "$here/../../../core/tests/par.sh"
