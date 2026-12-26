# Sourced: version = the version of the release, from the name of the one runtime zip in its folder. The checks that source this can run
# while the rest of the folder is still being made, when there is no SHA256SUMS yet (release-version.sh reads that one).
version=$(cd "$PIPE_IN/release" && find runtime -maxdepth 1 -name 'kiln-runtime-*.zip' 2>/dev/null | sed 's|^runtime/kiln-runtime-\(.*\)\.zip$|\1|')
[[ -n $version && $version != *$'\n'* ]] || {
  echo "the release must hold exactly one runtime/kiln-runtime-<version>.zip; it holds: ${version:-none}"
  exit 1
}
# launcher FOLDER SUFFIX: the path of the one launcher file there with this end (_amd64.deb). It must carry this version; the launchers of a test
# build alone carry its number too (1.0.0-beta.2 has the runtime 1.0.0).
launcher() {
  local there file name
  there=$(cd "$PIPE_IN/release/$1" 2>/dev/null && find . -maxdepth 1 -name "kiln-launcher_*$2" -printf '%f\n') || true
  file=${there##*$'\n'} name=${there#kiln-launcher_}
  name=${name%"$2"}
  [[ $there == "$file" ]] && [[ $name == "$version" || $name =~ ^${version//./\\.}-beta\.[1-9][0-9]*$ ]] || {
    echo "$1/ must hold exactly one kiln-launcher_$version$2 (or a test build's, $version-beta.N); it holds: ${there:-none}" >&2
    return 1
  }
  echo "$PIPE_IN/release/$1/$file"
}

# A finished folder has no data file. The deb names the release even when the runtime zip has the plain version.
sdk_release() {
  local deb
  deb=$(launcher linux _amd64.deb) || return 1
  name=${deb##*/kiln-launcher_}
  name=${name%_amd64.deb}
  sdk_version=$version
  if [[ $version != *-* ]]; then sdk_version=$name; fi
}
