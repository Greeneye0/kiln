#!/usr/bin/env bash
# Runs a unit test project of the step managed-check: dotnet-test.sh PROJECT SHARD [timing]   (SHARD: all, or 2of4)
# dotnet_test.py beside this file does the work.
set -euo pipefail
. pipeline/run/dotnet-env.sh
exec python3 -I pipeline/run/dotnet_test.py "$@"
