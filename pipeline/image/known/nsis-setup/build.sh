#!/bin/bash
# SPDX-License-Identifier: MIT
# Known step: a Windows setup, by makensis with NSIS's own stubs, plugins and headers
set -euo pipefail
cd "$(dirname "$0")"
makensis -V3 -WX "-DOUT=$PIPE_OUT/known-setup.exe" setup.nsi
