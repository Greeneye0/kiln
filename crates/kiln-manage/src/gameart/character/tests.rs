//! Synthetic fixtures only (no game data in the repository): a type database of every type the extraction reads (fields
//! where the measured client has them, other offsets), a blob encoder over it, and a KFC4 archive of a tiny creator: two
//! presets (one the creator offers, one NPC), colours with a hair gradient, a head with a female variant, a hairstyle, a
//! broken model, a missing model, materials with BC7/BC5/BC4/BC6H textures (one 2048 wide), a material of another block
//! layout, a two-joint skeleton and the male idle clip. `real_client_character` (ignored) runs on an installed client:
//! `KILN_GAMEART_GAME=<client folder> KILN_GAMEART_OUT=<scratch dir> cargo test -p kiln-manage --features gameart --release
//! --lib -- --ignored real_client_character --nocapture`.

use super::anim::{self, tests::tiny_clip};
use super::*;
use crate::gameart::blob::Value;
use crate::gameart::kfc::{ContentHash, Kfc, fnv1a32};
use crate::gameart::refl::*;
use crate::gameart::tests::{CancelAfter, Res, Tmp, build_kfc, ch, guid};
use crate::gameart::{read_source, recipe_of, status};
use serde_json::Value as Json;

// ---------------------------------------------------------------- a type database

fn rec(name: &str, kind: u8, size: u32) -> TypeRec {
    TypeRec { name: name.into(), hash: fnv1a32(name.as_bytes()), layout: 0, size, kind, count: 0, inner: None, fields: vec![], values: vec![] }
}
fn st(name: &str, size: u32, fields: &[(&str, &str, u64)]) -> TypeRec {
    let mut r = rec(name, K_STRUCT, size);
    r.fields = fields.iter().map(|(n, t, o)| Field { name: n.to_string(), type_name: Some(t.to_string()), offset: *o }).collect();
    r
}
fn en(name: &str, values: &[(&str, u64)]) -> TypeRec {
    let mut r = rec(name, K_ENUM, 1);
    r.inner = Some("keen::uint8".into());
    r.values = values.iter().map(|(n, v)| (n.to_string(), *v)).collect();
    r
}
fn typedef(name: &str, inner: &str) -> TypeRec {
    let mut r = rec(name, K_TYPEDEF, 4);
    r.inner = Some(inner.into());
    r
}
fn bm(name: &str, kind: u8, size: u32, flags: &str) -> TypeRec {
    let mut r = rec(name, kind, size);
    r.inner = Some(flags.into());
    r
}
fn ar(inner: &str) -> TypeRec {
    let mut r = rec(&format!("keen::BlobArray<{inner}>"), K_BLOB_ARRAY, 8);
    r.inner = Some(inner.into());
    r
}
fn sa(name: &str, inner: &str, count: u32, size: u32) -> TypeRec {
    let mut r = rec(name, K_STATIC_ARRAY, size);
    r.inner = Some(inner.into());
    r.count = count;
    r
}
fn ba(inner: &str) -> &'static str {
    format!("keen::BlobArray<{inner}>").leak()
}

/// The layout hash of each root type, in the exe and (unless a test changes it) in the archive.
const ROOTS: [(&str, u32); 8] = [
    (T_COLLECTION, 0xd16c_0487),
    (T_BUNDLE, 0x1111_0001),
    (T_ITEM, 0x1ad9_82c9),
    (T_MODEL, 0x0a4d_b420),
    (T_MATERIAL, 0x7804_bc58),
    (T_TEXTURE, 0xef11_efbc),
    (T_HIERARCHY, 0x49af_337d),
    (T_CLIP, CLIP_LAYOUT),
];

fn types() -> TypeDb {
    let o = "keen::ObjectReference";
    let f = "keen::float";
    let u = "keen::uint32";
    let shapes: Vec<(&str, u64)> = mesh::BLEND_SHAPES.iter().enumerate().map(|(i, s)| (s.0, i as u64)).collect();
    let mut v = vec![
        rec("keen::bool", K_BOOL, 1),
        rec("keen::uint8", K_U8, 1),
        rec("keen::uint16", K_U16, 2),
        rec(u, K_U32, 4),
        rec(f, K_F32, 4),
        rec("keen::string", K_BLOB_STRING, 8),
        rec(o, K_OBJECT_REF, 16),
        st("keen::Vector2", 8, &[("x", f, 0), ("y", f, 4)]),
        st("keen::Vector3", 12, &[("x", f, 0), ("y", f, 4), ("z", f, 8)]),
        st("keen::Quaternion", 16, &[("x", f, 0), ("y", f, 4), ("z", f, 8), ("w", f, 12)]),
        st("keen::ContentHash", 16, &[("size", u, 0), ("hash0", u, 4), ("hash1", u, 8), ("hash2", u, 12)]),
        st("keen::ResourceContentReference", 32, &[("hash", "keen::ContentHash", 0)]),
        st("keen::Range32", 8, &[("start", u, 0), ("count", u, 4)]),
        en("keen::Gender", &[("Male", 0), ("Female", 1)]),
        en("keen::EquipmentSlot", &[("BodyPart_Head", 0), ("BodyPart_Hair", 1), ("BodyPart_Beard", 2), ("BodyPart_Chest", 3), ("Armor_UpperBody", 4)]),
        en("keen::EquipmentSlotFlag", &[("BodyPart_Head", 0), ("BodyPart_Hair", 1), ("BodyPart_Beard", 2), ("BodyPart_Chest", 3)]),
        bm("keen::EquipmentSlotMask", K_BM32, 4, "keen::EquipmentSlotFlag"),
        en("keen::BlendShapeFlags", &shapes),
        bm("keen::BlendShapeMask", K_BM32, 4, "keen::BlendShapeFlags"),
        en("keen::VertexFormat", &[("P", 0), ("PC", 1), ("PCT", 2), ("PNT", 3), ("PNTCT", 4)]),
        en("keen::PositionQuantization", &[("none", 0), ("x21y21z21_unorm", 1)]),
        en("keen::RenderEffectId", &[("None", 0), ("Pbr", 1)]),
        en("keen::RenderMaterialFlag", &[("Foliage", 6)]),
        bm("keen::RenderMaterialFlagMask", K_BM8, 1, "keen::RenderMaterialFlag"),
        en("keen::PixelFormat", &[("R8G8B8A8_srgb", 43), ("BC1_RGB_unorm_block", 131), ("BC4_unorm_block", 139), ("BC5_unorm_block", 141), ("BC6H_ufloat_block", 143), ("BC7_srgb_block", 146)]),
        // the client reflects the PBR flags as a plain integer (character::PBR_FLAGS names the bits)
        typedef("keen::PbrMaterialFlags", u),
        st("keen::CharacterPresetId", 4, &[("value", u, 0)]),
        st("keen::ColorPresetId", 4, &[("value", u, 0)]),
        st("keen::KnowledgeQuery", 4, &[("knowledgeOrQueryId", u, 0)]),
        st("keen::CharacterPresetReferences", 80, &[("head", o, 0), ("hair", o, 16), ("beard", o, 32), ("chest", o, 48), ("armourUpperBody", o, 64)]),
        st(
            "keen::CharacterPreset",
            112,
            &[
                ("presetId", "keen::CharacterPresetId", 0), ("gender", "keen::Gender", 4), ("voicePackId", u, 8),
                ("skinColorPresetId", "keen::ColorPresetId", 12), ("hairColorPresetId", "keen::ColorPresetId", 16),
                ("beardColorPresetId", "keen::ColorPresetId", 20), ("eyeColorPresetId", "keen::ColorPresetId", 24),
                ("eyeBrowColorPresetId", "keen::ColorPresetId", 28), ("references", "keen::CharacterPresetReferences", 32),
            ],
        ),
        ar("keen::CharacterPreset"),
        st(T_COLLECTION, 8, &[("presets", ba("keen::CharacterPreset"), 0)]),
        st("keen::HdrColorRgb", 16, &[("red", f, 0), ("green", f, 4), ("blue", f, 8), ("intensity", f, 12)]),
        st("keen::ColorRgb", 12, &[("red", f, 0), ("green", f, 4), ("blue", f, 8)]),
        st(
            "keen::CustomizationColorResource",
            52,
            &[("colorPresetId", "keen::ColorPresetId", 0), ("color", "keen::HdrColorRgb", 4), ("uiDisplayColor", "keen::ColorRgb", 20), ("colorGradient", o, 32), ("knowledgeRequirementQuery", "keen::KnowledgeQuery", 48)],
        ),
        st("keen::UiPreviewImage", 16, &[("image", o, 0)]),
        st("keen::CharacterCustomizationPreset", 32, &[("presetObject", o, 0), ("previewImage", "keen::UiPreviewImage", 16)]),
        st("keen::CharacterCustomizationItem", 36, &[("itemReference", o, 0), ("previewImage", "keen::UiPreviewImage", 16), ("knowledgeRequirementQuery", "keen::KnowledgeQuery", 32)]),
        st("keen::CharacterCustomizationVoice", 20, &[("voice", o, 0), ("knowledgeRequirementQuery", "keen::KnowledgeQuery", 16)]),
        ar("keen::CharacterCustomizationPreset"),
        ar("keen::CharacterCustomizationItem"),
        ar("keen::CustomizationColorResource"),
        ar("keen::CharacterCustomizationVoice"),
        st(
            "keen::CharacterCustomizationResource",
            64,
            &[
                ("presets", ba("keen::CharacterCustomizationPreset"), 0), ("hairItems", ba("keen::CharacterCustomizationItem"), 8),
                ("beardItems", ba("keen::CharacterCustomizationItem"), 16), ("skinColors", ba("keen::CustomizationColorResource"), 24),
                ("hairColors", ba("keen::CustomizationColorResource"), 32), ("eyeColors", ba("keen::CustomizationColorResource"), 40),
                ("eyeBrowColors", ba("keen::CustomizationColorResource"), 48), ("voices", ba("keen::CharacterCustomizationVoice"), 56),
            ],
        ),
        st("keen::FbUiCharacterView", 28, &[("lookAt", "keen::Vector3", 0), ("distance", f, 12), ("pitch", f, 16), ("yaw", f, 20), ("fov", f, 24)]),
        st("keen::FbUiCustomizationViews", 56, &[("fullBody", "keen::FbUiCharacterView", 0), ("head", "keen::FbUiCharacterView", 28)]),
        st("keen::FbUiCharacterViews", 112, &[("characterCustomizationPregame", "keen::FbUiCustomizationViews", 0), ("characterCustomizationIngame", "keen::FbUiCustomizationViews", 56)]),
        st(T_BUNDLE, 184, &[("version", u, 0), ("characterCustomizationOptions", "keen::CharacterCustomizationResource", 8), ("characterViews", "keen::FbUiCharacterViews", 72)]),
        st("keen::EquipmentModel", 20, &[("mask", "keen::BlendShapeMask", 0), ("model", o, 4)]),
        ar("keen::EquipmentModel"),
        st(
            "keen::ItemEquipment",
            36,
            &[("slot", "keen::EquipmentSlot", 0), ("visualModel", o, 4), ("visualModels", ba("keen::EquipmentModel"), 20), ("hideMask", "keen::EquipmentSlotMask", 28), ("blendShapeMask", "keen::BlendShapeMask", 32)],
        ),
        typedef("keen::Color", u),
        st("keen::ItemColorCombinationSetup", 16, &[("color0", "keen::Color", 0), ("color1", "keen::Color", 4), ("color2", "keen::Color", 8), ("isSet", "keen::bool", 12)]),
        st(T_ITEM, 64, &[("debugName", "keen::string", 0), ("equipment", "keen::ItemEquipment", 8), ("itemColorCombinationSetup", "keen::ItemColorCombinationSetup", 44)]),
        st("keen::RenderModelMaterial", 20, &[("material", o, 0), ("renderEffectId", "keen::RenderEffectId", 16), ("materialFlags", "keen::RenderMaterialFlagMask", 17)]),
        st(
            "keen::RenderModelMesh",
            32,
            &[
                ("materialIndex", u, 0), ("vertexCount", u, 4), ("indexOffset", u, 8), ("indexCount", u, 12), ("vertexDataByteOffset", u, 16),
                ("blendShapeByteOffset", u, 20), ("skinVertexOffset", u, 24), ("vertexFormat", "keen::VertexFormat", 28), ("vertexStride", "keen::uint8", 29),
                ("positionQuantization", "keen::PositionQuantization", 30),
            ],
        ),
        st("keen::RenderModelLod", 12, &[("meshOffset", u, 0), ("meshCount", u, 4), ("pixelSize", f, 8)]),
        st("keen::RenderBlendResourceData", 16, &[("id", o, 0)]),
        ar("keen::RenderModelMaterial"),
        ar("keen::RenderModelMesh"),
        ar("keen::RenderModelLod"),
        ar("keen::RenderBlendResourceData"),
        ar("keen::uint16"),
        st(
            T_MODEL,
            152,
            &[
                ("debugName", "keen::string", 0), ("positionScale", "keen::Vector3", 8), ("positionOffset", "keen::Vector3", 20),
                ("materials", ba("keen::RenderModelMaterial"), 32), ("meshes", ba("keen::RenderModelMesh"), 40), ("lods", ba("keen::RenderModelLod"), 48),
                ("hierarchy", o, 56), ("blendShapes", ba("keen::RenderBlendResourceData"), 72), ("skinningMap", ba("keen::uint16"), 80),
                ("renderData", "keen::ResourceContentReference", 88), ("indexData", "keen::Range32", 120), ("vertexData", "keen::Range32", 128),
                ("skinningData", "keen::Range32", 136), ("blendShapeData", "keen::Range32", 144),
            ],
        ),
        st("keen::RenderStreamedTexture", 48, &[("width", u, 0), ("height", u, 4), ("levelCount", "keen::uint8", 8), ("format", "keen::PixelFormat", 9), ("content", "keen::ResourceContentReference", 16)]),
        st("keen::RenderMaterialImage", 56, &[("dataOffset", u, 0), ("texture", "keen::RenderStreamedTexture", 8)]),
        ar("keen::uint8"),
        ar("keen::RenderMaterialImage"),
        st(T_MATERIAL, 32, &[("debugName", "keen::string", 0), ("effectId", "keen::RenderEffectId", 8), ("dataTypeSignature", u, 12), ("data", ba("keen::uint8"), 16), ("images", ba("keen::RenderMaterialImage"), 24)]),
        sa("keen::TextureHandle[2]", u, 2, 8),
        sa("keen::uint32[3]", u, 3, 12),
        st("keen::AlbedoTintShaderData", 16, &[("enableLayerBitMask", u, 0), ("maskMaps", "keen::uint32[3]", 4)]),
        sa("keen::AlbedoTintShaderData[2]", "keen::AlbedoTintShaderData", 2, 32),
        sa("keen::Vector2[2]", "keen::Vector2", 2, 16),
        sa("keen::float[2]", f, 2, 8),
        st(
            T_PBR,
            244,
            &[
                ("albedoMap", "keen::TextureHandle[2]", 0x14), ("normalMap", "keen::TextureHandle[2]", 0x1c), ("materialParamsMap", "keen::TextureHandle[2]", 0x2c),
                ("texCoordScaling", "keen::Vector2[2]", 0x3c), ("constantReflectance", "keen::float[2]", 0x5c), ("albedoTintShaderData", "keen::AlbedoTintShaderData[2]", 0x6c),
                ("multiplyAlbedoVertexColorChannelSwizzle", u, 0x98), ("flags", "keen::PbrMaterialFlags", 0xf0),
            ],
        ),
        st(T_TEXTURE, 48, &[("width", u, 0), ("height", u, 4), ("format", "keen::PixelFormat", 8), ("content", "keen::ResourceContentReference", 16)]),
        st("keen::Matrix33", 36, &[("x", "keen::Vector3", 0), ("y", "keen::Vector3", 12), ("z", "keen::Vector3", 24)]),
        st("keen::Matrix43", 48, &[("rot", "keen::Matrix33", 0), ("pos", "keen::Vector3", 36)]),
        st("keen::JointPose", 40, &[("orientation", "keen::Quaternion", 0), ("position", "keen::Vector3", 16), ("scale", "keen::Vector3", 28)]),
        ar(u),
        ar("keen::Matrix43"),
        ar("keen::Quaternion"),
        ar("keen::JointPose"),
        st(
            T_HIERARCHY,
            44,
            &[
                ("jointNames", ba(u), 0), ("jointParentIndices", ba("keen::uint16"), 8), ("skinToJointMatrices", ba("keen::Matrix43"), 16),
                ("jointCount", u, 24), ("defaultPose", ba("keen::Quaternion"), 28), ("defaultPoseJoints", ba("keen::JointPose"), 36),
            ],
        ),
        rec(T_CLIP, K_STRUCT, 48),
    ];
    for r in v.iter_mut() {
        if let Some((_, l)) = ROOTS.iter().find(|(n, _)| *n == r.name) {
            r.layout = *l;
        }
        if r.name == T_PBR {
            r.layout = PBR_LAYOUT;
        }
    }
    TypeDb::from_records(v)
}

// ---------------------------------------------------------------- a blob encoder (the decoder's inverse, for fixtures)

fn put(db: &TypeDb, t: &TypeRec, v: &Value, b: &mut Vec<u8>, o: usize) {
    let int = |b: &mut Vec<u8>, o: usize, size: u32, x: u64| b[o..o + size as usize].copy_from_slice(&x.to_le_bytes()[..size as usize]);
    match (t.kind, v) {
        (_, Value::Null) => {}
        (K_TYPEDEF, _) => put(db, db.get(t.inner.as_deref().unwrap()).unwrap(), v, b, o),
        (K_F32, _) => b[o..o + 4].copy_from_slice(&(v.f64().unwrap() as f32).to_le_bytes()),
        (K_BOOL | K_U8 | K_U16 | K_U32 | K_U64, _) => int(b, o, t.size, v.u64().unwrap()),
        (K_ENUM, Value::Enum(n, _)) => int(b, o, t.size, t.values.iter().find(|x| &x.0 == n).unwrap_or_else(|| panic!("{} has no {n}", t.name)).1),
        (K_ENUM, _) => int(b, o, t.size, v.u64().unwrap()),
        (k, Value::Flags(names, _)) if (K_BM8..=K_BM64).contains(&k) => {
            let e = db.get(t.inner.as_deref().unwrap()).unwrap();
            let bits: u64 = names.iter().map(|n| 1u64 << e.values.iter().find(|x| &x.0 == n).unwrap_or_else(|| panic!("{} has no {n}", e.name)).1).sum();
            int(b, o, t.size, bits)
        }
        (K_STRUCT, Value::Struct(fields)) => {
            for (n, fv) in fields {
                let f = t.fields.iter().find(|f| &f.name == n).unwrap_or_else(|| panic!("{} has no field {n}", t.name));
                put(db, db.get(f.type_name.as_deref().unwrap()).unwrap(), fv, b, o + f.offset as usize);
            }
        }
        (K_STATIC_ARRAY, Value::Array(items)) => {
            let el = db.get(t.inner.as_deref().unwrap()).unwrap();
            for (i, x) in items.iter().enumerate() {
                put(db, el, x, b, o + i * el.size as usize);
            }
        }
        (K_GUID | K_OBJECT_REF, Value::Guid(g)) => b[o..o + 16].copy_from_slice(g),
        (K_BLOB_STRING, Value::Str(s)) => {
            let base = b.len();
            b.extend_from_slice(s.as_bytes());
            b[o..o + 4].copy_from_slice(&((base - o) as i32).to_le_bytes());
            b[o + 4..o + 8].copy_from_slice(&(s.len() as u32).to_le_bytes());
        }
        (K_BLOB_ARRAY, Value::Bytes(x)) => {
            let base = b.len();
            b.extend_from_slice(x);
            b[o..o + 4].copy_from_slice(&((base - o) as i32).to_le_bytes());
            b[o + 4..o + 8].copy_from_slice(&(x.len() as u32).to_le_bytes());
        }
        (K_BLOB_ARRAY, Value::Array(items)) => {
            let el = db.get(t.inner.as_deref().unwrap()).unwrap();
            while b.len() % 8 != 0 {
                b.push(0);
            }
            let base = b.len();
            b.resize(base + items.len() * el.size as usize, 0);
            b[o..o + 4].copy_from_slice(&((base - o) as i32).to_le_bytes());
            b[o + 4..o + 8].copy_from_slice(&(items.len() as u32).to_le_bytes());
            for (i, x) in items.iter().enumerate() {
                put(db, el, x, b, base + i * el.size as usize);
            }
        }
        (k, v) => panic!("cannot encode {v:?} as {} (kind {k:#x})", t.name),
    }
}

fn enc(db: &TypeDb, ty: &str, v: &Value) -> Vec<u8> {
    let t = db.get(ty).unwrap();
    let mut b = vec![0u8; t.size as usize];
    put(db, t, v, &mut b, 0);
    b
}

fn s(fields: Vec<(&str, Value)>) -> Value {
    Value::Struct(fields.into_iter().map(|(k, v)| (k.to_string(), v)).collect())
}
fn u(x: u64) -> Value {
    Value::UInt(x)
}
fn fl(x: f64) -> Value {
    Value::Float(x)
}
fn g(x: [u8; 16]) -> Value {
    Value::Guid(x)
}
fn e(n: &str) -> Value {
    Value::Enum(n.into(), 0)
}
fn flags(n: &[&str]) -> Value {
    Value::Flags(n.iter().map(|x| x.to_string()).collect(), 0)
}
fn a(v: Vec<Value>) -> Value {
    Value::Array(v)
}
fn v3(x: f64, y: f64, z: f64) -> Value {
    s(vec![("x", fl(x)), ("y", fl(y)), ("z", fl(z))])
}
fn q4(x: f64, y: f64, z: f64, w: f64) -> Value {
    s(vec![("x", fl(x)), ("y", fl(y)), ("z", fl(z)), ("w", fl(w))])
}
fn id(x: u64) -> Value {
    s(vec![("value", u(x))])
}
fn rcr(h: ContentHash) -> Value {
    s(vec![("hash", s(vec![("size", u(h.size as u64)), ("hash0", u(h.h[0] as u64)), ("hash1", u(h.h[1] as u64)), ("hash2", u(h.h[2] as u64))]))])
}
fn range(start: u64, count: u64) -> Value {
    s(vec![("start", u(start)), ("count", u(count))])
}

// ---------------------------------------------------------------- the tiny creator

const ZERO: [u8; 16] = [0; 16];
const HEAD_ITEM: u8 = 10;
const HAIR_ITEM: u8 = 11;
const ARMOUR_ITEM: u8 = 13;
const BROKEN_ITEM: u8 = 15;
const NPC_ITEM: u8 = 16;
const HEAD_M: u8 = 20;
const HEAD_F: u8 = 21;
const HAIR_MODEL: u8 = 22;
const BROKEN_MODEL: u8 = 23;
const MISSING_MODEL: u8 = 24;
const SKIN_MAT: u8 = 30;
const HAIR_MAT: u8 = 31;
const ODD_MAT: u8 = 32;
const SKELETON: u8 = 40;
const GRADIENT: u8 = 50;
const SKIN: u32 = 0x111;
const HAIR: u32 = 0x222;
const Q21: u32 = (1 << 21) - 1;

fn female_shape() -> [u8; 16] {
    super::guid_of(mesh::BLEND_SHAPES[0].1)
}

/// A PNTCT head of 3 skinned vertices with a Female morph: positions (1,-1,-1), (-1,1,-1), (-1,-1,1) in the box
/// offset -1, scale 2; normal +x, tangent +y with w -1, colour 10 20 30 40, uv (0.5, 0.25); every vertex on model joint 1
/// (skinningMap [0, 1]) at weight 255; morph +0.5 x; indices 0 1 2. Ranges: vertex 0..72, skin 72..96, blend 96..114,
/// index 116..122.
fn head_blob() -> Vec<u8> {
    let mut b = Vec::new();
    for q in [[Q21, 0, 0], [0, Q21, 0], [0, 0, Q21]] {
        let lo = (q[0] << 11) | (q[1] >> 10);
        let hi = q[2] | ((q[1] & 0x3ff) << 21);
        b.extend_from_slice(&lo.to_le_bytes());
        b.extend_from_slice(&hi.to_le_bytes());
    }
    for _ in 0..3 {
        b.extend_from_slice(&(511u32 | 1 << 30).to_le_bytes());
    }
    for _ in 0..3 {
        b.extend_from_slice(&((511u32 << 10) | 3 << 30).to_le_bytes());
    }
    for _ in 0..3 {
        b.extend_from_slice(&[10, 20, 30, 40]);
    }
    for _ in 0..3 {
        b.extend_from_slice(&0x3800u16.to_le_bytes());
        b.extend_from_slice(&0x3400u16.to_le_bytes());
    }
    assert_eq!(b.len(), 72);
    for _ in 0..3 {
        b.extend_from_slice(&[1, 0, 0, 0, 255, 0, 0, 0]);
    }
    for _ in 0..3 {
        b.extend_from_slice(&[0x00, 0x38, 0, 0, 0, 0]);
    }
    b.extend_from_slice(&[0, 0]);
    for i in [0u16, 1, 2] {
        b.extend_from_slice(&i.to_le_bytes());
    }
    assert_eq!(b.len(), 122);
    b
}

fn head_model(name: &str, h: ContentHash, mat: u8) -> Value {
    s(vec![
        ("debugName", Value::Str(name.into())),
        ("positionScale", v3(2.0, 2.0, 2.0)),
        ("positionOffset", v3(-1.0, -1.0, -1.0)),
        ("materials", a(vec![s(vec![("material", g(guid(mat))), ("renderEffectId", e("Pbr")), ("materialFlags", flags(&["Foliage"]))])])),
        (
            "meshes",
            a(vec![s(vec![
                ("materialIndex", u(0)), ("vertexCount", u(3)), ("indexOffset", u(0)), ("indexCount", u(3)), ("vertexDataByteOffset", u(0)),
                ("blendShapeByteOffset", u(0)), ("skinVertexOffset", u(0)), ("vertexFormat", e("PNTCT")), ("vertexStride", u(24)),
                ("positionQuantization", e("x21y21z21_unorm")),
            ])]),
        ),
        ("lods", a(vec![s(vec![("meshOffset", u(0)), ("meshCount", u(1)), ("pixelSize", fl(0.0))])])),
        ("hierarchy", g(guid(SKELETON))),
        ("blendShapes", a(vec![s(vec![("id", g(female_shape()))])])),
        ("skinningMap", a(vec![u(0), u(1)])),
        ("renderData", rcr(h)),
        ("vertexData", range(0, 72)),
        ("skinningData", range(72, 24)),
        ("blendShapeData", range(96, 18)),
        ("indexData", range(116, 6)),
    ])
}

/// A rigid P-format hair card (positions 4 x f16), indices `idx`.
fn card_blob(idx: [u16; 3]) -> Vec<u8> {
    let mut b = Vec::new();
    for p in [[0u16, 0x3c00, 0], [0x3c00, 0x3c00, 0], [0, 0x4000, 0x3c00]] {
        for x in p {
            b.extend_from_slice(&x.to_le_bytes());
        }
        b.extend_from_slice(&0x3c00u16.to_le_bytes());
    }
    for i in idx {
        b.extend_from_slice(&i.to_le_bytes());
    }
    b
}

fn card_model(name: &str, h: ContentHash) -> Value {
    s(vec![
        ("debugName", Value::Str(name.into())),
        ("positionScale", v3(1.0, 1.0, 1.0)),
        ("positionOffset", v3(0.0, 0.0, 0.0)),
        ("materials", a(vec![s(vec![("material", g(guid(HAIR_MAT))), ("renderEffectId", e("Pbr"))])])),
        (
            "meshes",
            a(vec![s(vec![
                ("materialIndex", u(0)), ("vertexCount", u(3)), ("indexOffset", u(0)), ("indexCount", u(3)), ("vertexDataByteOffset", u(0)),
                ("vertexFormat", e("P")), ("vertexStride", u(8)), ("positionQuantization", e("none")),
            ])]),
        ),
        ("lods", a(vec![s(vec![("meshOffset", u(0)), ("meshCount", u(1))])])),
        ("renderData", rcr(h)),
        ("vertexData", range(0, 24)),
        ("indexData", range(24, 6)),
    ])
}

fn image(off: u64, w: u64, h: u64, levels: u64, fmt: &str, c: ContentHash) -> Value {
    s(vec![
        ("dataOffset", u(off)),
        ("texture", s(vec![("width", u(w)), ("height", u(h)), ("levelCount", u(levels)), ("format", e(fmt)), ("content", rcr(c))])),
    ])
}

fn pbr(db: &TypeDb, flag_names: &[&str], tint_bits: u64) -> Value {
    let tint = |bits| s(vec![("enableLayerBitMask", u(bits)), ("maskMaps", a(vec![u(0), u(0), u(0)]))]);
    let block = s(vec![
        // every field per layer, as the client has them; layer 1 differs so a read of the wrong layer shows
        ("texCoordScaling", a(vec![s(vec![("x", fl(8.0)), ("y", fl(8.0))]), s(vec![("x", fl(0.0)), ("y", fl(0.0))])])),
        ("constantReflectance", a(vec![fl(0.5), fl(0.0)])),
        ("albedoTintShaderData", a(vec![tint(tint_bits), tint(0)])),
        ("flags", u(flag_names.iter().map(|n| 1u64 << super::PBR_FLAGS.iter().position(|x| x == n).unwrap()).sum())),
    ]);
    Value::Bytes(enc(db, T_PBR, &block))
}

/// The 2048x8 BC4 tint mask: 12 levels, each filled with 0x30 + its level number (passthrough check). Bits 4 and 5
/// make index codes 6 and 7 (black and white), so no level is one colour.
fn bc4_chain() -> Vec<u8> {
    let mut b = Vec::new();
    for l in 0..12u32 {
        let n = Format::Bc4.level_size(2048 >> l, (8 >> l).max(1));
        b.extend(std::iter::repeat_n(0x30 + l as u8, n));
    }
    b
}

/// A 16x16 BC1 chain of one red block (both endpoints 0xf800): every level one colour.
fn flat_bc1_chain() -> Vec<u8> {
    let block = [0x00, 0xf8, 0x00, 0xf8, 0, 0, 0, 0];
    (0..5u32).flat_map(|l| std::iter::repeat_n(block, Format::Bc1.level_size(16 >> l, 16 >> l) / 8).flatten()).collect()
}

struct Fixture {
    res: Vec<Res>,
    contents: Vec<(ContentHash, Vec<u8>)>,
    layouts: Vec<(u32, u32)>,
}

fn fixture(db: &TypeDb) -> Fixture {
    let th = |n: &str| fnv1a32(n.as_bytes());
    let mut res = Vec::new();
    let mut contents = Vec::new();
    let add = |ty: &str, gu: [u8; 16], v: &Value, res: &mut Vec<Res>| res.push(Res { guid: gu, type_hash: th(ty), part: 0, data: enc(db, ty, v) });
    // contents
    let head = head_blob();
    let (head_h, head_f_h) = (ch(head.len(), 1), ch(head.len(), 2));
    let card = card_blob([0, 1, 2]);
    let card_h = ch(card.len(), 3);
    let broken = card_blob([0, 1, 5]);
    let broken_h = ch(broken.len(), 4);
    let albedo: Vec<u8> = (0..80).collect();
    let albedo_h = ch(80, 10);
    let normal = vec![0u8; 16];
    let normal_h = ch(16, 11);
    let tint = bc4_chain();
    let tint_h = ch(tint.len(), 12);
    let bc6 = vec![0u8; 16];
    let bc6_h = ch(16, 13);
    let hair = flat_bc1_chain();
    let hair_h = ch(hair.len(), 14);
    let grad = vec![255u8, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
    let grad_h = ch(16, 15);
    contents.extend([(head_h, head.clone()), (head_f_h, head), (card_h, card), (broken_h, broken), (albedo_h, albedo), (normal_h, normal), (tint_h, tint), (bc6_h, bc6), (hair_h, hair), (grad_h, grad)]);

    // creator
    let color = |cid: u32, rgb: [f64; 3], grad: [u8; 16], know: u64| {
        s(vec![
            ("colorPresetId", id(cid as u64)),
            ("color", s(vec![("red", fl(rgb[0])), ("green", fl(rgb[1])), ("blue", fl(rgb[2])), ("intensity", fl(1.0))])),
            ("uiDisplayColor", s(vec![("red", fl(0.9)), ("green", fl(0.7)), ("blue", fl(0.6))])),
            ("colorGradient", g(grad)),
            ("knowledgeRequirementQuery", s(vec![("knowledgeOrQueryId", u(know))])),
        ])
    };
    let view = |x, y, z, d, p, yw, fov| s(vec![("lookAt", v3(x, y, z)), ("distance", fl(d)), ("pitch", fl(p)), ("yaw", fl(yw)), ("fov", fl(fov))]);
    let views = s(vec![("fullBody", view(-1.1, 0.97, 0.0, 4.6, 2.0, 148.5, 30.0)), ("head", view(-0.3, 1.6, 0.0, 3.8, -8.1, 159.5, 12.0))]);
    let item = |r: u8| s(vec![("itemReference", g(guid(r))), ("previewImage", s(vec![("image", g(guid(r + 100)))]))]);
    let bundle = s(vec![
        ("version", u(1)),
        (
            "characterCustomizationOptions",
            s(vec![
                ("presets", a(vec![s(vec![("presetObject", g(guid(60))), ("previewImage", s(vec![("image", g(guid(70)))]))]), s(vec![("presetObject", g(guid(61)))])])),
                ("hairItems", a(vec![item(HAIR_ITEM)])),
                ("beardItems", a(vec![s(vec![("itemReference", g(ZERO))])])),
                ("skinColors", a(vec![color(SKIN, [0.8, 0.5, 0.4], ZERO, 0)])),
                ("hairColors", a(vec![color(HAIR, [0.0, 0.0, 0.0], guid(GRADIENT), 0x99)])),
                ("eyeColors", a(vec![color(0x333, [0.1, 0.3, 0.6], ZERO, 0)])),
                ("eyeBrowColors", a(vec![color(0x444, [0.2, 0.1, 0.05], ZERO, 0)])),
                ("voices", a(vec![s(vec![("voice", g(guid(80)))])])),
            ]),
        ),
        ("characterViews", s(vec![("characterCustomizationPregame", views.clone()), ("characterCustomizationIngame", views)])),
    ]);
    add(T_BUNDLE, super::guid_of(UI_BUNDLE), &bundle, &mut res);
    let refs = |chest: [u8; 16]| s(vec![("head", g(guid(HEAD_ITEM))), ("hair", g(guid(HAIR_ITEM))), ("beard", g(ZERO)), ("chest", g(chest)), ("armourUpperBody", g(guid(ARMOUR_ITEM)))]);
    let preset = |pid: u64, gender: &str, chest| {
        s(vec![
            ("presetId", id(pid)), ("gender", e(gender)), ("voicePackId", u(id_of(&guid(80)) as u64)), ("skinColorPresetId", id(SKIN as u64)),
            ("hairColorPresetId", id(HAIR as u64)), ("beardColorPresetId", id(HAIR as u64)), ("eyeColorPresetId", id(0x333)),
            ("eyeBrowColorPresetId", id(0x444)), ("references", refs(chest)),
        ])
    };
    let coll = s(vec![("presets", a(vec![preset(id_of(&guid(60)) as u64, "Male", guid(BROKEN_ITEM)), preset(0x1234, "Female", guid(NPC_ITEM))]))]);
    add(T_COLLECTION, super::guid_of(COLLECTION), &coll, &mut res);

    // items
    let it = |name: &str, slot: &str, vm: [u8; 16], vms: Vec<Value>, hide: &[&str], shapes: &[&str]| {
        s(vec![
            ("debugName", Value::Str(name.into())),
            ("equipment", s(vec![("slot", e(slot)), ("visualModel", g(vm)), ("visualModels", a(vms)), ("hideMask", flags(hide)), ("blendShapeMask", flags(shapes))])),
        ])
    };
    add(T_ITEM, guid(14), &it("Sword", "Armor_UpperBody", guid(99), vec![], &[], &[]), &mut res);
    add(T_ITEM, guid(HEAD_ITEM), &it("VC_Head_Male", "BodyPart_Head", guid(HEAD_M), vec![s(vec![("mask", flags(&["Female"])), ("model", g(guid(HEAD_F)))])], &[], &["Jaw03"]), &mut res);
    add(T_ITEM, guid(HAIR_ITEM), &it("VC_Hair_Bun", "BodyPart_Hair", guid(HAIR_MODEL), vec![], &[], &[]), &mut res);
    add(T_ITEM, guid(12), &it("VC_Dummy_Head", "BodyPart_Head", guid(HEAD_M), vec![], &[], &[]), &mut res);
    // the starter shirt: its own colours (keen::Color 0xAABBGGRR), and a female entry without a model
    let mut shirt = it("Armor_T0_Starter_Chest", "Armor_UpperBody", guid(MISSING_MODEL), vec![s(vec![("mask", flags(&["Female"])), ("model", g(ZERO))])], &["BodyPart_Chest"], &["NoArmor"]);
    if let Value::Struct(f) = &mut shirt {
        f.push(("itemColorCombinationSetup".into(), s(vec![("color0", u(0xff33_2211)), ("color1", u(0xff66_5544)), ("color2", u(0xff99_8877)), ("isSet", Value::Bool(true))])));
    }
    add(T_ITEM, guid(ARMOUR_ITEM), &shirt, &mut res);
    add(T_ITEM, guid(BROKEN_ITEM), &it("VC_Body_Broken", "BodyPart_Chest", guid(BROKEN_MODEL), vec![], &[], &[]), &mut res);
    // an NPC preset's own clothes: not art (only the creator presets' are)
    add(T_ITEM, guid(NPC_ITEM), &it("Vanity_TX_Npc_Chest", "BodyPart_Chest", guid(98), vec![], &[], &[]), &mut res);

    // models
    add(T_MODEL, guid(HEAD_M), &head_model("char_head_male", head_h, SKIN_MAT), &mut res);
    add(T_MODEL, guid(HEAD_F), &head_model("char_head_female", head_f_h, ODD_MAT), &mut res);
    add(T_MODEL, guid(HAIR_MODEL), &card_model("char_hair_bun", card_h), &mut res);
    add(T_MODEL, guid(BROKEN_MODEL), &card_model("char_broken", broken_h), &mut res);

    // materials
    let mat = |name: &str, sig: u64, data: Value, images: Vec<Value>| {
        s(vec![("debugName", Value::Str(name.into())), ("effectId", e("Pbr")), ("dataTypeSignature", u(sig)), ("data", data), ("images", a(images))])
    };
    let skin_images = vec![
        image(0x14, 8, 8, 2, "BC7_srgb_block", albedo_h),
        image(0x1c, 4, 4, 1, "BC5_unorm_block", normal_h),
        image(0x70, 2048, 8, 12, "BC4_unorm_block", tint_h),
        image(0x2c, 4, 4, 1, "BC6H_ufloat_block", bc6_h),
    ];
    add(T_MATERIAL, guid(SKIN_MAT), &mat("char_skin_tint", PBR_LAYOUT as u64, pbr(db, &["SampleAo"], 3), skin_images), &mut res);
    add(T_MATERIAL, guid(HAIR_MAT), &mat("char_hairstyle", PBR_LAYOUT as u64, pbr(db, &["EnableHashedAlpha", "EnableGradientMap"], 0), vec![image(0x14, 16, 16, 5, "BC1_RGB_unorm_block", hair_h)]), &mut res);
    add(T_MATERIAL, guid(ODD_MAT), &mat("char_future", 0xdead_beef, pbr(db, &[], 0), vec![image(0x14, 4, 4, 1, "BC1_RGB_unorm_block", hair_h)]), &mut res);
    add(T_TEXTURE, guid(GRADIENT), &s(vec![("width", u(4)), ("height", u(1)), ("format", e("R8G8B8A8_srgb")), ("content", rcr(grad_h))]), &mut res);

    // skeleton: root at the origin, joint 1 one metre up; the clip
    let m43 = |ty: f64| s(vec![("rot", s(vec![("x", v3(1.0, 0.0, 0.0)), ("y", v3(0.0, 1.0, 0.0)), ("z", v3(0.0, 0.0, 1.0))])), ("pos", v3(0.0, ty, 0.0))]);
    let pose = |p: [f64; 3]| s(vec![("orientation", q4(0.0, 0.0, 0.0, 1.0)), ("position", v3(p[0], p[1], p[2])), ("scale", v3(1.0, 1.0, 1.0))]);
    let skel = s(vec![
        ("jointNames", a(vec![u(1), u(2)])),
        ("jointParentIndices", a(vec![u(0xffff), u(0)])),
        ("skinToJointMatrices", a(vec![m43(0.0), m43(-1.0)])),
        ("jointCount", u(2)),
        ("defaultPose", a(vec![q4(0.0, 0.0, 0.0, 1.0), q4(0.0, 0.0, 0.0, 1.0), q4(0.0, 0.0, 0.0, 0.0), q4(0.0, 1.0, 0.0, 0.0), q4(1.0, 1.0, 1.0, 0.0), q4(1.0, 1.0, 1.0, 0.0)])),
        // padded past the joint count, as the game pads it to a multiple of 4
        ("defaultPoseJoints", a(vec![pose([0.0; 3]), pose([0.0, 1.0, 0.0]), pose([0.0; 3])])),
    ]);
    add(T_HIERARCHY, guid(SKELETON), &skel, &mut res);
    res.push(Res { guid: super::guid_of(IDLE_MALE), type_hash: th(T_CLIP), part: 0, data: tiny_clip(anim::hierarchy_hash(&[1, 2])) });
    let layouts = ROOTS.iter().map(|&(n, l)| (th(n), l)).collect();
    Fixture { res, contents, layouts }
}

fn game_source(k: &Kfc) -> GameSource {
    GameSource { path: "/fake/game".into(), build: crate::gameart::build_of(&k.version), kfc_version: k.version.clone(), steam_build: Some("27410447".into()), exe_sha256: None, layouts: None }
}

fn write_client(dir: &Path, f: &Fixture) {
    build_kfc(dir, "enshrouded", "1326332|^/test|2026-12-15", &f.res, &f.contents, &f.layouts);
}

fn extract(game: &Path, dest: &Path, db: &TypeDb) -> Result<SourceInfo> {
    let k = Kfc::open_unpatched(&game.join("enshrouded.kfc"))?;
    extract_from(&k, db, game_source(&k), dest, &CharacterOptions { threads: Some(2), ..Default::default() }, std::time::Instant::now(), &mut crate::task::NoProgress)
}

fn read_index(dest: &Path) -> Json {
    serde_json::from_slice(&std::fs::read(dest.join(INDEX)).unwrap()).unwrap()
}

/// A float stream's values as a reader of the contract sees them: f32, f16, or normalized i16.
fn f32s(bin: &[u8], s: &Json) -> Vec<f32> {
    let (o, n) = (s["offset"].as_u64().unwrap() as usize, (s["count"].as_u64().unwrap() * s["size"].as_u64().unwrap()) as usize);
    match (s["type"].as_str().unwrap(), s["normalized"].as_bool().unwrap()) {
        ("f32", false) => bin[o..o + 4 * n].chunks_exact(4).map(|c| f32::from_le_bytes(c.try_into().unwrap())).collect(),
        ("f16", false) => bin[o..o + 2 * n].chunks_exact(2).map(|c| super::mesh::f16(u16::from_le_bytes([c[0], c[1]]))).collect(),
        ("i16", true) => bin[o..o + 2 * n].chunks_exact(2).map(|c| (i16::from_le_bytes([c[0], c[1]]) as f32 / 32767.0).max(-1.0)).collect(),
        (t, nm) => panic!("not a float stream: {t} normalized {nm}"),
    }
}

fn close(a: &[f32], b: &[f32]) -> bool {
    a.len() == b.len() && a.iter().zip(b).all(|(x, y)| (x - y).abs() < 1e-4)
}

// ---------------------------------------------------------------- tests

#[test]
fn extracts_the_tiny_creator_into_the_contract() {
    let db = types();
    let game = Tmp::new("char-game");
    let data = Tmp::new("char-data");
    let dest = data.0.join("character-assets");
    write_client(&game.0, &fixture(&db));
    let info = extract(&game.0, &dest, &db).unwrap();
    assert_eq!((info.kind.as_str(), info.source.as_str(), info.recipe), ("character", "game", Some(RECIPE)));
    let ix = read_index(&dest);
    assert_eq!((ix["format"].as_u64(), ix["yawSign"].as_i64(), ix["texCap"].as_u64()), (Some(1), Some(-1), Some(1024)));
    assert_eq!(ix["blendShapes"][0], "Female");
    assert_eq!(ix["blendShapes"].as_array().unwrap().len(), 26, "the order check found the game's flags");

    // presets: the creator's first, the NPC after (number 0); a tile without its preset is a problem
    let presets = ix["presets"].as_array().unwrap();
    assert_eq!(presets.len(), 2);
    let p1 = &presets[0];
    assert_eq!((p1["number"].as_u64(), p1["gender"].as_str()), (Some(1), Some("male")));
    assert_eq!(p1["id"], id8(&guid(60)));
    assert_eq!(p1["parts"]["head"], id8(&guid(HEAD_ITEM)));
    assert_eq!(p1["parts"]["beard"], "00000000");
    assert_eq!(p1["parts"]["armourUpperBody"], id8(&guid(ARMOUR_ITEM)));
    assert!(p1["parts"].get("feet").is_none(), "a part the game's references lack is left out");
    assert_eq!(p1["colors"]["skin"], "00000111");
    assert_eq!(p1["previewImage"], crate::gameart::kfc::guid_text(&guid(70)));
    assert_eq!((presets[1]["number"].as_u64(), presets[1]["gender"].as_str(), presets[1]["id"].as_str()), (Some(0), Some("female"), Some("00001234")));
    let problems: Vec<String> = ix["problems"].as_array().unwrap().iter().map(|p| p.as_str().unwrap().to_string()).collect();
    let has = |needle: &str| problems.iter().any(|p| p.contains(needle));
    assert!(has("creator tile 2"), "{problems:?}");

    // lists, colours, gradient
    assert_eq!(ix["lists"]["hairstyles"][0], id8(&guid(HAIR_ITEM)));
    assert_eq!(ix["lists"]["beards"][0], "00000000");
    assert_eq!(ix["lists"]["skin"][0], "00000111");
    let skin = &ix["colors"]["00000111"];
    assert_eq!(skin["kinds"][0], "skin");
    assert_eq!(skin["number"]["skin"], 1);
    assert_eq!(skin["tint"], serde_json::json!([204, 128, 102]));
    assert!(skin["gradient"].is_null());
    let hair = &ix["colors"]["00000222"];
    assert_eq!(hair["knowledge"], "00000099");
    assert_eq!(hair["gradient"]["file"], "grad/00000222.webp");
    let gimg = crate::gameart::image::decode_webp(&std::fs::read(dest.join("grad/00000222.webp")).unwrap()).unwrap();
    assert_eq!((gimg.w, gimg.h, &gimg.px[..8]), (4, 1, &[255u8, 0, 0, 255, 0, 255, 0, 255][..]));

    // views: lookAt x mirrored, the game's yaw kept
    let fb = &ix["views"]["pregame"]["fullBody"];
    assert!(close(&[fb["lookAt"][0].as_f64().unwrap() as f32, fb["yaw"].as_f64().unwrap() as f32], &[1.1, 148.5]));
    assert!(ix["views"]["ingame"]["head"].is_object());

    // items: VC_ ones and what a preset names; not dummies or swords
    let items = ix["items"].as_object().unwrap();
    assert_eq!(items.len(), 4, "{:?}", items.keys());
    let head = &ix["items"][id8(&guid(HEAD_ITEM))];
    assert_eq!((head["name"].as_str(), head["slot"].as_str()), (Some("VC_Head_Male"), Some("BodyPart_Head")));
    assert_eq!(head["visualModel"], id8(&guid(HEAD_M)));
    assert_eq!(head["visualModels"][0]["mask"][0], "Female");
    assert_eq!(head["visualModels"][0]["model"], id8(&guid(HEAD_F)));
    assert_eq!(head["blendShapeMask"][0], "Jaw03");
    let shirt = &ix["items"][id8(&guid(ARMOUR_ITEM))];
    assert_eq!(shirt["hideMask"][0], "BodyPart_Chest");
    assert_eq!(shirt["tints"], serde_json::json!([[0x11, 0x22, 0x33], [0x44, 0x55, 0x66], [0x77, 0x88, 0x99]]), "the item's own colours, red first");
    assert_eq!(shirt["visualModels"], serde_json::json!([{"mask": ["Female"], "model": null}]), "an entry without a model is kept");
    assert!(head["tints"].is_null(), "an item without isSet has no tints");
    assert_eq!(info.counts.get("itemTints").copied(), Some(1));
    assert_eq!(ix["itemNames"]["VC_Hair_Bun"], id8(&guid(HAIR_ITEM)));
    assert!(ix["itemNames"].get("Sword").is_none() && ix["itemNames"].get("VC_Dummy_Head").is_none());
    assert!(ix["itemNames"].get("Vanity_TX_Npc_Chest").is_none(), "an NPC preset's clothes are not extracted");
    assert_eq!(presets[1]["parts"]["chest"], id8(&guid(NPC_ITEM)), "but the NPC preset still names them");
    assert_eq!(ix["partSlots"][2]["part"], "beard");
    assert_eq!(ix["partSlots"][2]["mask"].as_array().unwrap().len(), 17);
    let upper = ix["partSlots"].as_array().unwrap().iter().find(|s| s["part"] == "armourUpperBody").unwrap();
    assert_eq!((upper["mask"].clone(), upper["shield"].as_bool()), (serde_json::json!(["Female", "Tight", "ArmsTight01"]), Some(true)));
    assert_eq!(ix["partSlots"][0]["shield"], false);

    // models: the head decoded right-handed with skin and morph; the broken and the missing model are problems
    let models = ix["models"].as_object().unwrap();
    assert_eq!(models.len(), 3, "{:?}", models.keys());
    assert!(has("index past its vertex group") && has("VC_Body_Broken"), "{problems:?}");
    assert!(has(&crate::gameart::kfc::guid_text(&guid(MISSING_MODEL))), "{problems:?}");
    let m = &ix["models"][id8(&guid(HEAD_M))];
    assert_eq!((m["name"].as_str(), m["skeleton"].as_str()), (Some("char_head_male"), Some(id8(&guid(SKELETON)).as_str())));
    let bin = std::fs::read(dest.join(m["file"].as_str().unwrap())).unwrap();
    assert_eq!(bin.len() as u64, m["bytes"].as_u64().unwrap());
    let grp = &m["groups"][0];
    assert_eq!(grp["vertexCount"], 3);
    assert!(close(&f32s(&bin, &grp["streams"]["position"])[..3], &[-1.0, -1.0, -1.0]), "x mirrored");
    assert!(close(&f32s(&bin, &grp["streams"]["normal"])[..3], &[-1.0, 0.0, 0.0]));
    assert!(close(&f32s(&bin, &grp["streams"]["tangent"])[..4], &[0.0, 1.0, 0.0, 1.0]), "tangent w negated");
    assert!(close(&f32s(&bin, &grp["streams"]["uv"])[..2], &[0.5, 0.25]));
    assert!(close(&f32s(&bin, &grp["morphs"]["Female"])[..3], &[-0.5, 0.0, 0.0]));
    let c = &grp["streams"]["color"];
    assert_eq!((c["type"].as_str(), c["normalized"].as_bool()), (Some("u8"), Some(true)));
    let co = c["offset"].as_u64().unwrap() as usize;
    assert_eq!(&bin[co..co + 4], &[10, 20, 30, 40]);
    // the compact encodings: the game's halves for uv and morphs, normalized i16 for unit vectors, a byte per joint
    let ty = |s: &Json| (s["type"].as_str().unwrap().to_string(), s["normalized"].as_bool().unwrap());
    assert_eq!(ty(&grp["streams"]["position"]), ("f32".into(), false));
    assert_eq!(ty(&grp["streams"]["normal"]), ("i16".into(), true));
    assert_eq!(ty(&grp["streams"]["tangent"]), ("i16".into(), true));
    assert_eq!(ty(&grp["streams"]["uv"]), ("f16".into(), false));
    assert_eq!(ty(&grp["morphs"]["Female"]), ("f16".into(), false));
    assert_eq!(ty(&grp["streams"]["joints"]), ("u8".into(), false));
    let jo = grp["streams"]["joints"]["offset"].as_u64().unwrap() as usize;
    assert_eq!(bin[jo], 1, "through skinningMap");
    let wo = grp["streams"]["weights"]["offset"].as_u64().unwrap() as usize;
    assert_eq!(&bin[wo..wo + 4], &[255, 0, 0, 0]);
    let sm = &m["submeshes"][0];
    assert_eq!((sm["group"].as_u64(), sm["material"].as_str(), sm["effect"].as_str()), (Some(0), Some(id8(&guid(SKIN_MAT)).as_str()), Some("Pbr")));
    assert_eq!(sm["flags"][0], "Foliage");
    let io = sm["index"]["offset"].as_u64().unwrap() as usize;
    assert_eq!(&bin[io..io + 6], &[0, 0, 1, 0, 2, 0]);
    assert!(close(&[m["bounds"]["min"][0].as_f64().unwrap() as f32, m["bounds"]["max"][0].as_f64().unwrap() as f32], &[-1.0, 1.0]));
    let hair_m = &ix["models"][id8(&guid(HAIR_MODEL))];
    assert!(hair_m["skeleton"].is_null() && hair_m["groups"][0]["streams"].get("joints").is_none(), "rigid: no skin streams");
    let hb = std::fs::read(dest.join(hair_m["file"].as_str().unwrap())).unwrap();
    assert!(close(&f32s(&hb, &hair_m["groups"][0]["streams"]["position"])[6..9], &[0.0, 2.0, 1.0]), "f16 positions");

    // materials: the block read by name, roles by offset; a material of another block layout is a problem
    let mat = &ix["materials"][id8(&guid(SKIN_MAT))];
    assert_eq!((mat["name"].as_str(), mat["tintBits"].as_u64(), mat["flags"][0].as_str()), (Some("char_skin_tint"), Some(3), Some("SampleAo")));
    assert!(close(&[mat["texCoordScaling"][0].as_f64().unwrap() as f32, mat["constantReflectance"].as_f64().unwrap() as f32], &[8.0, 0.5]));
    assert_eq!(mat["slots"]["tint0"], "albedoTintShaderData[0].maskMaps[0]");
    assert_eq!(mat["slots"]["albedo"], "albedoMap[0]");
    let maps = mat["maps"].as_object().unwrap();
    assert!(maps.contains_key("albedo") && maps.contains_key("normal") && maps.contains_key("tint0"));
    assert!(!maps.contains_key("params"), "the BC6H texture failed: its role is not named");
    assert!(has("BC6H"), "{problems:?}");
    assert_eq!(ix["materials"][id8(&guid(HAIR_MAT))]["flags"], serde_json::json!(["EnableHashedAlpha", "EnableGradientMap"]));
    assert!(ix["materials"].get(id8(&guid(ODD_MAT))).is_none() && has("0xdeadbeef"), "{problems:?}");

    // textures: BCn kept as KTX2 from the first level <= 1024, WebP fallback <= 512
    let tint_id = maps["tint0"].as_str().unwrap();
    let t = &ix["textures"][tint_id];
    assert_eq!((t["format"].as_str(), t["vkFormat"].as_u64(), t["channels"].as_u64(), t["srgb"].as_bool()), (Some("BC4_unorm_block"), Some(139), Some(1), Some(false)));
    assert_eq!((t["gameSize"].clone(), t["size"].clone(), t["levels"].as_u64()), (serde_json::json!([2048, 8]), serde_json::json!([1024, 4]), Some(11)));
    let k = std::fs::read(dest.join(t["ktx2"].as_str().unwrap())).unwrap();
    let (vk, w, h, levels) = ktx2::read(&k).unwrap();
    assert_eq!((vk, w, h, levels.len()), (139, 1024, 4, 11));
    assert!(levels.iter().enumerate().all(|(i, l)| l.iter().all(|&b| b as usize == 0x30 + i + 1)), "the game's blocks, unchanged, from level 1");
    assert_eq!((t["fallback"]["size"].clone(), t["fallback"]["color"].as_str()), (serde_json::json!([512, 2]), Some("l")));
    let fb = crate::gameart::image::decode_webp(&std::fs::read(dest.join(t["fallback"]["file"].as_str().unwrap())).unwrap()).unwrap();
    assert_eq!((fb.w, fb.h), (512, 2));
    let alb = &ix["textures"][maps["albedo"].as_str().unwrap()];
    assert_eq!((alb["srgb"].as_bool(), alb["vkFormat"].as_u64(), alb["levels"].as_u64()), (Some(true), Some(146), Some(2)));
    let nrm = &ix["textures"][maps["normal"].as_str().unwrap()];
    assert_eq!((nrm["channels"].as_u64(), nrm["fallback"]["color"].as_str()), (Some(2), Some("rgb")));
    assert_eq!(ix["textures"].as_object().unwrap().len(), 4);
    // one colour all over: the game's own levels from 4x4 down, mips kept
    let hair_t = &ix["textures"][ix["materials"][id8(&guid(HAIR_MAT))]["maps"]["albedo"].as_str().unwrap()];
    assert_eq!((hair_t["gameSize"].clone(), hair_t["size"].clone(), hair_t["levels"].as_u64(), hair_t["flat"].as_bool()), (serde_json::json!([16, 16]), serde_json::json!([4, 4]), Some(3), Some(true)));
    let hk = std::fs::read(dest.join(hair_t["ktx2"].as_str().unwrap())).unwrap();
    let (_, _, _, hl) = ktx2::read(&hk).unwrap();
    assert!(hl.iter().all(|l| *l == [0x00u8, 0xf8, 0x00, 0xf8, 0, 0, 0, 0]), "the game's own small levels");
    assert_eq!(hair_t["fallback"]["size"], serde_json::json!([4, 4]));
    assert!(alb.get("flat").is_none() && t.get("flat").is_none());

    // skeleton and the still pose (the male clip); the female clip is missing: a problem, no pose
    let sk = &ix["skeletons"][id8(&guid(SKELETON))];
    assert_eq!((sk["jointCount"].as_u64(), sk["parents"].clone()), (Some(2), serde_json::json!([-1, 0])));
    assert_eq!(sk["rest"].as_array().unwrap().len(), 2, "the padding is dropped");
    assert_eq!(sk["hierarchyHash"], format!("{:016x}", anim::hierarchy_hash(&[1, 2])));
    let ib: Vec<f32> = sk["inverseBind"][1].as_array().unwrap().iter().map(|x| x.as_f64().unwrap() as f32).collect();
    assert!(close(&ib[12..15], &[0.0, -1.0, 0.0]));
    let pose = &ix["poses"]["male"];
    assert_eq!((pose["clip"].as_str(), pose["fps"].as_u64(), pose["frames"].as_u64()), (Some(IDLE_MALE), Some(30), Some(5)));
    let l0: Vec<f32> = pose["local"][0]["t"].as_array().unwrap().iter().map(|x| x.as_f64().unwrap() as f32).collect();
    assert!(close(&l0, &[-1.0, 2.0, 3.0]), "the clip's root position, mirrored: {l0:?}");
    let r1: Vec<f32> = pose["local"][1]["r"].as_array().unwrap().iter().map(|x| x.as_f64().unwrap() as f32).collect();
    assert!(close(&r1, &[0.0, -0.70711, 0.0, 0.70711]), "joint 1's constant quarter turn, mirrored: {r1:?}");
    let sk1: Vec<f32> = pose["skin"][1].as_array().unwrap().iter().map(|x| x.as_f64().unwrap() as f32).collect();
    // skin = world(pose) x inverse bind: joint 1 at (1, 3, 3) turned 90 degrees about y, its bind one metre up
    let world = anim::mul(&anim::trs([0.0, 0.0, 0.0, 1.0], [1.0, 2.0, 3.0], [1.0; 3]), &anim::trs([0.0, 0.70711, 0.0, 0.70711], [0.0, 1.0, 0.0], [1.0; 3]));
    let want = anim::col_major(&anim::mirror(&anim::mul(&world, &anim::trs([0.0, 0.0, 0.0, 1.0], [0.0, -1.0, 0.0], [1.0; 3]))));
    assert!(close(&sk1, &want), "{sk1:?} vs {want:?}");
    assert!(ix["poses"].get("female").is_none() && has("pose female"), "{problems:?}");

    // the record
    for (k, v) in [("presets", 2), ("items", 4), ("models", 3), ("materials", 2), ("ktx2", 4), ("webp", 4), ("grad", 1), ("poses", 1), ("skeletons", 1), ("triangles", 3)] {
        assert_eq!(info.counts.get(k).copied(), Some(v), "{k}: {:?}", info.counts);
    }
    assert!(info.counts["ktx2Bytes"] > 0 && info.counts["geoBytes"] > 0);
    assert!(!info.problems.is_empty());
    assert_eq!(read_source(&dest).unwrap().kind, "character");
    // nothing named that was not written
    for t in ix["textures"].as_object().unwrap().values() {
        for f in [&t["ktx2"], &t["fallback"]["file"]] {
            if let Some(f) = f.as_str() {
                assert!(dest.join(f).is_file(), "{f}");
            }
        }
    }
}

#[test]
fn a_changed_layout_turns_the_kind_off_and_keeps_the_old_art() {
    let db = types();
    let game = Tmp::new("char-layout");
    let data = Tmp::new("char-layout-data");
    let dest = data.0.join("character-assets");
    let mut f = fixture(&db);
    write_client(&game.0, &f);
    extract(&game.0, &dest, &db).unwrap();
    let before = std::fs::read(dest.join(INDEX)).unwrap();
    // a game build whose RenderModel layout moved: the exe (reflection) and the archive disagree
    let th = fnv1a32(T_MODEL.as_bytes());
    f.layouts.iter_mut().filter(|(t, _)| *t == th).for_each(|l| l.1 = 0x0bad_0bad);
    write_client(&game.0, &f);
    let err = extract(&game.0, &dest, &db).unwrap_err();
    assert_eq!(err.code, ErrorCode::Conflict);
    assert!(err.message.contains("RenderModel"), "{}", err.message);
    assert_eq!(std::fs::read(dest.join(INDEX)).unwrap(), before, "the old art stays");
    // a type the exe does not describe at all: unsupported, with its name
    let mut v: Vec<TypeRec> = types().by_name.into_values().filter(|r| r.name != T_ITEM).collect();
    v.sort_by(|a, b| a.name.cmp(&b.name));
    let thin = TypeDb::from_records(v);
    f.layouts.iter_mut().filter(|(t, _)| *t == th).for_each(|l| l.1 = 0x0a4d_b420);
    write_client(&game.0, &f);
    let err = extract(&game.0, &dest, &thin).unwrap_err();
    assert_eq!(err.code, ErrorCode::Conflict, "{}", err.message);
}

#[test]
fn a_changed_clip_layout_drops_only_the_pose() {
    let db = types();
    let game = Tmp::new("char-clip");
    let data = Tmp::new("char-clip-data");
    let dest = data.0.join("character-assets");
    let mut f = fixture(&db);
    let th = fnv1a32(T_CLIP.as_bytes());
    f.layouts.iter_mut().filter(|(t, _)| *t == th).for_each(|l| l.1 = 0x1234_5678);
    write_client(&game.0, &f);
    extract(&game.0, &dest, &db).unwrap();
    let ix = read_index(&dest);
    assert!(ix["poses"].as_object().unwrap().is_empty());
    assert!(ix["problems"].as_array().unwrap().iter().any(|p| p.as_str().unwrap().contains("JointAnimation layout 0x12345678")));
    assert_eq!(ix["models"].as_object().unwrap().len(), 3, "the rest still extracts");
}

#[test]
fn a_mod_loaders_patched_archive_is_read_through_the_originals() {
    let db = types();
    let game = Tmp::new("char-eml");
    let data = Tmp::new("char-eml-data");
    let dest = data.0.join("character-assets");
    let f = fixture(&db);
    write_client(&game.0, &f);
    // EML keeps the originals as .bak and writes a patched index + resources (the .dat files only grow)
    std::fs::rename(game.0.join("enshrouded.kfc"), game.0.join("enshrouded.kfc.bak")).unwrap();
    std::fs::rename(game.0.join("enshrouded.kfc_resources"), game.0.join("enshrouded.kfc_resources.bak")).unwrap();
    let mut patched = fixture(&db);
    let ct = fnv1a32(T_COLLECTION.as_bytes());
    for r in patched.res.iter_mut().filter(|r| r.type_hash == ct) {
        r.data = enc(&db, T_COLLECTION, &s(vec![("presets", a(vec![]))]));
    }
    build_kfc(&game.0, "enshrouded", "1326332|^/test|2026-12-15", &patched.res, &patched.contents, &patched.layouts);
    let installed = Kfc::open(&game.0.join("enshrouded.kfc")).unwrap();
    assert!(!installed.is_backup());
    let own = Kfc::unpatched(&game.0).unwrap().expect("the originals");
    assert!(own.is_backup());
    let own_list = own.resources_of_type(ct);
    let (ix_own, g0) = (own_list[0].0, own_list[0].1.guid);
    let ix_inst = installed.resources_of_type(ct).into_iter().find(|(_, k)| k.guid == g0).unwrap().0;
    assert_ne!(own.read(ix_own).unwrap(), installed.read(ix_inst).unwrap(), "the mod loader changed the installed one");
    extract(&game.0, &dest, &db).unwrap();
    let ix = read_index(&dest);
    assert_eq!(ix["presets"].as_array().unwrap().len(), 2, "the game's own presets, not the patched archive's");
    assert_eq!(ix["game"]["unpatched"], true);
    // a stale backup (kept before a game update replaced the archive): the installed archive is the game's own
    build_kfc(&game.0, "enshrouded", "1326999|^/test|2026-12-20", &patched.res, &patched.contents, &patched.layouts);
    assert!(Kfc::unpatched(&game.0).unwrap().is_none(), "a backup of another build is stale");
    let stale_dest = data.0.join("stale");
    extract(&game.0, &stale_dest, &db).unwrap();
    let ix = read_index(&stale_dest);
    assert_eq!((ix["game"]["unpatched"].as_bool(), ix["game"]["build"].as_str()), (Some(false), Some("1326999")));
    assert!(ix["presets"].as_array().unwrap().is_empty(), "the installed (newer) archive's collection");
    assert_eq!(status(&stale_dest, Some(&game.0)).current, Some(true), "current against the installed build");
    // half a backup is no backup
    build_kfc(&game.0, "enshrouded", "1326332|^/test|2026-12-15", &patched.res, &patched.contents, &patched.layouts);
    assert!(Kfc::unpatched(&game.0).unwrap().is_some());
    std::fs::remove_file(game.0.join("enshrouded.kfc_resources.bak")).unwrap();
    assert!(Kfc::unpatched(&game.0).unwrap().is_none());
    assert!(!Kfc::open_unpatched(&game.0.join("enshrouded.kfc")).unwrap().is_backup());
}

#[test]
fn caps_follow_the_options_and_odd_textures_stay_problems() {
    let db = types();
    let game = Tmp::new("char-caps");
    let data = Tmp::new("char-caps-data");
    let dest = data.0.join("character-assets");
    write_client(&game.0, &fixture(&db));
    let k = Kfc::open(&game.0.join("enshrouded.kfc")).unwrap();
    let o = CharacterOptions { tex_cap: 1024, fallback_cap: 4, threads: Some(1) };
    extract_from(&k, &db, game_source(&k), &dest, &o, std::time::Instant::now(), &mut crate::task::NoProgress).unwrap();
    let ix = read_index(&dest);
    let tint = ix["materials"][id8(&guid(SKIN_MAT))]["maps"]["tint0"].as_str().unwrap().to_string();
    let t = &ix["textures"][&tint];
    assert_eq!((t["size"].clone(), t["levels"].as_u64()), (serde_json::json!([1024, 4]), Some(11)));
    assert_eq!(t["fallback"]["size"], serde_json::json!([4, 1]));
    // capped to 256 the 2048x8 chain starts at 256x1, which WebGL cannot upload: no KTX2, the fallback at the cap
    let capped = data.0.join("capped");
    let o256 = CharacterOptions { tex_cap: 256, ..o.clone() };
    extract_from(&k, &db, game_source(&k), &capped, &o256, std::time::Instant::now(), &mut crate::task::NoProgress).unwrap();
    let t = &read_index(&capped)["textures"][&tint];
    assert!(t.get("ktx2").is_none() && t.get("levels").is_none(), "{t}");
    assert_eq!(t["fallback"]["size"], serde_json::json!([256, 1]));
    // a texture whose blob is shorter than its first level is a problem, not a file
    let short = TexInfo { id: "x".into(), format: "BC7_srgb_block".into(), w: 64, h: 64, levels: 7, content: ch(16, 11) };
    assert!(texture_files(&k, &short, &o).is_err());
    // a texture of size 0 too
    let zero = TexInfo { w: 0, ..short };
    assert!(texture_files(&k, &zero, &o).is_err());
}

#[test]
fn refuses_the_game_folder_a_server_and_a_missing_exe_and_cancel_keeps_the_old_art() {
    let db = types();
    let game = Tmp::new("char-refuse");
    let data = Tmp::new("char-refuse-data");
    write_client(&game.0, &fixture(&db));
    let p = &mut crate::task::NoProgress;
    let e = extract_character(&game.0, &game.0.join("art"), &Default::default(), None, p).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    let e = extract_character(&game.0, &data.0.join("character-assets"), &Default::default(), None, p).unwrap_err();
    assert_eq!(e.code, ErrorCode::Unsupported, "no exe: no reflection");
    assert!(e.message.contains("exe"), "{}", e.message);
    let server = Tmp::new("char-server");
    std::fs::write(server.0.join("enshrouded_server.kfc"), b"KFC4").unwrap();
    assert_eq!(extract_character(&server.0, &data.0.join("x"), &Default::default(), None, p).unwrap_err().code, ErrorCode::Unsupported);
    // cancel mid-way: the earlier generation stays whole
    let dest = data.0.join("character-assets");
    extract(&game.0, &dest, &db).unwrap();
    let before = std::fs::read(dest.join(INDEX)).unwrap();
    let k = Kfc::open(&game.0.join("enshrouded.kfc")).unwrap();
    let e = extract_from(&k, &db, game_source(&k), &dest, &Default::default(), std::time::Instant::now(), &mut CancelAfter(3)).unwrap_err();
    assert_eq!(e.code, ErrorCode::Canceled);
    assert_eq!(std::fs::read(dest.join(INDEX)).unwrap(), before);
    assert!(std::fs::read_dir(&dest).unwrap().flatten().all(|e| !e.file_name().to_string_lossy().starts_with(".extract-")), "no staging left");
}

#[test]
fn status_follows_the_game_build_and_the_recipe() {
    let db = types();
    let game = Tmp::new("char-status");
    let data = Tmp::new("char-status-data");
    let dest = data.0.join("character-assets");
    let f = fixture(&db);
    write_client(&game.0, &f);
    assert_eq!(recipe_of("character"), RECIPE);
    assert_eq!(status(&dest, Some(&game.0)).current, None, "nothing yet");
    extract(&game.0, &dest, &db).unwrap();
    assert_eq!(status(&dest, Some(&game.0)).current, Some(true));
    build_kfc(&game.0, "enshrouded", "1326999|^/test|2026-12-20", &f.res, &f.contents, &f.layouts);
    assert_eq!(status(&dest, Some(&game.0)).current, Some(false), "a game update makes it outdated");
}

/// The real client (Waiting for the PC: REPORT.md). Prints the counts and checks the study's numbers.
#[test]
#[ignore]
fn real_client_character() {
    let game = PathBuf::from(std::env::var("KILN_GAMEART_GAME").expect("KILN_GAMEART_GAME=<client folder>"));
    let out = PathBuf::from(std::env::var("KILN_GAMEART_OUT").expect("KILN_GAMEART_OUT=<scratch dir>")).join("character-assets");
    let info = extract_character(&game, &out, &Default::default(), None, &mut crate::task::NoProgress).unwrap();
    println!("{}", serde_json::to_string_pretty(&info).unwrap());
    let ix = read_index(&out);
    let n = |k: &str| ix[k].as_object().map_or(0, |m| m.len());
    println!("presets {} models {} materials {} textures {} skeletons {} poses {}", ix["presets"].as_array().unwrap().len(), n("models"), n("materials"), n("textures"), n("skeletons"), n("poses"));
    let c = |k: &str| info.counts.get(k).copied().unwrap_or(0);
    println!("ktx2 {} MB, webp {} MB, geo {} MB, total {} MB", c("ktx2Bytes") / 1_000_000, c("webpBytes") / 1_000_000, c("geoBytes") / 1_000_000, info.bytes / 1_000_000);
    for p in ix["problems"].as_array().unwrap() {
        println!("problem: {}", p.as_str().unwrap_or(""));
    }
    assert_eq!(ix["presets"].as_array().unwrap().iter().filter(|p| p["number"].as_u64() != Some(0)).count(), 25);
    assert!(n("models") >= 140, "the study counted 140 VC_ models");
    assert_eq!((n("skeletons"), n("poses")), (1, 2), "the player skeleton and both still poses");
    let mats = ix["materials"].as_object().unwrap();
    assert!(mats.values().all(|m| m["texCoordScaling"][0].is_number() && m["constantReflectance"].is_number()), "every material's drawn layer is lifted");
    assert!(mats.values().any(|m| m["flags"].as_array().is_some_and(|f| f.iter().any(|x| x == "SampleAo"))), "the flag bits are named");
    assert!(info.bytes < 400_000_000, "the VC_ set and the creator's starter clothes: about 300 MB");
}

use std::path::PathBuf;

#[test]
fn pbr_flags_by_the_exe_names_or_the_bit_table() {
    use super::{layer0, pbr_flags};
    // the client's skin block: flags 40 = bits 3 and 5
    assert_eq!(pbr_flags(&Value::UInt(40)), ["SampleAo", "EnableContactShadows"]);
    assert_eq!(pbr_flags(&Value::UInt(1 << 20)), ["#20"], "a bit past the table is named as the decoder names one");
    assert_eq!(pbr_flags(&Value::Flags(vec!["Named".into()], 1)), ["Named"], "an exe that names the bits wins");
    assert!(pbr_flags(&Value::Null).is_empty());
    assert_eq!(layer0(&Value::Array(vec![Value::Float(0.5), Value::Float(0.0)])).f64(), Some(0.5));
    assert_eq!(layer0(&Value::Float(0.25)).f64(), Some(0.25));
}

#[test]
fn only_chains_webgl_uploads_get_a_ktx2() {
    let chain = |s: &[(u32, u32)]| s.iter().map(|&(w, h)| (w, h, &[][..])).collect::<Vec<(u32, u32, &[u8])>>();
    let ok = |s: &[(u32, u32)]| super::webgl_block_chain(&chain(s));
    assert!(ok(&[(1024, 1024), (512, 512), (256, 256), (4, 4), (2, 2), (1, 1)]));
    assert!(ok(&[(256, 1024), (128, 512), (2, 8), (1, 4)]), "a side of 1 or 2 is fine below level 0");
    assert!(!ok(&[(542, 542), (271, 271), (135, 135)]), "the client's 1084 hairstyle params, capped to 542");
    assert!(!ok(&[(1024, 1024), (512, 512), (6, 6)]));
    assert!(!ok(&[(2, 2), (1, 1)]), "level 0 is a multiple of 4");
}
