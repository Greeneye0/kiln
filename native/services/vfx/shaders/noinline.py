# SPDX-License-Identifier: MIT
"""Marks the link points of a linkable module DontInline, so spirv-opt -O keeps them apart.

    python3 noinline.py in.spv out.spv [NAME ...]

Without names: the three kiln_hook_* functions of kiln_sprite_hooked. With names: exactly those functions (kiln_surface_linkable).
"""
import struct
import sys

data = open(sys.argv[1], "rb").read()
wanted = sys.argv[3:]
w = list(struct.unpack(f"<{len(data) // 4}I", data))
names, i = {}, 5
while i < len(w):
    op, wc = w[i] & 0xFFFF, w[i] >> 16
    if op == 5:  # OpName
        names[w[i + 1]] = bytes(struct.pack(f"<{wc - 2}I", *w[i + 2:i + wc])).split(b"\0")[0].decode()
    i += wc
marked, i = [], 5
while i < len(w):
    op, wc = w[i] & 0xFFFF, w[i] >> 16
    name = names.get(w[i + 2], "").split("(")[0] if op == 54 else ""
    if op == 54 and (name in wanted if wanted else name.startswith("kiln_hook_")):  # OpFunction
        w[i + 3] = (w[i + 3] & ~1) | 2  # DontInline, not Inline
        marked.append(name)
    i += wc
expected = len(wanted) if wanted else 3
if len(marked) != expected or (wanted and sorted(marked) != sorted(wanted)):
    sys.exit(f"expected {wanted or 'three kiln_hook_* functions'}, found {marked}")
open(sys.argv[2], "wb").write(struct.pack(f"<{len(w)}I", *w))
