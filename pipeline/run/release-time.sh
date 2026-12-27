# Sourced after runtime-version.sh: SOURCE_DATE_EPOCH = the one time that release.sh gives everything it makes, read from the runtime
# zip's manifest ("created").
SOURCE_DATE_EPOCH=$(python3 -I -c 'import datetime, json, sys, zipfile
made = json.loads(zipfile.ZipFile(sys.argv[1]).read("kiln-runtime.json"))["created"]
print(int(datetime.datetime.fromisoformat(made).timestamp()))' "$PIPE_IN/release/runtime/kiln-runtime-$version.zip") || {
  echo "runtime/kiln-runtime-$version.zip says no time: \"created\" in its kiln-runtime.json"
  exit 1
}
export SOURCE_DATE_EPOCH
