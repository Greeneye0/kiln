#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Is a launcher's --selftest report good, and is it the launcher that this release asked for?

    selftest-report.py REPORT.json direct|nexus VERSION

Every check in it passed, it is a release build of that distribution and says VERSION (each program holds the version in its main, so
one that was linked for another number shows here), and its Nexus switch and public registration are the ones of
the environment (KILN_NEXUS_ENABLED, KILN_NEXUS_OAUTH_CLIENT_ID, KILN_NEXUS_OAUTH_REDIRECT_URI), as release.sh built it."""
import json
import os
import re
import sys


def main(report, distribution, version):
    flag = os.environ.get("KILN_NEXUS_ENABLED")
    if flag not in (None, "1", "0"):
        sys.exit("KILN_NEXUS_ENABLED must be 0 or 1.")
    enabled = flag != "0"
    client_id = os.environ.get("KILN_NEXUS_OAUTH_CLIENT_ID") if enabled else None
    redirect_uri = os.environ.get("KILN_NEXUS_OAUTH_REDIRECT_URI") if enabled else None
    if enabled:
        # Keep the public registration shape in sync with nexus/oauth/registration.rs.
        callback = re.fullmatch(r"http://127\.0\.0\.1:([1-9][0-9]{0,4})/([A-Za-z0-9_./-]{1,128})", redirect_uri or "")
        if not (re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", client_id or "") and callback
                and int(callback[1]) <= 65535 and all(p not in ("", ".", "..") for p in callback[2].split("/"))):
            sys.exit("Enabled release requires valid expected Nexus OAuth public registration.")
    r = json.load(open(report, encoding="utf-8"))
    print("\n".join(("PASS " if c["ok"] else "FAIL ") + c["name"] + ": " + c["detail"] for c in r["checks"]))
    print("Kiln:", r.get("kiln"), "(expected " + version + ")")
    print("distribution:", r.get("distribution"), "(expected " + distribution + ")")
    oauth = r.get("nexusOAuth")
    if not isinstance(oauth, dict):
        oauth = {}
    print("Nexus enabled:", oauth.get("enabled"), "(expected", enabled, ") configured:", oauth.get("configured") is True)
    valid_oauth = ({"enabled", "configured", "clientId", "redirectUri"} <= oauth.keys()
                   and oauth["enabled"] is enabled and oauth["configured"] is enabled
                   and oauth["clientId"] == client_id and oauth["redirectUri"] == redirect_uri)
    if not valid_oauth:
        print("Nexus capability/registration does not match the release environment.", file=sys.stderr)
    marker = "KILN-LAUNCHER-DISTRIBUTION:" + distribution + ":self-update=" + ("1" if distribution == "direct" else "0")
    return 0 if (r["ok"] is True and all(c["ok"] is True for c in r["checks"])
                 and distribution in ("direct", "nexus") and r.get("distribution") == distribution and r.get("buildMarker") == marker
                 and r.get("runtimeMarker") == "KILN-LAUNCHER-RUNTIME:" + ("fetch" if distribution == "direct" else "carried")
                 and version != "" and r.get("kiln") == version
                 and r.get("releaseBuild") is True and valid_oauth) else 1


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    sys.exit(main(*sys.argv[1:]))
