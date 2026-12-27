#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The first process of a container that must not outlive the script that started it, also when that script is killed:
#   docker run -i --init … bash ends-with-caller.sh COMMAND [ARG]...        with a pipe on stdin that only the caller holds open
# Nothing is ever written into that pipe. When its other end is gone, everything in the container is ended, and so is the container.
exec 3<&0 </dev/null
(cat <&3 >/dev/null; kill -KILL -1) 3<&3 &
exec 3<&-
"$@"
