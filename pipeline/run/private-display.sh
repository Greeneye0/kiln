# Sourced: an X server of this step's own, DISPLAY set to it. It takes a free number by itself: several steps start one at the same moment.
Xvfb -displayfd 3 -screen 0 1280x800x24 -nolisten tcp 3>"$TMPDIR/display" >"$TMPDIR/xvfb.log" 2>&1 &
xvfb=$!
trap 'kill "$xvfb" 2>/dev/null || true' EXIT
for ((i = 0; i < 200; i++)); do
  [[ ! -s $TMPDIR/display ]] && kill -0 "$xvfb" 2>/dev/null || break
  sleep 0.1
done
if [[ ! -s $TMPDIR/display ]]; then
  echo "Xvfb gave no display within 20 seconds:"; cat "$TMPDIR/xvfb.log"
  echo '{"verdict": "INFRA", "message": "Xvfb gave no display within 20 seconds"}' >"$PIPE_REPORT"
  exit 1
fi
DISPLAY=:$(<"$TMPDIR/display")
export DISPLAY
