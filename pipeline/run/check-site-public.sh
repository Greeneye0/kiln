#!/usr/bin/env bash
# What would be pushed to the public site: only listed files change, they are the private ones byte for byte, nothing of the private
# history is near it, and no public file names a page that nobody is to find.
. pipeline/run/publish-lib.sh
need site.repo public.repo public.files public.unlisted
python3 -I tools/release/lib/publish_git.py check-public "$P_site_repo" "$(site private)${P_site_folder:+:$P_site_folder}" "$P_public_repo" "$PUB0" "$(site public)"
