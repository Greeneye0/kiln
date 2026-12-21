# shellcheck shell=bash
# SPDX-License-Identifier: MIT
# The Kiln site's settings, for release.sh and publish.sh (sourced; it defines two functions and runs nothing):
#   KILN_SITE_DIR        the site checkout roadmap.py deploy updates and `kiln mcp bundle --site` reads (its wiki pages
#                        and known problems), an absolute path; default ~/Work/frostdev.io
#   KILN_SITE_ORIGIN     where the Kiln pages are, https://HOST or https://HOST/PATH: the roadmap and release notes
#                        links; default https://frostdev.io/kiln. Downloads, update feeds, the API reference and the
#                        hosted MCP server do not move with it
#   KILN_SITE_LIVE_HOST  the server roadmap.py reads the live revision from (ssh); default loothing-vps
#   KILN_SITE_LIVE_LINK  the site's `current` link there; default /opt/frostdev-public/current
# With none of them set, everything works on the default site. KILN_SITE_DIR alone names another checkout of the default
# site. Another site needs all four: the last three name it together, so one or two of them are refused, and so is a
# value that is set but empty.
# They come from the environment, else from ${KILN_SITE_ENV:-~/.config/kiln-release/site.env} (KEY=value lines, optional
# `export ` and quotes, # comments; nothing in the file is run, and any other line is refused). The last three are taken
# together from one place, never mixed. KILN_SITE_ENV=/dev/null reads no file.
# No message shows a value or a line of the file: it could be a secret pasted into the wrong place.

# load_site_env: reads, checks that the set is whole, exports. Returns 1 with the reason when it is not.
load_site_env() {
  local file=${KILN_SITE_ENV:-$HOME/.config/kiln-release/site.env} line key value k n=0
  local -a place=(KILN_SITE_ORIGIN KILN_SITE_LIVE_HOST KILN_SITE_LIVE_LINK) have=()
  local -A got=()
  _site_env_refuse() { echo "site settings: $1. Nothing was done (tools/release/lib/site-env.sh)" >&2; return 1; }

  for k in KILN_SITE_DIR "${place[@]}"; do
    if [[ -v $k && -z ${!k} ]]; then _site_env_refuse "$k is set but empty in the environment: unset it or give it its value"; return 1; fi
  done

  if [[ -f $file ]]; then
    [[ -r $file ]] || { _site_env_refuse "$file cannot be read"; return 1; }
    while IFS= read -r line || [[ -n $line ]]; do
      n=$((n + 1))
      line=${line%$'\r'}
      [[ $line =~ ^[[:space:]]*(#|$) ]] && continue
      if [[ ! $line =~ ^[[:space:]]*(export[[:space:]]+)?(KILN_SITE_(DIR|ORIGIN|LIVE_HOST|LIVE_LINK))=(.*)$ ]]; then
        _site_env_refuse "$file line $n is not KILN_SITE_DIR=, KILN_SITE_ORIGIN=, KILN_SITE_LIVE_HOST= or KILN_SITE_LIVE_LINK="
        return 1
      fi
      key=${BASH_REMATCH[2]} value=${BASH_REMATCH[4]}
      value=${value%"${value##*[![:space:]]}"}
      if [[ $value =~ ^\"(.*)\"$ || $value =~ ^\'(.*)\'$ ]]; then value=${BASH_REMATCH[1]}; fi
      if [[ $value == '~/'* ]]; then value=$HOME/${value#'~/'}; fi
      [[ -n $value ]] || { _site_env_refuse "$file line $n: $key is empty"; return 1; }
      [[ ! -v got[$key] ]] || { _site_env_refuse "$file line $n: $key is there twice"; return 1; }
      got[$key]=$value
    done <"$file"
    ((${#got[@]})) || { _site_env_refuse "$file has no settings: fill it in or remove it"; return 1; }
  elif [[ $file != /dev/null ]] && [[ -n ${KILN_SITE_ENV:-} || -e $file || -L $file ]]; then
    _site_env_refuse "$file is not a file"
    return 1
  fi

  # the three that name the site: all from the environment, or all from the file
  for k in "${place[@]}"; do if [[ -v $k ]]; then have+=("$k"); fi; done
  if ((${#have[@]} != 0 && ${#have[@]} != 3)); then
    _site_env_refuse "only ${have[*]} set in the environment: ${place[*]} go together"
    return 1
  fi
  if ((${#have[@]} == 0)); then
    for k in "${place[@]}"; do if [[ -v got[$k] ]]; then have+=("$k"); fi; done
    if ((${#have[@]} != 0 && ${#have[@]} != 3)); then
      _site_env_refuse "only ${have[*]} set in $file: ${place[*]} go together"
      return 1
    fi
    for k in "${have[@]}"; do export "$k=${got[$k]}"; done
  fi
  if [[ ! -v KILN_SITE_DIR && -v got[KILN_SITE_DIR] ]]; then export KILN_SITE_DIR=${got[KILN_SITE_DIR]}; fi
  if ((${#have[@]})) && [[ ! -v KILN_SITE_DIR ]]; then
    _site_env_refuse "${place[*]} are set, but not KILN_SITE_DIR, the checkout of that site"
    return 1
  fi
  if [[ -v KILN_SITE_DIR && $KILN_SITE_DIR != /* ]]; then
    _site_env_refuse "KILN_SITE_DIR is not an absolute path"
    return 1
  fi

  # no trailing slash: the links are ORIGIN/roadmap, and readlink reads no link through one
  for k in KILN_SITE_DIR KILN_SITE_ORIGIN KILN_SITE_LIVE_LINK; do
    if [[ -v $k ]]; then
      value=${!k}
      while [[ $value == ?*/ ]]; do value=${value%/}; done
      export "$k=$value"
    fi
  done
}

# check_site_env ROADMAP_PY [--live]: the settings are well-formed and KILN_SITE_DIR is a checkout of the site
# KILN_SITE_ORIGIN names (roadmap.py where); --live also reads that site's live revision, unless it is the default site.
# With no KILN_SITE_DIR there is nothing to check.
check_site_env() {
  [[ -v KILN_SITE_DIR ]] || return 0
  python3 -I "$1" where "$KILN_SITE_DIR" "${@:2}"
}
