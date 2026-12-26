# SPDX-License-Identifier: MIT
"""What the model steps of one cook share (recipe.py): the mesh of looks that have one mesh, and the few things every step asks the game for.

A mesh is what steps.mesh_id says: the glTF files, the skeleton and "attach", and everything else the vertex and index data follow from. Steps with the
same one read, bind, build and check the mesh once (steps.model); what is left for each is its materials, its name, its own RenderModel and the checks of
those. A mesh is let go after its last step, so a recipe of hundreds of looks holds as many as are being worked on.

One thing of a look's materials does reach the vertex data: a transparent one draws positions of another format (rendermodel.HALF_EFFECTS). So looks whose
materials differ in which slots those are have a mesh each, under the one id."""
from collections import Counter

from .validate import Memo


class Mesh:
    """One made mesh: what steps.model keeps of its first step for the others."""

    def __init__(self, **kw):
        self.__dict__.update(kw)
        self.memo = Memo()


class Shared:
    """uses: {mesh id: how many steps of this cook make it}; a mesh no step will ask for again is dropped. Without `uses` nothing is dropped."""

    def __init__(self, uses=None):
        self.left = Counter(uses) if uses is not None else None
        self.meshes = {}
        self.asked = {}
        self.compiled = None  # a recipe's pending batches, keyed by the same mesh id

    def once(self, key, work):
        """work()'s value, worked out once per cook: a base model, a skeleton's scale and the like, the same for every step."""
        if key not in self.asked:
            self.asked[key] = work()
        return self.asked[key]

    def mesh(self, mesh_id, half=None):
        """The mesh made for this id with the slots `half` transparent (rendermodel.half_slots), or None. Without `half` any of them: they have the same
        parts in the same slots."""
        made = self.meshes.get(mesh_id, {})
        return next(iter(made.values()), None) if half is None else made.get(half)

    def keep(self, mesh_id, mesh):
        self.meshes.setdefault(mesh_id, {})[mesh.half] = mesh

    def used(self, mesh_id):
        """A step of this mesh is done."""
        if self.left is None:
            return
        self.left[mesh_id] -= 1
        if self.left[mesh_id] <= 0:
            self.meshes.pop(mesh_id, None)
