#!/usr/bin/env bash
# Everything a person wrote that this release makes public: the messages of the commits it pushes, its notes and those in its folder, and the
# receipt with all of the data file in it. No attribution line, no banned word, no name of a mod that is not published. The three lists are
# private: publish_git.py reads them itself, so that no command line holds them, and a finding names the entry, never the word.
. pipeline/run/publish-lib.sh
need words.attribution words.banned words.unpublished kiln.repo kiln.remote public.repo public.remote
python3 -I tools/release/lib/publish_git.py words "kiln=$P_kiln_repo:$P_kiln_remote:$MAIN0..$(closing commit)" "public-site=$P_public_repo:$P_public_remote:$PUB0..$(site public)" -- \
  "$PIPE_IN/receipt/notes.md" "$PIPE_IN/release/RELEASE-NOTES.md" "$PIPE_IN/receipt/receipt.json"
