#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Generate the six-joint Paperwing glTF with two articulated wings and five clips."""
import base64
import json
import math
import struct
from pathlib import Path

root = Path(__file__).parent
(root / 'models').mkdir(exist_ok=True)
blob = bytearray()
views, accessors = [], []

def data(rows, code, width, shape, component, *, bounds=False):
    blob.extend(b'\0' * (-len(blob) % 4))
    start = len(blob)
    for row in rows:
        blob.extend(struct.pack('<' + code * width, *row))
    view = len(views)
    views.append({'buffer': 0, 'byteOffset': start, 'byteLength': len(blob)-start})
    index = len(accessors)
    a = {'bufferView': view, 'componentType': component, 'count': len(rows), 'type': shape}
    if bounds:
        a.update(min=[min(r[i] for r in rows) for i in range(width)], max=[max(r[i] for r in rows) for i in range(width)])
    accessors.append(a)
    return index

joints = ['root', 'keel', 'foil_l', 'foil_r', 'tail', 'saddle']
local = [(0,0,0),(0,1,0),(-.25,0,0),(.25,0,0),(0,.05,-.54),(0,.54,.08)]
world = [p if i < 2 else (p[0],p[1]+1,p[2]) for i,p in enumerate(local)]
nodes = [{'name': name, 'translation': list(p)} for name,p in zip(joints,local)]
nodes[0]['children'] = [1]
nodes[1]['children'] = [2,3,4,5]
nodes.append({'name':'paperwing','mesh':0,'skin':0})
ibm = data([(1,0,0,0, 0,1,0,0, 0,0,1,0, -x,-y,-z,1) for x,y,z in world], 'f',16,'MAT4',5126)

# Six triangular faces with a central taper, weighted rigidly by panel to test each hinge.
def part(joint, vertices, indices, material):
    at = world[joint]
    pos = [tuple(a + b for a,b in zip(v, at)) for v in vertices]
    return {'attributes': {
        'POSITION': data(pos,'f',3,'VEC3',5126,bounds=True),
        'JOINTS_0': data([(joint,0,0,0)] * len(pos),'B',4,'VEC4',5121),
        'WEIGHTS_0': data([(1,0,0,0)] * len(pos),'f',4,'VEC4',5126),
    }, 'indices': data([(i,) for i in indices],'H',1,'SCALAR',5123), 'material': material}

hull = [(0,.42,.08),(0,-.44,.02),(-.27,0,0),(0,0,.77),(.27,0,0),(0,0,-.73)]
hull_tris = [0,3,2,0,4,3,0,5,4,0,2,5,1,2,3,1,3,4,1,4,5,1,5,2]
foil = [(0,0,.28),(1.55,0,-.47),(0,0,-.6),(.48,.075,-.14),(.46,-.047,-.13)]
front = [0,3,1,1,3,2,2,3,0,0,1,4,1,2,4,2,0,4]
mirror = [(i//3)*3+(2-i%3) for i in range(len(front))]
primitives = [part(1,hull,hull_tris,0), part(2,[(-x,y,z) for x,y,z in foil],[front[i] for i in mirror],1), part(3,foil,front,1),
              part(4,[(x*.7,y,z*.7) for x,y,z in hull],hull_tris,0)]

animations = []
for name, duration, wings, pitch in (
    ('rest', 1, (.03,.03,.03), (0,0,0)),
    ('takeoff', 1.0, (.08,.95,-.20), (0,-.28,-.08)),
    ('hover', .8, (.75,-.45,.75), (0,.10,0)),
    ('forward', .85, (.42,-.20,.42), (-.17,-.20,-.17)),
    ('touchdown', 1.1, (.60,-.24,.06), (-.19,.22,0)),
):
    ts = data([(0,),(duration*.5,),(duration,)],'f',1,'SCALAR',5126,bounds=True)
    samplers, channels = [], []
    for target, component, angles in [(1,0,pitch),(2,2,tuple(-a for a in wings)),(3,2,wings),(4,0,pitch)]:
        rotations = []
        for a in angles:
            quat = [0,0,0,math.cos(a/2)]; quat[component] = math.sin(a/2)
            rotations.append(quat)
        samplers.append({'input':ts,'output':data(rotations,'f',4,'VEC4',5126),'interpolation':'LINEAR'})
        channels.append({'sampler':len(samplers)-1,'target':{'node':target,'path':'rotation'}})
    if name == 'takeoff':
        lift = [(0, 0, 0), (0, .10, .10), (0, .45, .32)]
        samplers.append({'input': ts, 'output': data(lift, 'f', 3, 'VEC3', 5126), 'interpolation': 'LINEAR'})
        channels.append({'sampler': len(samplers)-1, 'target': {'node': 0, 'path': 'translation'}})
    animations.append({'name':name,'samplers':samplers,'channels':channels})

asset = {'asset': {'version':'2.0','generator':'Kiln Paperwing'}, 'scene':0, 'scenes':[{'nodes':[0,6]}],
         'nodes':nodes, 'skins':[{'skeleton':0,'joints':list(range(6)),'inverseBindMatrices':ibm}], 'meshes':[{'primitives':primitives}],
         'materials':[{'name':name,'pbrMetallicRoughness': {'baseColorFactor':color, 'metallicFactor':.15, 'roughnessFactor':.8}}
                      for name,color in [('Cobalt Keel',[.08,.26,.64,1]),('Ochre Foil',[.74,.32,.062,1])]],
         'animations':animations,'accessors':accessors,'bufferViews':views,
         'buffers':[{'byteLength':len(blob), 'uri':'data:application/octet-stream;base64,'+base64.b64encode(blob).decode()}]}
(root/'models/paperwing.gltf').write_text(json.dumps(asset, separators=(',',':'))+'\n')
