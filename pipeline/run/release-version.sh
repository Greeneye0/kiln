# Sourced: version = the version of the release folder, from the runtime zip that its SHA256SUMS lists. name = what the release is called: the
# same, but for a test build, whose launchers alone carry its number (1.0.0-beta.2 has the runtime 1.0.0).
version=$(sed -n 's|^[0-9a-f]\{64\}  runtime/kiln-runtime-\(.*\)\.zip$|\1|p' "$PIPE_IN/release/SHA256SUMS")
[[ -n $version && $version != *$'\n'* ]] || {
  echo "SHA256SUMS must list exactly one runtime/kiln-runtime-<version>.zip; it lists: ${version:-none}"
  exit 1
}
name=$(sed -n 's|^[0-9a-f]\{64\}  linux/kiln-launcher_\(.*\)_amd64\.AppImage$|\1|p' "$PIPE_IN/release/SHA256SUMS")
[[ $name =~ ^${version//./\\.}-beta\.[1-9][0-9]*$ ]] || name=$version
