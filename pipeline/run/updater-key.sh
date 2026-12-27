# Sourced: key = a file with the updater's public key, as it is built into the launcher.
key=$TMPDIR/embedded.pub
python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' launcher/src-tauri/tauri.conf.json >"$key"
