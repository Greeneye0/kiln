#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Portable test process only. Build the real native dispatch implementation and enter it with
# a synthetic action. The driver is excluded from the usual host and every shipping project.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: observations.sh <new absolute package output directory>"}
export KILN_OBSERVATION_CONTROLS=1 KILN_OBSERVATION_PACKAGES="$out"
bash mods/samples/Community/Observations/pack.sh "$out"
bash "$here/native-site.sh" 'FullyQualifiedName~LibraryPhysicalTests|FullyQualifiedName~LibraryNativeAdmissionTests|FullyQualifiedName~LibraryActionTests'
(cd "$out" && sha256sum -c checksums.sha256 && sha256sum -c control-checksums.sha256)
