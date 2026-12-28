# SPDX-License-Identifier: MIT
"""What a modder does with `kiln skeleton glider`, in Blender: import it, build a wing around the bones as they stand, weight it, delete what is named reference_*, export with Blender's own glTF
exporter and its defaults. Run by run_blender_check.py glider and game_glider_check.py blender, which compare what the cook makes of it with where Blender has the vertices.

    blender -b --factory-startup --python tools/modelcook/tests/blender_glider_author.py -- REFERENCE.glb OUT.glb OUT.eval.json
"""
import json
import math
import sys

import bpy
from mathutils import Vector

reference, out, eval_out = sys.argv[sys.argv.index("--") + 1:][:3]
for o in list(bpy.data.objects):  # the startup scene's cube
    bpy.data.objects.remove(o)
bpy.ops.import_scene.gltf(filepath=reference)
arm = next(o for o in bpy.data.objects if o.type == "ARMATURE")
arm.data.pose_position = "REST"  # the importer leaves an animation on: a wing is shaped on the bones at rest
bpy.context.view_layer.update()
print("BLENDER imported", len(arm.data.bones), "bones, objects", sorted(o.name for o in bpy.data.objects), "actions", sorted(a.name for a in bpy.data.actions))

verts, faces, weights = [], [], []
SIDES, RINGS = 8, 4
for bone in arm.data.bones:
    m = arm.matrix_world @ bone.matrix_local
    first = len(verts)
    for r in range(RINGS + 1):
        for k in range(SIDES):
            a = 2 * math.pi * k / SIDES
            verts.append(m @ Vector((0.05 * math.cos(a), 0.3 * r / RINGS, 0.05 * math.sin(a))))
            share = 0.3 * r / RINGS if bone.parent and bone.children else 0.0  # some hang on the bone above too
            weights.append([(bone.name, 1.0 - share)] + ([(bone.parent.name, share)] if share else []))
    for r in range(RINGS):
        for k in range(SIDES):
            n = (k + 1) % SIDES
            faces.append((first + r * SIDES + k, first + (r + 1) * SIDES + k, first + (r + 1) * SIDES + n, first + r * SIDES + n))
me = bpy.data.meshes.new("my_wing")
me.from_pydata(verts, [], faces)
me.materials.append(bpy.data.materials.new("cloth"))
ob = bpy.data.objects.new("my_wing", me)
bpy.context.scene.collection.objects.link(ob)
for i, ws in enumerate(weights):
    for name, w in ws:
        (ob.vertex_groups.get(name) or ob.vertex_groups.new(name=name)).add([i], w, "REPLACE")
ob.modifiers.new("Armature", "ARMATURE").object = arm
ob.parent = arm
ob.matrix_parent_inverse = arm.matrix_world.inverted()
for o in [o for o in bpy.data.objects if o.name.startswith("reference_")]:
    bpy.data.objects.remove(o)
for a in [a for a in bpy.data.actions if a.name.startswith("reference_")]:
    bpy.data.actions.remove(a)
bpy.context.view_layer.update()

ev = ob.evaluated_get(bpy.context.evaluated_depsgraph_get())
em = ev.to_mesh()
shaped = [(p.x, p.z, -p.y) for p in (ev.matrix_world @ v.co for v in em.vertices)]  # Blender's z-up world -> the file's y-up frame
ev.to_mesh_clear()
bpy.ops.export_scene.gltf(filepath=out, export_format="GLB")
with open(eval_out, "w") as f:
    json.dump({"shaped": shaped}, f)
print("BLENDER exported", out, len(shaped), "vertices", flush=True)
