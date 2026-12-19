// SPDX-License-Identifier: MIT
// The creator's stage: the misty backdrop, the warm pink key light, the purple ambient light and a soft floor shadow
// (study 4.3: the game's tiles show these; the spike's neutral studio made the skin pale). Every number the look depends
// on is in LOOK, so the fidelity lane (lane 6) tunes them once against the 25 preset tiles in one place.
import * as THREE from 'three';

/** The stage's tuning. Colours are sRGB hex; positions are in the view's space (the character at the origin facing +z,
 *  the creator's cameras in front of it towards -x). */
// First pass (lane 2, 12-19, on the PC): exposure, tone mapping, the key's strength and place, the ambient and the rim
// searched against the game's tiles of presets 1, 2 and 5 (the colour of 16 px cells where both show the character,
// plus the cells' brightness spread, so contrast counts): error 30.4 -> 18.1 of 255, spread 23/26/22 against the
// game's 22/31/23. ACES came out too contrasty (spread 33-39) and the Neutral curve too dark and red.
export const LOOK = Object.freeze({
  exposure: 1.5,
  toneMapping: 'agx',
  // the key: warm pink, low from the camera's side (the tiles' lit side)
  key: { color: '#ffc2ae', intensity: 3, position: [-2.4, 2.0, 1.2] },
  // a cool rim from behind, to part the hair and shoulders from the backdrop
  rim: { color: '#a8b4ff', intensity: 0.3, position: [1.2, 2.4, -2.6] },
  // the purple ambient: a sky/ground light and the environment's reflections
  ambient: { sky: '#8a74c4', ground: '#2a2036', intensity: 0.25 },
  env: { top: '#6f5fae', horizon: '#c99ab8', bottom: '#1c1828', intensity: 0.45 },
  // the backdrop: the tiles' dark navy (top and bottom fitted to six tiles' backdrop pixels, mean error 9.7 of 255: their
  // misty wisps average out), a faint mist behind the shoulders for depth
  backdrop: { top: '#121129', bottom: '#070c18', mist: '#3a4a8a', mistStrength: 0.08, mistCentre: [0.5, 0.7], mistRadius: 0.45 },
  floor: { radius: 0.55, opacity: 0.45 },
  // the eyes' wet layer over the iris (no cornea mesh in the art)
  cornea: { strength: 0.8, roughness: 0.04 },
});

const lin = (hex) => new THREE.Color(hex);  // three converts sRGB hex to its linear working space

/** The backdrop: one full-screen triangle pair at the far plane, drawn first (cheap: no texture, a few ALU ops). */
function backdrop(look) {
  const b = look.backdrop;
  const mat = new THREE.ShaderMaterial({
    uniforms: {
      top: { value: lin(b.top) }, bottom: { value: lin(b.bottom) }, mist: { value: lin(b.mist) },
      mistStrength: { value: b.mistStrength }, centre: { value: new THREE.Vector2(...b.mistCentre) }, radius: { value: b.mistRadius },
      aspect: { value: 1 },
    },
    vertexShader: 'varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4( position.xy, 1.0, 1.0 ); }',
    fragmentShader: `
uniform vec3 top, bottom, mist; uniform float mistStrength, radius, aspect; uniform vec2 centre; varying vec2 vUv;
void main() {
	vec3 c = mix( bottom, top, smoothstep( 0.0, 1.0, vUv.y ) );
	vec2 d = ( vUv - centre ) * vec2( aspect, 1.0 );
	c += mist * mistStrength * exp( - dot( d, d ) / ( radius * radius ) );
	gl_FragColor = vec4( c, 1.0 );
	#include <colorspace_fragment>
}`,
    depthTest: false, depthWrite: false,
  });
  const mesh = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), mat);
  mesh.frustumCulled = false;
  mesh.renderOrder = -1000;
  mesh.name = 'backdrop';
  return mesh;
}

/** A soft round shadow under the feet. */
function floor(look) {
  const mat = new THREE.ShaderMaterial({
    uniforms: { opacity: { value: look.floor.opacity } },
    vertexShader: 'varying vec2 vUv; void main() { vUv = uv; gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 ); }',
    fragmentShader: 'uniform float opacity; varying vec2 vUv; void main() { float r = length( vUv - 0.5 ) * 2.0; gl_FragColor = vec4( 0.0, 0.0, 0.0, opacity * ( 1.0 - smoothstep( 0.2, 1.0, r ) ) ); }',
    transparent: true, depthWrite: false,
  });
  const mesh = new THREE.Mesh(new THREE.PlaneGeometry(look.floor.radius * 2, look.floor.radius * 2), mat);
  mesh.rotation.x = -Math.PI / 2;
  mesh.position.y = 0.002;
  mesh.renderOrder = -1;
  mesh.name = 'floor';
  return mesh;
}

/** A small gradient room for the environment's reflections and soft light (made once per view, then only its texture). */
function environment(renderer, look) {
  const e = look.env;
  const room = new THREE.Scene();
  const geo = new THREE.SphereGeometry(5, 24, 12);
  const mat = new THREE.ShaderMaterial({
    side: THREE.BackSide,
    uniforms: { top: { value: lin(e.top) }, horizon: { value: lin(e.horizon) }, bottom: { value: lin(e.bottom) } },
    vertexShader: 'varying vec3 vDir; void main() { vDir = normalize( position ); gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 ); }',
    fragmentShader: 'uniform vec3 top, horizon, bottom; varying vec3 vDir; void main() { float y = normalize( vDir ).y; vec3 c = y > 0.0 ? mix( horizon, top, pow( y, 0.6 ) ) : mix( horizon, bottom, pow( -y, 0.5 ) ); gl_FragColor = vec4( c, 1.0 ); }',
  });
  room.add(new THREE.Mesh(geo, mat));
  const pmrem = new THREE.PMREMGenerator(renderer);
  const target = pmrem.fromScene(room, 0.02);
  pmrem.dispose();
  geo.dispose();
  mat.dispose();
  return target;
}

/** Builds the stage into `scene`. Returns {update(aspect), dispose()}. */
export function buildStage(renderer, scene, look = LOOK) {
  renderer.toneMapping = look.toneMapping === 'aces' ? THREE.ACESFilmicToneMapping : look.toneMapping === 'agx' ? THREE.AgXToneMapping
    : look.toneMapping === 'neutral' ? THREE.NeutralToneMapping : THREE.NoToneMapping;
  renderer.toneMappingExposure = look.exposure;
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  const made = [];
  const add = (o) => { scene.add(o); made.push(o); return o; };
  const bg = add(backdrop(look));
  add(floor(look));
  const key = add(new THREE.DirectionalLight(lin(look.key.color), look.key.intensity));
  key.position.set(...look.key.position);
  key.name = 'key';
  const rim = add(new THREE.DirectionalLight(lin(look.rim.color), look.rim.intensity));
  rim.position.set(...look.rim.position);
  rim.name = 'rim';
  add(new THREE.HemisphereLight(lin(look.ambient.sky), lin(look.ambient.ground), look.ambient.intensity)).name = 'ambient';
  let env = null;
  if (look.env.intensity > 0) {
    env = environment(renderer, look);
    scene.environment = env.texture;
    scene.environmentIntensity = look.env.intensity;
  }
  return {
    update(aspect) { bg.material.uniforms.aspect.value = aspect; },
    dispose() {
      for (const o of made) {
        scene.remove(o);
        o.geometry?.dispose();
        o.material?.dispose();
        o.dispose?.();
      }
      if (env) { scene.environment = null; env.dispose(); }
    },
  };
}
