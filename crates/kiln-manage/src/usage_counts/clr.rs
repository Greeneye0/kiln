//! What a .NET assembly's metadata says it refers to (ECMA-335 II.22, II.24): assemblies, and the types and fields of
//! Kiln's assemblies ([`KEPT`]). Only those tables are read: no code is loaded or run, and no string literal is looked at.
//!
//! A DLL is untrusted input: every count and offset is checked against the file, the rows kept are bounded, and a file
//! that does not hold together gives nothing.

/// Rows of one table this reads or keeps, at most; a file with more is taken for broken.
const MAX_TYPE_REFS: u32 = 65_536;
const MAX_MEMBER_REFS: u32 = 262_144;
const MAX_ASSEMBLY_REFS: u32 = 4_096;
/// A name longer than this is left out.
const MAX_NAME: usize = 512;
/// A type nested deeper is left out (Kiln's go one deep).
const MAX_NESTING: usize = 4;
/// All the names kept of one file; a file with more is taken for broken.
const MAX_TEXT: usize = 1 << 20;
/// Only the types and fields of assemblies whose name starts so are kept.
const KEPT: &str = "Kiln.";

const TYPE_REF: usize = 0x01;
const MEMBER_REF: usize = 0x0A;
const ASSEMBLY: usize = 0x20;
const ASSEMBLY_REF: usize = 0x23;

#[derive(Debug, Default, PartialEq, Eq)]
pub(crate) struct References {
    /// This assembly's own name (empty for a module without one).
    pub name: String,
    pub assemblies: Vec<String>,
    /// Types of [`KEPT`] assemblies.
    pub types: Vec<TypeRef>,
    /// Fields of those types that are read or written: (index into `types`, name).
    pub fields: Vec<(usize, String)>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct TypeRef {
    pub assembly: String,
    pub namespace: String,
    /// The top-level type's name, then the nested ones ("GameFunctions", "Items").
    pub names: Vec<String>,
}

#[derive(Clone, Copy)]
enum Col {
    U2,
    U4,
    Str,
    Guid,
    Blob,
    /// An index into one table.
    Row(u8),
    /// A coded index: the tables by tag (0xff: a tag no table has).
    Coded(&'static [u8]),
}

use Col::{Blob, Coded, Guid, Row, Str, U2, U4};

const TYPE_DEF_OR_REF: Col = Coded(&[0x02, 0x01, 0x1B]);
const HAS_CONSTANT: Col = Coded(&[0x04, 0x08, 0x17]);
const HAS_CUSTOM_ATTRIBUTE: Col = Coded(&[
    0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B,
]);
const HAS_FIELD_MARSHAL: Col = Coded(&[0x04, 0x08]);
const HAS_DECL_SECURITY: Col = Coded(&[0x02, 0x06, 0x20]);
const MEMBER_REF_PARENT: Col = Coded(&[0x02, 0x01, 0x1A, 0x06, 0x1B]);
const HAS_SEMANTICS: Col = Coded(&[0x14, 0x17]);
const METHOD_DEF_OR_REF: Col = Coded(&[0x06, 0x0A]);
const MEMBER_FORWARDED: Col = Coded(&[0x04, 0x06]);
const CUSTOM_ATTRIBUTE_TYPE: Col = Coded(&[0xff, 0xff, 0x06, 0x0A, 0xff]);
const RESOLUTION_SCOPE: Col = Coded(&[0x00, 0x1A, 0x23, 0x01]);

/// The columns of the tables up to AssemblyRef (II.22), by table number: what finding a row needs.
const TABLES: [&[Col]; ASSEMBLY_REF + 1] = [
    &[U2, Str, Guid, Guid, Guid],                           // 00 Module
    &[RESOLUTION_SCOPE, Str, Str],                          // 01 TypeRef
    &[U4, Str, Str, TYPE_DEF_OR_REF, Row(0x04), Row(0x06)], // 02 TypeDef
    &[Row(0x04)],                                           // 03 FieldPtr
    &[U2, Str, Blob],                                       // 04 Field
    &[Row(0x06)],                                           // 05 MethodPtr
    &[U4, U2, U2, Str, Blob, Row(0x08)],                    // 06 MethodDef
    &[Row(0x08)],                                           // 07 ParamPtr
    &[U2, U2, Str],                                         // 08 Param
    &[Row(0x02), TYPE_DEF_OR_REF],                          // 09 InterfaceImpl
    &[MEMBER_REF_PARENT, Str, Blob],                        // 0A MemberRef
    &[U2, HAS_CONSTANT, Blob],                              // 0B Constant
    &[HAS_CUSTOM_ATTRIBUTE, CUSTOM_ATTRIBUTE_TYPE, Blob],  // 0C CustomAttribute
    &[HAS_FIELD_MARSHAL, Blob],                             // 0D FieldMarshal
    &[U2, HAS_DECL_SECURITY, Blob],                         // 0E DeclSecurity
    &[U2, U4, Row(0x02)],                                   // 0F ClassLayout
    &[U4, Row(0x04)],                                       // 10 FieldLayout
    &[Blob],                                                // 11 StandAloneSig
    &[Row(0x02), Row(0x14)],                                // 12 EventMap
    &[Row(0x14)],                                           // 13 EventPtr
    &[U2, Str, TYPE_DEF_OR_REF],                            // 14 Event
    &[Row(0x02), Row(0x17)],                                // 15 PropertyMap
    &[Row(0x17)],                                           // 16 PropertyPtr
    &[U2, Str, Blob],                                       // 17 Property
    &[U2, Row(0x06), HAS_SEMANTICS],                        // 18 MethodSemantics
    &[Row(0x02), METHOD_DEF_OR_REF, METHOD_DEF_OR_REF],     // 19 MethodImpl
    &[Str],                                                 // 1A ModuleRef
    &[Blob],                                                // 1B TypeSpec
    &[U2, MEMBER_FORWARDED, Str, Row(0x1A)],                // 1C ImplMap
    &[U4, Row(0x04)],                                       // 1D FieldRVA
    &[U4, U4],                                              // 1E EncLog
    &[U4],                                                  // 1F EncMap
    &[U4, U2, U2, U2, U2, U4, Blob, Str, Str],              // 20 Assembly
    &[U4],                                                  // 21 AssemblyProcessor
    &[U4, U4, U4],                                          // 22 AssemblyOS
    &[U2, U2, U2, U2, U4, Blob, Str, Str, Blob],            // 23 AssemblyRef
];

fn le(b: &[u8], at: usize, width: usize) -> Option<u64> {
    let bytes = b.get(at..at.checked_add(width)?)?;
    Some(bytes.iter().rev().fold(0, |n, &x| n << 8 | x as u64))
}

/// Where the rows of each table start and how wide their columns are.
struct Tables<'a> {
    stream: &'a [u8],
    strings: &'a [u8],
    rows: [u32; 64],
    heap_sizes: u8,
    start: [usize; ASSEMBLY_REF + 1],
}

impl<'a> Tables<'a> {
    fn new(stream: &'a [u8], strings: &'a [u8]) -> Option<Tables<'a>> {
        let heap_sizes = *stream.get(6)?;
        let valid = le(stream, 8, 8)?;
        let mut t = Tables { stream, strings, rows: [0; 64], heap_sizes, start: [0; ASSEMBLY_REF + 1] };
        let mut at = 24;
        for (i, rows) in t.rows.iter_mut().enumerate() {
            if valid >> i & 1 == 1 {
                *rows = u32::try_from(le(stream, at, 4)?).ok().filter(|&n| n <= 0x00ff_ffff)?;
                at += 4;
            }
        }
        // "#-" streams may carry four bytes of extra data behind the row counts
        if heap_sizes & 0x40 != 0 {
            at += 4;
        }
        if t.rows[TYPE_REF] > MAX_TYPE_REFS || t.rows[MEMBER_REF] > MAX_MEMBER_REFS || t.rows[ASSEMBLY_REF] > MAX_ASSEMBLY_REFS {
            return None;
        }
        for (i, columns) in TABLES.iter().enumerate() {
            t.start[i] = at;
            let size: usize = columns.iter().map(|&c| t.width(c)).sum();
            at = at.checked_add(size.checked_mul(t.rows[i] as usize)?)?;
            if at > stream.len() {
                return None;
            }
        }
        Some(t)
    }

    fn width(&self, col: Col) -> usize {
        let wide = |heap: u8| if self.heap_sizes & heap != 0 { 4 } else { 2 };
        match col {
            U2 => 2,
            U4 => 4,
            Str => wide(1),
            Guid => wide(2),
            Blob => wide(4),
            Row(t) => if self.rows[t as usize] < 0x1_0000 { 2 } else { 4 },
            Coded(tables) => {
                let bits = tag_bits(tables);
                let most = tables.iter().filter(|&&t| t != 0xff).map(|&t| self.rows[t as usize]).max().unwrap_or(0);
                if most < 1u32 << (16 - bits) { 2 } else { 4 }
            }
        }
    }

    /// Column `column` of row `row` (from 1) of `table`.
    fn get(&self, table: usize, row: u32, column: usize) -> Option<u32> {
        if row == 0 || row > self.rows[table] {
            return None;
        }
        let columns = TABLES[table];
        let size: usize = columns.iter().map(|&c| self.width(c)).sum();
        let before: usize = columns[..column].iter().map(|&c| self.width(c)).sum();
        let at = self.start[table] + (row as usize - 1) * size + before;
        le(self.stream, at, self.width(columns[column])).and_then(|n| u32::try_from(n).ok())
    }

    /// A coded index's (tag, row).
    fn coded(&self, table: usize, row: u32, column: usize) -> Option<(usize, u32)> {
        let Coded(tables) = TABLES[table][column] else { return None };
        let value = self.get(table, row, column)?;
        let bits = tag_bits(tables);
        Some(((value & ((1 << bits) - 1)) as usize, value >> bits))
    }

    fn string(&self, table: usize, row: u32, column: usize) -> Option<&'a str> {
        let s = self.strings.get(self.get(table, row, column)? as usize..)?;
        let end = s.iter().take(MAX_NAME + 1).position(|&c| c == 0)?;
        std::str::from_utf8(&s[..end]).ok()
    }
}

/// The bits a coded index's tag takes.
fn tag_bits(tables: &[u8]) -> u32 {
    usize::BITS - (tables.len() - 1).leading_zeros()
}

/// The metadata's streams this reads: (tables, #Strings, #Blob).
fn streams(md: &[u8]) -> Option<(&[u8], &[u8], &[u8])> {
    if le(md, 0, 4)? != 0x424A_5342 {
        return None;
    }
    let version = le(md, 12, 4)? as usize;
    if version > 256 {
        return None;
    }
    let mut at = 16 + version.next_multiple_of(4);
    let count = le(md, at + 2, 2)?;
    at += 4;
    let (mut tables, mut strings, mut blob) = (None, None, &md[..0]);
    for _ in 0..count.min(16) {
        let offset = le(md, at, 4)? as usize;
        let size = le(md, at + 4, 4)? as usize;
        let name = md.get(at + 8..)?;
        let len = name.iter().take(33).position(|&c| c == 0)?;
        let data = md.get(offset..offset.checked_add(size)?)?;
        match &name[..len] {
            b"#~" | b"#-" => tables = Some(data),
            b"#Strings" => strings = Some(data),
            b"#Blob" => blob = data,
            _ => {}
        }
        at += 8 + (len + 1).next_multiple_of(4);
    }
    Some((tables?, strings?, blob))
}

/// Whether the signature at `at` in #Blob is a field's (II.23.2.4).
fn is_field_signature(blob: &[u8], at: u32) -> Option<bool> {
    let at = at as usize;
    // the length before a blob is 1, 2 or 4 bytes (II.24.2.4)
    let skip = match *blob.get(at)? {
        n if n & 0x80 == 0 => 1,
        n if n & 0xC0 == 0x80 => 2,
        _ => 4,
    };
    Some(*blob.get(at + skip)? == 0x06)
}

/// What the assembly in `dll` refers to, or None when it is no .NET assembly this can read.
pub(crate) fn references(dll: &[u8]) -> Option<References> {
    let (stream, strings, blob) = streams(crate::pe::clr_metadata(dll)?)?;
    let t = Tables::new(stream, strings)?;
    let mut out = References::default();
    if t.rows[ASSEMBLY] > 0 {
        out.name = t.string(ASSEMBLY, 1, 7).unwrap_or_default().to_string();
    }
    let assembly_refs: Vec<&str> = (1..=t.rows[ASSEMBLY_REF]).map(|r| t.string(ASSEMBLY_REF, r, 6).unwrap_or_default()).collect();
    out.assemblies = assembly_refs.iter().filter(|n| !n.is_empty()).map(|n| n.to_string()).collect();
    let mut text: usize = out.assemblies.iter().map(String::len).sum();
    // row of TypeRef -> index in out.types
    let mut kept = vec![None; t.rows[TYPE_REF] as usize + 1];
    for row in 1..=t.rows[TYPE_REF] {
        if let Some(ty) = type_ref(&t, &assembly_refs, row) {
            text += ty.assembly.len() + ty.namespace.len() + ty.names.iter().map(String::len).sum::<usize>();
            if text > MAX_TEXT {
                return None;
            }
            kept[row as usize] = Some(out.types.len());
            out.types.push(ty);
        }
    }
    for row in 1..=t.rows[MEMBER_REF] {
        // tag 1: the parent is a TypeRef
        let Some((1, parent)) = t.coded(MEMBER_REF, row, 0) else { continue };
        let Some(&Some(ty)) = kept.get(parent as usize) else { continue };
        if t.get(MEMBER_REF, row, 2).and_then(|at| is_field_signature(blob, at)) == Some(true)
            && let Some(name) = t.string(MEMBER_REF, row, 1)
        {
            text += name.len();
            if text > MAX_TEXT {
                return None;
            }
            out.fields.push((ty, name.to_string()));
        }
    }
    Some(out)
}

/// TypeRef `row` with the assembly it comes from, through its outer types. None for a type of this assembly, of another
/// module or of an assembly that is not [`KEPT`], and for a chain that does not end.
fn type_ref(t: &Tables, assemblies: &[&str], row: u32) -> Option<TypeRef> {
    let mut names = Vec::new();
    let mut at = row;
    for _ in 0..MAX_NESTING {
        names.push(t.string(TYPE_REF, at, 1)?);
        match t.coded(TYPE_REF, at, 0)? {
            // an AssemblyRef
            (2, assembly) => {
                let assembly = assemblies.get((assembly as usize).checked_sub(1)?).filter(|a| a.starts_with(KEPT))?.to_string();
                let names = names.iter().rev().map(|n: &&str| n.to_string()).collect();
                return Some(TypeRef { assembly, namespace: t.string(TYPE_REF, at, 2)?.to_string(), names });
            }
            // nested in another TypeRef
            (3, outer) => at = outer,
            _ => return None,
        }
    }
    None
}

/// A .NET assembly of just the tables this reads (and two it steps over), for tests. It is called `name`, refers to
/// the assembly of every entry of `types` (`(assembly, "Namespace.Outer/Inner")`; an empty type: the assembly alone),
/// and uses `members`: `(type as in types, name, is a field)`. Never meant to be loaded.
#[doc(hidden)]
pub fn build_test_assembly(name: &str, types: &[(&str, &str)], members: &[(&str, &str, bool)]) -> Vec<u8> {
    fn intern(heap: &mut Vec<u8>, s: &str) -> u16 {
        if s.is_empty() {
            return 0;
        }
        let at = heap.len() as u16;
        heap.extend_from_slice(s.as_bytes());
        heap.push(0);
        at
    }
    fn put(out: &mut Vec<u8>, values: &[u16]) {
        for v in values {
            out.extend_from_slice(&v.to_le_bytes());
        }
    }
    let mut strings = vec![0u8];
    // blob 0: empty; 1: a field's signature (int32); 4: a method's (void ())
    let blob: Vec<u8> = vec![0, 2, 0x06, 0x08, 3, 0x00, 0x00, 0x01];
    let mut assemblies: Vec<&str> = Vec::new();
    // TypeRef rows: (scope, name, namespace), and "assembly|path" -> row
    let mut rows: Vec<(u16, u16, u16)> = Vec::new();
    let mut by_path: Vec<(String, u16)> = Vec::new();
    for &(assembly, ty) in types {
        let a = match assemblies.iter().position(|x| *x == assembly) {
            Some(i) => i,
            None => {
                assemblies.push(assembly);
                assemblies.len() - 1
            }
        } as u16 + 1;
        if ty.is_empty() {
            continue;
        }
        let mut path = format!("{assembly}|");
        let mut scope = a << 2 | 2;
        for (depth, part) in ty.split('/').enumerate() {
            let (ns, simple) = if depth == 0 { part.rsplit_once('.').unwrap_or(("", part)) } else { ("", part) };
            path.push_str(part);
            path.push('/');
            let row = match by_path.iter().find(|(p, _)| *p == path) {
                Some(&(_, row)) => row,
                None => {
                    rows.push((scope, intern(&mut strings, simple), intern(&mut strings, ns)));
                    by_path.push((path.clone(), rows.len() as u16));
                    rows.len() as u16
                }
            };
            scope = row << 2 | 3;
        }
    }
    let mut member_rows = Vec::new();
    for &(ty, member, field) in members {
        let want = format!("{}/", ty);
        let row = by_path.iter().find(|(p, _)| p.split_once('|').is_some_and(|(_, path)| path == want)).expect("a member of a listed type").1;
        member_rows.push((row << 3 | 1, intern(&mut strings, member), if field { 1 } else { 4 }));
    }
    let module = intern(&mut strings, "test.dll");
    let pseudo = intern(&mut strings, "<Module>");
    let own = intern(&mut strings, name);
    let refs: Vec<u16> = assemblies.iter().map(|a| intern(&mut strings, a)).collect();

    // the #~ stream: header, row counts, then Module, TypeRef, TypeDef, MemberRef, CustomAttribute, Assembly, AssemblyRef
    let counts: [(usize, usize); 7] =
        [(0x00, 1), (TYPE_REF, rows.len()), (0x02, 1), (MEMBER_REF, member_rows.len()), (0x0C, 1), (ASSEMBLY, 1), (ASSEMBLY_REF, refs.len())];
    let valid = counts.iter().filter(|(_, n)| *n > 0).fold(0u64, |v, (t, _)| v | 1 << t);
    let mut tables = vec![0, 0, 0, 0, 2, 0, 0, 1];
    tables.extend_from_slice(&valid.to_le_bytes());
    tables.extend_from_slice(&0u64.to_le_bytes());
    for (_, n) in counts.iter().filter(|(_, n)| *n > 0) {
        tables.extend_from_slice(&(*n as u32).to_le_bytes());
    }
    put(&mut tables, &[0, module, 1, 0, 0]);
    for &(scope, name, ns) in &rows {
        put(&mut tables, &[scope, name, ns]);
    }
    put(&mut tables, &[0, 0, pseudo, 0, 0, 1, 1]);
    for &(class, name, signature) in &member_rows {
        put(&mut tables, &[class, name, signature]);
    }
    put(&mut tables, &[0, 0, 0]);
    put(&mut tables, &[0x8004, 0, 1, 0, 0, 0, 0, 0, 0, own, 0]);
    for &r in &refs {
        put(&mut tables, &[1, 0, 0, 0, 0, 0, 0, r, 0, 0]);
    }

    let mut md = 0x424A_5342u32.to_le_bytes().to_vec();
    md.extend_from_slice(&[1, 0, 1, 0, 0, 0, 0, 0]);
    md.extend_from_slice(&12u32.to_le_bytes());
    md.extend_from_slice(b"v4.0.30319\0\0");
    let streams: [(&[u8], &[u8]); 3] = [(b"#~\0\0", &tables), (b"#Strings\0\0\0\0", &strings), (b"#Blob\0\0\0", &blob)];
    put(&mut md, &[0, streams.len() as u16]);
    let mut at = md.len() + streams.iter().map(|(n, _)| 8 + n.len()).sum::<usize>();
    for (name, data) in streams {
        md.extend_from_slice(&(at as u32).to_le_bytes());
        md.extend_from_slice(&(data.len() as u32).to_le_bytes());
        md.extend_from_slice(name);
        at += data.len();
    }
    for (_, data) in streams {
        md.extend_from_slice(data);
    }

    // a PE32+ image with one section: the CLR header, then the metadata
    let va = 0x1000u32;
    let mut section = vec![0u8; 72];
    section[0..4].copy_from_slice(&72u32.to_le_bytes());
    section[8..12].copy_from_slice(&(va + 72).to_le_bytes());
    section[12..16].copy_from_slice(&(md.len() as u32).to_le_bytes());
    section.extend_from_slice(&md);
    let size = section.len() as u32;
    let raw = size.div_ceil(0x200) * 0x200;
    section.resize(raw as usize, 0);
    let mut b = crate::pe::build_test_dll(&[], b"");
    b.truncate(0x200);
    let opt = 0x84 + 20;
    let sec = opt + 240;
    b[sec..sec + 8].copy_from_slice(b".text\0\0\0");
    for (at, v) in [(8, size), (12, va), (16, raw), (20, 0x200)] {
        b[sec + at..sec + at + 4].copy_from_slice(&v.to_le_bytes());
    }
    let dirs = opt + 112;
    b[dirs..dirs + 8].fill(0);
    b[dirs + 14 * 8..dirs + 14 * 8 + 4].copy_from_slice(&va.to_le_bytes());
    b[dirs + 14 * 8 + 4..dirs + 14 * 8 + 8].copy_from_slice(&72u32.to_le_bytes());
    b.extend_from_slice(&section);
    b
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Vec<u8> {
        build_test_assembly(
            "SampleMod",
            &[
                ("Kiln.Api", "Kiln.PlayerJoinedEvent"),
                ("Kiln.Hooks", "Kiln.GameFunctions/Items"),
                ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind"),
                ("System.Runtime", ""),
            ],
            &[("Kiln.GameFunctions/Items", "AttrFind", true), ("Kiln.PlayerJoinedEvent", "get_Player", false)],
        )
    }

    #[test]
    fn the_assemblies_types_and_used_fields_of_an_assembly() {
        let r = references(&sample()).expect("a readable assembly");
        assert_eq!(r.name, "SampleMod");
        assert_eq!(r.assemblies, ["Kiln.Api", "Kiln.Hooks", "Kiln.Sigs", "System.Runtime"]);
        let full: Vec<String> = r.types.iter().map(|t| format!("{}!{} {}", t.assembly, t.namespace, t.names.join("/"))).collect();
        assert_eq!(full, [
            "Kiln.Api!Kiln PlayerJoinedEvent",
            "Kiln.Hooks!Kiln GameFunctions",
            "Kiln.Hooks!Kiln GameFunctions/Items",
            "Kiln.Sigs!Kiln.Sigs.Items AttrFind",
        ]);
        // the method is no field
        assert_eq!(r.fields, [(2, "AttrFind".to_string())]);
    }

    #[test]
    fn only_kilns_types_are_kept_and_names_beyond_the_bound_give_nothing() {
        let r = references(&build_test_assembly("M", &[("System.Runtime", "System.Object"), ("Kiln.Api", "Kiln.A/B")], &[("System.Object", "f", true)])).unwrap();
        assert_eq!(r.types.iter().map(|t| t.names.join("/")).collect::<Vec<_>>(), ["A", "A/B"]);
        assert_eq!(r.fields, []);
        assert_eq!(r.assemblies, ["System.Runtime", "Kiln.Api"]);
        // one long name in many rows: small in the file, large when each row keeps its own copy
        let long = format!("Kiln.{}", "n".repeat(MAX_NAME - 1));
        let members = vec![(long.as_str(), "f", true); 40];
        assert!(references(&build_test_assembly("M", &[("Kiln.Api", &long)], &members)).is_some());
        let fields = vec![(long.as_str(), &long[5..], true); 40];
        assert!(references(&build_test_assembly("M", &[("Kiln.Api", &long)], &fields)).is_some());
        let inner: Vec<String> = (0..2100).map(|i| format!("{long}/{i}")).collect();
        let types: Vec<(&str, &str)> = inner.iter().map(|t| ("Kiln.Api", t.as_str())).collect();
        assert_eq!(references(&build_test_assembly("M", &types, &[])), None);
    }

    #[test]
    fn a_native_or_broken_file_gives_nothing_and_never_panics() {
        assert_eq!(references(b""), None);
        assert_eq!(references(b"MZ"), None);
        assert_eq!(references(&crate::pe::build_test_dll(&["x"], b"BSJB")), None);
        let good = sample();
        for end in 0..good.len() {
            let _ = references(&good[..end]);
        }
        // every byte turned over, one at a time
        for i in 0..good.len() {
            let mut bad = good.clone();
            bad[i] ^= 0xff;
            let _ = references(&bad);
        }
        // counts that say more rows than the file holds
        let md = good.windows(4).position(|w| w == b"BSJB").expect("metadata");
        let stream = good[md..].windows(8).position(|w| w == [0, 0, 0, 0, 2, 0, 0, 1]).expect("#~ header") + md;
        for n in [0xffff_ffffu32, 0x00ff_ffff, 100_000] {
            for count in 0..7 {
                let mut bad = good.clone();
                bad[stream + 24 + 4 * count..stream + 28 + 4 * count].copy_from_slice(&n.to_le_bytes());
                assert_eq!(references(&bad), None, "row count {count} = {n}");
            }
        }
    }

    #[test]
    fn a_coded_index_takes_as_many_tag_bits_as_its_tables_need() {
        for (col, bits) in [(TYPE_DEF_OR_REF, 2), (HAS_CUSTOM_ATTRIBUTE, 5), (MEMBER_REF_PARENT, 3), (CUSTOM_ATTRIBUTE_TYPE, 3), (RESOLUTION_SCOPE, 2), (HAS_SEMANTICS, 1)] {
            let Coded(tables) = col else { panic!("a coded index") };
            assert_eq!(tag_bits(tables), bits);
        }
    }
}
