//! EMF's own content building, `[content] mode` in `<game>/emf/emf_core.ini` (fix-emf-beside, 0.2.0-dev.32.24).
//! EMF's loader reads it with GetPrivateProfileStringW (EMF 0.6.22 src/loader/dllmain.cpp facts_io) and builds the EML
//! mods' content itself unless it says `off` (src/loader/content_owner.h content_mode: case ignored, spaces around the
//! value and a `;` comment after it left out). Kiln builds that content, so when the game has EMF's folder, Install and
//! Repair switch EMF's off (install.rs), the receipt records what was there before (`InstallReceipt::emf_content`), and
//! Uninstall puts that back while the value is still the `off` Kiln wrote. Only that one value changes: every other byte
//! (other lines, comments, line endings, a UTF-8 or UTF-16 byte order mark) stays as it was.
//!
//! The file is read as Windows' profile functions read it: the first `[content]` section only (case ignored), its first
//! `mode` key (case and profile whitespace around section/key names ignored). A bare key has no value and shadows
//! later keys, so Kiln inserts ahead of it. A UTF-16 file (with its byte order mark) is edited in UTF-16;
//! any other file byte by byte, which keeps ANSI and UTF-8 text alike (the edit is ASCII).

use serde::{Deserialize, Serialize};
use std::ops::Range;

/// EMF's settings file, relative to the game folder.
pub const INI: &str = "emf/emf_core.ini";
/// EMF's folder, relative to the game folder: nothing is done without it.
pub const DIR: &str = "emf";
/// What Install writes when the file is not there: that one section and key.
pub const CREATED: &[u8] = b"[content]\r\nmode=off\r\n";
/// A larger file is no settings file of EMF's: it is neither read nor changed.
pub const MAX_BYTES: u64 = 1024 * 1024;
const OFF: &str = "off";

/// What `[content] mode` was before Kiln first switched it off (the receipt's `emfContent`, `was`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "was", rename_all = "kebab-case")]
pub enum Prior {
    /// There was no emf/emf_core.ini: Kiln created it with only that section and key.
    FileAbsent,
    /// The file had no `mode` in `[content]` (or no `[content]`): Kiln added the line.
    KeyAbsent,
    /// `mode` had this value, as written (without spaces around it or a comment after it).
    Value {
        value: String,
        /// Lossless original bytes when an ANSI value is not UTF-8. `value` is then for display only.
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bytes: Option<Vec<u8>>,
    },
}

/// What Uninstall does with the file.
#[derive(Debug, PartialEq, Eq)]
pub enum PutBack {
    /// It is as it was before Kiln already.
    Nothing,
    /// Write these bytes.
    Write(Vec<u8>),
    /// Remove the file: Kiln created it and it is still only what Kiln wrote.
    Remove,
    /// The player changed the value since (or removed it): left as it is, and why (for the log).
    Keep(String),
}

/// Install and Repair: `[content] mode=off`. `before`: the file (None: there is none). Returns the new file (None: it
/// says off already, nothing to write) and what it said before.
pub fn switch_off(before: Option<&[u8]>) -> (Option<Vec<u8>>, Prior) {
    let Some(bytes) = before else { return (Some(CREATED.to_vec()), Prior::FileAbsent) };
    let mut t = Text::decode(bytes);
    let found = find(&t.units);
    if let Some((_, value)) = found.key {
        let was = t.string(value.clone());
        let raw: Vec<u8> = t.units[value.clone()].iter().map(|&u| u as u8).collect();
        let bytes = (t.wide.is_none() && std::str::from_utf8(&raw).is_err()).then_some(raw);
        let prior = Prior::Value { value: was.clone(), bytes };
        if was.eq_ignore_ascii_case(OFF) {
            return (None, prior);
        }
        let off = t.units_of(OFF);
        t.units.splice(value, off);
        return (Some(t.encode()), prior);
    }
    let eol = t.eol();
    let line = [t.units_of("mode=off"), eol.clone()].concat();
    match found.section_end {
        // right after the [content] line (one that ends the file gets its line ending first)
        Some(end) => {
            let insert = if t.units[..end].last().is_some_and(|&c| c == NL || c == CR) { line } else { [eol, line].concat() };
            t.units.splice(end..end, insert);
        }
        // no [content]: the section goes at the end
        None => {
            if t.units.last().is_some_and(|&c| c != NL && c != CR) {
                t.units.extend_from_slice(&eol);
            }
            let section = [t.units_of("[content]"), eol].concat();
            t.units.extend(section);
            t.units.extend(line);
        }
    }
    (Some(t.encode()), Prior::KeyAbsent)
}

/// Uninstall: what was there before Kiln (`prior`), while the value is still the `off` Kiln wrote. `now`: the file
/// (None: there is none).
pub fn put_back(now: Option<&[u8]>, prior: &Prior) -> PutBack {
    let Some(bytes) = now else {
        return match prior {
            Prior::FileAbsent => PutBack::Nothing,
            _ => PutBack::Keep(format!("{INI} is gone since Kiln switched EMF's own content building off; nothing to put back")),
        };
    };
    if *prior == Prior::FileAbsent && bytes == CREATED {
        return PutBack::Remove;
    }
    let mut t = Text::decode(bytes);
    let found = find(&t.units);
    let now = found.key.as_ref().map(|(_, value)| t.string(value.clone()));
    if let (Prior::Value { value, bytes: original }, Some(now)) = (prior, &now)
        && original.as_ref().map_or_else(|| now == value, |original| {
            t.wide.is_none() && found.key.as_ref().is_some_and(|(_, r)|
                t.units[r.clone()].iter().copied().eq(original.iter().map(|&b| u16::from(b))))
        })
    {
        return PutBack::Nothing;
    }
    let Some((line, value)) = found.key.filter(|_| now.as_deref() == Some(OFF)) else {
        let now = now.map_or_else(|| "no mode in [content]".to_string(), |v| format!("mode={v}"));
        return PutBack::Keep(format!("Left {INI} as it is ({now}): it was changed after Kiln switched EMF's own \
            content building off (before Kiln: {})", describe(prior)));
    };
    match prior {
        Prior::Value { value: was, bytes: raw } => {
            let was = match raw {
                Some(bytes) if t.wide.is_none() => bytes.iter().map(|&b| u16::from(b)).collect(),
                Some(_) => return PutBack::Keep(format!("Left {INI} as it is: its encoding changed since Kiln recorded an ANSI mode value")),
                None => t.units_of(was),
            };
            t.units.splice(value, was);
        }
        Prior::KeyAbsent | Prior::FileAbsent => {
            t.units.drain(line);
        }
    }
    PutBack::Write(t.encode())
}

/// The prior state in words, for the log.
pub fn describe(prior: &Prior) -> String {
    match prior {
        Prior::FileAbsent => format!("no {INI}"),
        Prior::KeyAbsent => "no mode in [content]".into(),
        Prior::Value { value, .. } => format!("mode={value}"),
    }
}

const NL: u16 = b'\n' as u16;
const CR: u16 = b'\r' as u16;

/// The file as code units: UTF-16 ones after a UTF-16 byte order mark, else one per byte. The mark is kept aside, and an
/// odd last byte of a UTF-16 file too.
struct Text {
    bom: Vec<u8>,
    /// UTF-16: big endian or not; None: bytes
    wide: Option<bool>,
    units: Vec<u16>,
    tail: Vec<u8>,
}

impl Text {
    fn decode(bytes: &[u8]) -> Self {
        let be = if bytes.starts_with(b"\xff\xfe") { Some(false) } else if bytes.starts_with(b"\xfe\xff") { Some(true) } else { None };
        if let Some(be) = be {
            let body = bytes[2..].chunks_exact(2);
            let tail = body.remainder().to_vec();
            let units = body.map(|c| if be { u16::from_be_bytes([c[0], c[1]]) } else { u16::from_le_bytes([c[0], c[1]]) }).collect();
            return Self { bom: bytes[..2].to_vec(), wide: Some(be), units, tail };
        }
        let bom = if bytes.starts_with(b"\xef\xbb\xbf") { 3 } else { 0 };
        Self { bom: bytes[..bom].to_vec(), wide: None, units: bytes[bom..].iter().map(|&b| u16::from(b)).collect(), tail: Vec::new() }
    }

    fn encode(&self) -> Vec<u8> {
        let mut out = self.bom.clone();
        for &u in &self.units {
            match self.wide {
                None => out.push(u as u8),
                Some(false) => out.extend_from_slice(&u.to_le_bytes()),
                Some(true) => out.extend_from_slice(&u.to_be_bytes()),
            }
        }
        out.extend_from_slice(&self.tail);
        out
    }

    fn string(&self, r: Range<usize>) -> String {
        match self.wide {
            Some(_) => String::from_utf16_lossy(&self.units[r]),
            None => String::from_utf8_lossy(&self.units[r].iter().map(|&u| u as u8).collect::<Vec<u8>>()).into_owned(),
        }
    }

    fn units_of(&self, s: &str) -> Vec<u16> {
        match self.wide {
            Some(_) => s.encode_utf16().collect(),
            None => s.bytes().map(u16::from).collect(),
        }
    }

    /// The file's line ending: that of its first line, else CRLF (Windows').
    fn eol(&self) -> Vec<u16> {
        match self.units.iter().position(|&c| c == NL || c == CR) {
            Some(n) if self.units[n] == NL => vec![NL],
            Some(n) if self.units.get(n + 1) != Some(&NL) => vec![CR],
            _ => vec![CR, NL],
        }
    }
}

/// Where `[content] mode` is.
struct Found {
    /// Just after the first `[content]` line (its line ending included).
    section_end: Option<usize>,
    /// Its first `mode` line (line ending included) and the value in it.
    key: Option<(Range<usize>, Range<usize>)>,
}

// Windows' profile whitespace (including the DOS EOF character), distinct from EMF's value trimming.
fn profile_space(c: u16) -> bool {
    (0x09..=0x0d).contains(&c) || c == 0x1a || c == 0x20
}

fn trim_profile(u: &[u16], mut r: Range<usize>) -> Range<usize> {
    while r.start < r.end && profile_space(u[r.start]) { r.start += 1; }
    while r.end > r.start && profile_space(u[r.end - 1]) { r.end -= 1; }
    r
}

fn find(u: &[u16]) -> Found {
    let mut found = Found { section_end: None, key: None };
    let mut at = 0;
    while at < u.len() {
        let stop = u[at..].iter().position(|&c| c == NL || c == CR).map_or(u.len(), |n| at + n);
        let end = if u.get(stop) == Some(&CR) && u.get(stop + 1) == Some(&NL) { stop + 2 }
            else if stop < u.len() { stop + 1 } else { stop };
        let r = trim_profile(u, at..stop);
        let first = r.start;
        if first < r.end && u[first] == u16::from(b'[')
            && let Some(close) = u[first..r.end].iter().rposition(|&c| c == u16::from(b']')).map(|n| first + n)
        {
            if found.section_end.is_some() {
                break; // only the first matching section is read, even if it has no mode
            }
            if ascii_eq(&u[trim_profile(u, first + 1..close)], "content") {
                found.section_end = Some(end);
            }
        } else if found.section_end.is_some() {
            let eq = u[first..r.end].iter().position(|&c| c == u16::from(b'=')).map(|n| first + n);
            if ascii_eq(&u[trim_profile(u, first..eq.unwrap_or(r.end))], "mode") {
                // A bare mode is the first key too, but has no value. Insert ahead of it; do not edit a shadowed key.
                let Some(eq) = eq else { break };
                let value = trim_profile(u, eq + 1..r.end);
                let value_end = u[value.clone()].iter().position(|&c| c == u16::from(b';')).map_or(value.end, |n| value.start + n);
                let value = trim_profile(u, value.start..value_end);
                found.key = Some((at..end, value));
                break;
            }
        }
        at = end;
    }
    found
}

fn ascii_eq(u: &[u16], s: &str) -> bool {
    u.len() == s.len() && u.iter().zip(s.bytes()).all(|(&a, b)| a < 128 && (a as u8).eq_ignore_ascii_case(&b))
}

// ------------------------------------------------------------------- an EMF mod's own switch (owner pick A, 12-06) ----
// kiln-emf keeps each EMF mod's switch in `<configDir>/emf/<id>.ini`, `[<id>] enabled=0/1`, and keeps a mod whose ini
// says 0 off even while its profile entry is on; builds before 0.2.0-dev.32.23's fix wrote that 0 themselves. Switching
// an entry on in the launcher (off to on, or added on) sets that one value to 1, so the latest switch wins. That ini is
// read by kiln-emf's own parser (native/plugins/emf/src/settings.cpp parse_ini, make_store, parse_bool), not by Windows'
// profile functions like emf_core.ini above: lines end at '\n', ' ' '\t' '\r' are trimmed, a line starting with ';' or
// '#' is a comment, the first section of the name counts (case ignored), the key is exactly `enabled` and its last line
// wins, the value is everything after '=' (no comment taken off) and off is 0/false/no/off in any case. The edit changes
// that value only. A UTF-16 file has no key kiln-emf reads, so there is nothing to switch.

/// Turns `[<id>] enabled` on in an EMF mod's ini when kiln-emf would read it as off. None: nothing to change.
pub fn switch_on_mod(bytes: &[u8], id: &str) -> Option<Vec<u8>> {
    let mut t = Text::decode(bytes);
    if t.wide.is_some() {
        return None;
    }
    let u = &t.units;
    let trim = |mut r: Range<usize>| {
        let space = |c: u16| c == 0x20 || c == 0x09 || c == CR;
        while r.start < r.end && space(u[r.start]) { r.start += 1; }
        while r.end > r.start && space(u[r.end - 1]) { r.end -= 1; }
        r
    };
    let (mut at, mut inside, mut value) = (0, false, None);
    while at < u.len() {
        let stop = u[at..].iter().position(|&c| c == NL).map_or(u.len(), |n| at + n);
        let line = trim(at..stop);
        at = stop + 1;
        let Some(&first) = u.get(line.start).filter(|_| !line.is_empty()) else { continue };
        if first == u16::from(b';') || first == u16::from(b'#') {
            continue;
        }
        if first == u16::from(b'[') {
            if inside {
                break; // only the first section of the name is read
            }
            let close = u[line.clone()].iter().position(|&c| c == u16::from(b']')).map_or(line.end, |n| line.start + n);
            inside = ascii_eq(&u[trim(line.start + 1..close)], id);
        } else if inside && let Some(eq) = u[line.clone()].iter().position(|&c| c == u16::from(b'=')).map(|n| line.start + n)
            && u[trim(line.start..eq)].iter().copied().eq("enabled".bytes().map(u16::from))
        {
            value = Some(trim(eq + 1..line.end));
        }
    }
    let value = value?;
    let text: String = u[value.clone()].iter().map(|&c| if c < 128 { (c as u8).to_ascii_lowercase() as char } else { '\u{fffd}' }).collect();
    if !matches!(text.as_str(), "0" | "false" | "no" | "off") {
        return None;
    }
    let one = t.units_of("1");
    t.units.splice(value, one);
    Some(t.encode())
}

/// The launcher side of [`switch_on_mod`]: every EMF entry `after` has on that `before` did not have on (switched on, or
/// added on) gets `enabled=1` in `<profile>/config/emf/<id>.ini` (`id`: its mod.json's, as kiln-emf names the file),
/// where that file is there and says off. No file: nothing (kiln-emf seeds 1 for a profile entry). Switching off writes
/// nothing. Links and junctions anywhere under the data folder are refused, and the write is an exclusive temporary file
/// renamed over it. Returns one line per file written or left alone, for the launcher's log; a save never fails on it.
pub(crate) fn switched_on(dirs: &crate::paths::DataDirs, before: &crate::profile::Profile, after: &crate::profile::Profile) -> Vec<String> {
    let mut lines = Vec::new();
    for m in after.mods.emf.iter().filter(|m| m.enabled && !before.mods.emf.iter().any(|b| b.enabled && b.id == m.id)) {
        let r = crate::library::LibraryRef { kind: crate::manifest::ModKind::Emf, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        let Ok(folder) = crate::library::path_of(dirs, &r) else { continue };
        // a mod.json kiln-emf refuses: that mod never loads, and kiln-emf names no ini for it
        let Some(emf) = crate::emf_deps::read_folder(&folder, Some(&m.id), true).filter(|e| e.broken.is_none()) else { continue };
        let path = dirs.profile(&after.id).join("config").join(MOD_DIR).join(format!("{}.ini", emf.id));
        match switch_on_file(dirs, &path, &emf.id) {
            Ok(false) => {}
            Ok(true) => lines.push(format!("{}: enabled=1 (EMF mod {} switched on)", path.display(), emf.id)),
            Err(why) => lines.push(format!("{}: {why}; EMF mod {} may stay off until its enabled=0 there is changed", path.display(), emf.id)),
        }
    }
    lines
}

struct ModSection {
    /// End offset (including trailing '\n' if any) of the first `[<id>]` header line.
    section_end: Option<usize>,
    /// Value range of the last `enabled` key (case-insensitive) in that first `[<id>]` section.
    enabled: Option<Range<usize>>,
    /// Whether `kiln_imported_switch` (case-insensitive) appears in that first `[<id>]` section.
    imported_switch: bool,
}

/// Scans an EMF mod's ini as `kiln-emf` reads it (`native/plugins/emf/src/settings.cpp` `parse_ini`, `make_store`):
/// lines end at `'\n'`, `' '`/`'\t'`/`'\r'` are trimmed, `;`/`#` start comment lines, only the first `[<id>]` section
/// (ASCII case ignored) is read, and its last `enabled` key (ASCII case ignored) wins. UTF-16BE is not decoded.
fn scan_mod_section(u: &[u16], wide: Option<bool>, id: &str) -> ModSection {
    let mut out = ModSection { section_end: None, enabled: None, imported_switch: false };
    if wide == Some(true) {
        return out;
    }
    let trim = |mut r: Range<usize>| {
        let space = |c: u16| c == 0x20 || c == 0x09 || c == CR;
        while r.start < r.end && space(u[r.start]) { r.start += 1; }
        while r.end > r.start && space(u[r.end - 1]) { r.end -= 1; }
        r
    };
    let mut at = usize::from(wide == Some(false) && u.first() == Some(&0xFEFF));
    let mut inside = false;
    while at < u.len() {
        let stop = u[at..].iter().position(|&c| c == NL).map_or(u.len(), |n| at + n);
        let end = if stop < u.len() { stop + 1 } else { stop };
        let line = trim(at..stop);
        at = end;
        let Some(&first) = u.get(line.start).filter(|_| !line.is_empty()) else { continue };
        if first == u16::from(b';') || first == u16::from(b'#') {
            continue;
        }
        if first == u16::from(b'[') {
            if inside {
                break; // only the first matching section is read by kiln-emf
            }
            let close = u[line.clone()].iter().position(|&c| c == u16::from(b']')).map_or(line.end, |n| line.start + n);
            if ascii_eq(&u[trim(line.start + 1..close)], id) {
                inside = true;
                out.section_end = Some(end);
            }
        } else if inside
            && let Some(eq) = u[line.clone()].iter().position(|&c| c == u16::from(b'=')).map(|n| line.start + n)
        {
            let key = &u[trim(line.start..eq)];
            if ascii_eq(key, "enabled") {
                out.enabled = Some(trim(eq + 1..line.end));
            } else if ascii_eq(key, "kiln_imported_switch") {
                out.imported_switch = true;
            }
        }
    }
    out
}

fn parse_emf_bool(u: &[u16]) -> Option<bool> {
    if ascii_eq(u, "1") || ascii_eq(u, "true") || ascii_eq(u, "yes") || ascii_eq(u, "on") {
        Some(true)
    } else if ascii_eq(u, "0") || ascii_eq(u, "false") || ascii_eq(u, "no") || ascii_eq(u, "off") {
        Some(false)
    } else {
        None
    }
}

fn written_by_emf(bytes: &[u8]) -> bool {
    bytes.contains(&b'\r') || bytes.starts_with(b"\xff\xfe")
}

enum IniRead {
    Absent,
    Unreadable,
    Present {
        bytes: Vec<u8>,
        modified: Option<std::time::SystemTime>,
        enabled: Option<bool>,
        imported_switch: bool,
    },
}

fn read_emf_ini(server: &std::path::Path, path: &std::path::Path, id: &str) -> IniRead {
    if crate::engine_mods::refuse_symlink_path(server, path).is_err() {
        return IniRead::Unreadable;
    }
    let meta = match std::fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return IniRead::Absent,
        Err(_) => return IniRead::Unreadable,
    };
    if crate::quick::import_is_link(&meta) || !meta.is_file() || meta.len() > MAX_BYTES {
        return IniRead::Unreadable;
    }
    let Ok(bytes) = std::fs::read(path) else { return IniRead::Unreadable };
    if bytes.len() as u64 > MAX_BYTES {
        return IniRead::Unreadable;
    }
    let t = Text::decode(&bytes);
    let sec = scan_mod_section(&t.units, t.wide, id);
    let enabled = sec.enabled.and_then(|r| parse_emf_bool(&t.units[r]));
    IniRead::Present { bytes, modified: meta.modified().ok(), enabled, imported_switch: sec.imported_switch }
}

fn manifest_enabled_default(mod_dir: &std::path::Path) -> bool {
    let Ok(text) = crate::manifest::read_text(&mod_dir.join("mod.json")) else { return true };
    let Ok(v) = crate::jsonc::parse(&text) else { return true };
    v.get("enabled").and_then(|b| b.as_bool()).unwrap_or(true)
}

/// Whether an EMF mod folder on `server` is switched on as `kiln-emf` reads it (`settings.cpp`:
/// `<server>/kiln/config/emf/<id>.ini`, legacy `<server>/emf/config/<id>.ini` + one-time import,
/// falling back to `mod.json`'s `"enabled"` boolean, default `true`). Any unreadable, linked, or
/// oversized ini counts as on so a needed mod is never dropped silently.
pub(crate) fn server_mod_enabled(server: &std::path::Path, mod_dir: &std::path::Path, id: &str) -> bool {
    let default_on = manifest_enabled_default(mod_dir);
    let ini_path = server.join("kiln").join("config").join(MOD_DIR).join(format!("{id}.ini"));
    let legacy_path = server.join("emf").join("config").join(format!("{id}.ini"));
    match read_emf_ini(server, &ini_path, id) {
        IniRead::Unreadable => true,
        IniRead::Absent => match read_emf_ini(server, &legacy_path, id) {
            IniRead::Unreadable => true,
            IniRead::Absent => default_on,
            IniRead::Present { enabled, .. } => enabled.unwrap_or(default_on),
        },
        IniRead::Present { modified: ini_mtime, enabled: ini_enabled, imported_switch, .. } => {
            if !imported_switch {
                match read_emf_ini(server, &legacy_path, id) {
                    IniRead::Unreadable => return true,
                    IniRead::Present { bytes: emf_bytes, modified: emf_mtime, enabled: emf_enabled, .. } => {
                        let newer = matches!((emf_mtime, ini_mtime), (Some(a), Some(b)) if a > b);
                        if written_by_emf(&emf_bytes) && newer
                            && let Some(on) = emf_enabled
                        {
                            return on;
                        }
                    }
                    IniRead::Absent => {}
                }
            }
            ini_enabled.unwrap_or(default_on)
        }
    }
}

/// Ensures `[<id>] enabled=1` in a server's `kiln/config/emf/<id>.ini` for an EMF mod whose `mod.json` defaults to
/// `"enabled": false`. Any `enabled` key the server's owner already wrote in the first `[<id>]` section (case ignored,
/// as `kiln-emf` reads it) stays untouched (`None`), and every other line and byte (BOM, UTF-16LE, ANSI bytes, comments,
/// line endings, other sections) stays byte for byte. A UTF-16BE file is not read by `kiln-emf` and is left as it is.
pub fn ensure_server_enabled_bytes(before: Option<&[u8]>, id: &str) -> Option<Vec<u8>> {
    let Some(bytes) = before else {
        return Some(format!("[{id}]\nenabled=1\n").into_bytes());
    };
    let mut t = Text::decode(bytes);
    if t.wide == Some(true) {
        return None;
    }
    let found = scan_mod_section(&t.units, t.wide, id);
    if found.enabled.is_some() {
        return None; // owner already wrote an enabled value (0 or 1): keep it byte for byte
    }
    let eol = match t.units.iter().position(|&c| c == NL) {
        Some(n) if n > 0 && t.units[n - 1] == CR => vec![CR, NL],
        _ => vec![NL],
    };
    let kv = [t.units_of("enabled=1"), eol.clone()].concat();
    match found.section_end {
        Some(end) => {
            let insert = if end > 0 && t.units[end - 1] == NL { kv } else { [eol, kv].concat() };
            t.units.splice(end..end, insert);
        }
        None => {
            if t.units.last().is_some_and(|&c| c != NL) {
                t.units.extend_from_slice(&eol);
            }
            let section = [t.units_of(&format!("[{id}]")), eol].concat();
            t.units.extend(section);
            t.units.extend(kv);
        }
    }
    Some(t.encode())
}

/// The server folder and its settings stem must be unambiguous on Windows. emf_core.ini
/// belongs to the network service, never to an installed mod.
pub(crate) fn server_id(id: &str) -> bool {
    id.len() <= 48 && crate::manifest::is_mod_id(id) && !id.ends_with(['.', '\n'])
        && !crate::winpath::dos_device_name(id) && id != "emf_core"
}

/// Wine can open an existing name with different casing even when the launcher's
/// filesystem would create a second directory or settings file beside it.
pub(crate) fn server_path(server: &std::path::Path, path: &std::path::Path) -> crate::Result<()> {
    crate::engine_mods::refuse_symlink_path(server, path)?;
    #[cfg(unix)]
    if !path.try_exists()? {
        let mut missing = path;
        while let Some(parent) = missing.parent() {
            if missing == server { break; }
            if parent.try_exists()? {
                let name = missing.file_name().unwrap_or_default().to_string_lossy();
                for e in std::fs::read_dir(parent)? {
                    let e = e?;
                    if e.file_name().to_string_lossy().trim_end_matches(['.', ' ']).eq_ignore_ascii_case(&name) {
                        return Err(crate::Error::new(crate::ErrorCode::Conflict, format!("{} is already present as {}", path.display(), e.path().display())));
                    }
                }
                break;
            }
            missing = parent;
        }
    }
    Ok(())
}

/// Server-side counterpart of [`switched_on`]: when an EMF mod placed enabled on `server` declares `"enabled": false`
/// in its `mod.json`, ensures `enabled=1` in `<server>/kiln/config/emf/<id>.ini` without overwriting an owner-written
/// `enabled` value or touching any other byte. Refuses symlinks along the path.
pub(crate) fn ensure_server_enabled(server: &std::path::Path, mod_dir: &std::path::Path, entry_id: &str) -> crate::Result<Option<String>> {
    let Some(emf) = crate::emf_deps::read_folder(mod_dir, Some(entry_id), true).filter(|e| e.broken.is_none()) else {
        return Ok(None);
    };
    let manifest = mod_dir.join("mod.json");
    let Ok(text) = crate::manifest::read_text(&manifest) else { return Ok(None) };
    let Ok(v) = crate::jsonc::parse(&text) else { return Ok(None) };
    if v.get("enabled").and_then(|b| b.as_bool()) != Some(false) {
        return Ok(None);
    }
    if emf.id != entry_id || !server_id(&emf.id) { return Ok(None); }
    let path = server.join("kiln").join("config").join(MOD_DIR).join(format!("{}.ini", emf.id));
    let legacy = server.join("emf/config").join(format!("{}.ini", emf.id));
    let mut edit = None;
    for file in [&path, &legacy] {
        server_path(server, file)?;
        match std::fs::symlink_metadata(file) {
            Ok(meta) => {
                if crate::quick::import_is_link(&meta) || !meta.is_file() || meta.len() > MAX_BYTES {
                    return Ok(Some(format!("{}: left as it is (a link, a folder or a large file)", file.display())));
                }
                let bytes = std::fs::read(file).map_err(crate::util::io_at(file, "reading"))?;
                // Do not mask a standalone switch by making Kiln's file newer. make_store will
                // decide whether to import it. With no Kiln file, seed from the owner's other keys.
                let Some(after) = ensure_server_enabled_bytes(Some(&bytes), &emf.id) else { return Ok(None) };
                edit.get_or_insert(after);
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(crate::util::io_at(file, "reading")(e)),
        }
    }
    let after = edit.unwrap_or_else(|| format!("[{}]\nenabled=1\n", emf.id).into_bytes());
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    crate::config::atomic_write(&path, &after)?;
    Ok(Some(format!("{}: enabled=1 (EMF mod {} defaults to off)", path.display(), emf.id)))
}

/// kiln-emf's folder of EMF mods' ini files in a profile's config folder.
pub const MOD_DIR: &str = "emf";

fn switch_on_file(dirs: &crate::paths::DataDirs, path: &std::path::Path, id: &str) -> std::result::Result<bool, String> {
    crate::engine_mods::refuse_symlink_path(&dirs.root, path).map_err(|e| format!("left as it is ({})", e.message))?;
    let meta = match std::fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(false),
        Err(e) => return Err(format!("Kiln could not read it ({e})")),
    };
    if crate::quick::import_is_link(&meta) || !meta.is_file() || meta.len() > MAX_BYTES {
        return Err("left as it is (a link, a folder or a large file)".into());
    }
    let bytes = std::fs::read(path).map_err(|e| format!("Kiln could not read it ({e})"))?;
    let Some(after) = switch_on_mod(&bytes, id) else { return Ok(false) };
    crate::config::atomic_write(path, &after).map(|()| true).map_err(|e| e.message)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn off(before: &[u8]) -> (Vec<u8>, Prior) {
        let (after, prior) = switch_off(Some(before));
        (after.unwrap_or_else(|| before.to_vec()), prior)
    }

    #[test]
    fn reads_the_value_as_emf_does() {
        // quotes are part of what is written; a later [content] and a later mode are not read
        let (after, prior) = off(b"[content]\nmode=\"on\"\nmode=auto\n[content]\nmode=on\n");
        assert_eq!(after, b"[content]\nmode=off\nmode=auto\n[content]\nmode=on\n");
        assert_eq!(prior, Prior::Value { value: "\"on\"".into(), bytes: None });
        // `;mode=on` is no key named mode; a mode in another section is not [content]'s
        let (after, prior) = off(b"[chat]\nmode=x\n[content]\n;mode=on\n");
        assert_eq!(after, b"[chat]\nmode=x\n[content]\nmode=off\n;mode=on\n");
        assert_eq!(prior, Prior::KeyAbsent);
        // off in any case is off already: the file stays as it is
        assert_eq!(switch_off(Some(b"[CONTENT]\r\n\tMODE\t=\tOFF\t;x\r\n")), (None, Prior::Value { value: "OFF".into(), bytes: None }));
        // a [content] line that ends the file
        assert_eq!(off(b"[content]").0, b"[content]\r\nmode=off\r\n");
    }

    #[test]
    fn profile_section_whitespace_and_bare_keys_keep_windows_precedence() {
        let (after, prior) = off(b"[ content \t]\rmode=on\r[content]\rmode=auto\r");
        assert_eq!(after, b"[ content \t]\rmode=off\r[content]\rmode=auto\r");
        assert_eq!(prior, Prior::Value { value: "on".into(), bytes: None });
        let before = b"[content]\nmode\nmode=on\n";
        let (after, prior) = off(before);
        assert_eq!(after, b"[content]\nmode=off\nmode\nmode=on\n");
        assert_eq!(put_back(Some(&after), &prior), PutBack::Write(before.to_vec()));
        // A bracket without a closing bracket is a key, not a new section.
        assert_eq!(off(b"[content]\n[broken\nmode=on\n").0, b"[content]\n[broken\nmode=off\n");
        // Windows trims profile whitespace, not just spaces and tabs.
        assert_eq!(off(b"\x0b[\x0cCONTENT\x1a]\n\x0bMODE\x0c=on\n").0,
            b"\x0b[\x0cCONTENT\x1a]\n\x0bMODE\x0c=off\n");
    }

    #[test]
    fn ansi_values_survive_the_receipt_and_restore_byte_for_byte() {
        let before = b"[content]\nmode=personnalis\xe9 ; comment\n[chat]\nname=\x80\n";
        let (after, prior) = off(before);
        let prior: Prior = serde_json::from_slice(&serde_json::to_vec(&prior).unwrap()).unwrap();
        assert_eq!(put_back(Some(&after), &prior), PutBack::Write(before.to_vec()));
    }

    #[test]
    fn encodings_and_duplicate_sections_round_trip_without_touching_other_bytes() {
        let text = "; café\r\n[ content ]\r\n mode = on ; keep\r\n[content]\nmode=auto\n";
        let off_text = text.replacen("= on", "= off", 1);
        let encodings = |s: &str| vec![
            s.as_bytes().to_vec(),
            [b"\xef\xbb\xbf".as_slice(), s.as_bytes()].concat(),
            [b"\xff\xfe".as_slice(), &s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<_>>()].concat(),
            [b"\xfe\xff".as_slice(), &s.encode_utf16().flat_map(u16::to_be_bytes).collect::<Vec<_>>()].concat(),
        ];
        for (before, expected) in encodings(text).into_iter().zip(encodings(&off_text)) {
            let (after, prior) = off(&before);
            assert_eq!(after, expected);
            assert_eq!(switch_off(Some(&after)).0, None, "Repair is a no-op");
            assert_eq!(put_back(Some(&after), &prior), PutBack::Write(before));
        }
        let (after, prior) = off(b"[content]\nx=1\n[CONTENT]\nmode=on\n");
        assert_eq!(after, b"[content]\nmode=off\nx=1\n[CONTENT]\nmode=on\n");
        assert_eq!(prior, Prior::KeyAbsent);
        assert_eq!(put_back(Some(&after), &prior), PutBack::Write(b"[content]\nx=1\n[CONTENT]\nmode=on\n".to_vec()));
        // Old receipts' value records remain readable, and extra fields are ignorable by an older reader.
        assert_eq!(serde_json::from_str::<Prior>(r#"{"was":"value","value":"on"}"#).unwrap(),
            Prior::Value { value: "on".into(), bytes: None });
        #[derive(Deserialize)]
        #[serde(tag = "was", rename_all = "kebab-case")]
        enum OldPrior { Value { value: String } }
        let (_, ansi) = off(b"[content]\nmode=\xe9\n");
        let OldPrior::Value { value } = serde_json::from_value(serde_json::to_value(&ansi).unwrap()).unwrap();
        assert!(!value.is_empty());
        assert!(matches!(put_back(Some(&encodings("[content]\nmode=off\n")[2]), &ansi), PutBack::Keep(_)));
    }

    #[test]
    fn put_back_needs_kilns_off() {
        let v = Prior::Value { value: "auto".into(), bytes: None };
        assert_eq!(put_back(Some(b"[content]\r\nmode = off ; x\r\n"), &v), PutBack::Write(b"[content]\r\nmode = auto ; x\r\n".to_vec()));
        assert_eq!(put_back(Some(b"[content]\r\nmode=auto\r\n"), &v), PutBack::Nothing);
        assert!(matches!(put_back(Some(b"[content]\r\nmode=Off\r\n"), &v), PutBack::Keep(why) if why.contains("mode=Off") && why.contains("before Kiln: mode=auto")));
        assert!(matches!(put_back(None, &v), PutBack::Keep(_)));
        assert_eq!(put_back(None, &Prior::FileAbsent), PutBack::Nothing);
        assert_eq!(put_back(Some(CREATED), &Prior::FileAbsent), PutBack::Remove);
        // big-endian UTF-16 round trip
        let be = |s: &str| [b"\xfe\xff".as_slice(), &s.encode_utf16().flat_map(u16::to_be_bytes).collect::<Vec<u8>>()].concat();
        let (after, prior) = off(&be("[content]\nmode=on\n"));
        assert_eq!(after, be("[content]\nmode=off\n"));
        assert_eq!(put_back(Some(&after), &prior), PutBack::Write(be("[content]\nmode=on\n")));
        // the receipt's form
        assert_eq!(serde_json::to_value(&v).unwrap(), serde_json::json!({"was": "value", "value": "auto"}));
        assert_eq!(serde_json::to_value(Prior::FileAbsent).unwrap(), serde_json::json!({"was": "file-absent"}));
    }

    #[test]
    fn a_mods_switch_turns_on_as_kiln_emf_reads_it() {
        let on = |b: &[u8]| switch_on_mod(b, "beastmaster").map(|v| String::from_utf8_lossy(&v).into_owned());
        // the value only: spaces around it, CRLF, the section name's case and spaces, other keys and sections stay
        assert_eq!(on(b"; c\r\n[ BeastMaster ]\r\n  enabled =  OFF \t\r\nk=v\r\n[x]\r\nenabled=0\r\n").as_deref(),
            Some("; c\r\n[ BeastMaster ]\r\n  enabled =  1 \t\r\nk=v\r\n[x]\r\nenabled=0\r\n"));
        for off in ["0", "false", "No", "off"] {
            assert_eq!(on(format!("[beastmaster]\nenabled={off}").as_bytes()).as_deref(), Some("[beastmaster]\nenabled=1"), "{off}");
        }
        // the last `enabled` of the section is the one read; a UTF-8 byte order mark stays
        assert_eq!(switch_on_mod(b"\xef\xbb\xbf[beastmaster]\nenabled=0\n#enabled=1\nenabled=0\n", "beastmaster"),
            Some(b"\xef\xbb\xbf[beastmaster]\nenabled=0\n#enabled=1\nenabled=1\n".to_vec()));
        assert_eq!(on(b"[beastmaster]\nenabled=0\nenabled=1\n"), None);
        // nothing kiln-emf would read as off: on already, no key, another key case, a comment after the value (kiln-emf
        // takes it as part of the value, which is no switch), a key before any section, a second section of the name,
        // another mod's section, a UTF-16 file (kiln-emf reads no key there)
        for b in [&b"[beastmaster]\nenabled=1\n"[..], b"[beastmaster]\nk=0\n", b"[beastmaster]\nEnabled=0\n", b"[beastmaster]\nenabled=0 ;x\n",
                  b"enabled=0\n[beastmaster]\n", b"[beastmaster]\n[beastmaster]\nenabled=0\n", b"[beastmaster2]\nenabled=0\n", b"",
                  b"\xff\xfe[\0b\0]\0"] {
            assert_eq!(switch_on_mod(b, "beastmaster"), None, "{}", String::from_utf8_lossy(b));
        }
        // a header without its closing bracket names the rest of the line, as kiln-emf reads it; ANSI bytes elsewhere stay
        assert_eq!(switch_on_mod(b"[beastmaster\nenabled=0\nname=\xe9\n", "beastmaster"), Some(b"[beastmaster\nenabled=1\nname=\xe9\n".to_vec()));
    }

    #[test]
    fn server_enabled_writes_one_without_touching_owners_value_or_other_bytes() {
        // missing file -> creates minimal UTF-8 LF ini
        assert_eq!(ensure_server_enabled_bytes(None, "tamer"), Some(b"[tamer]\nenabled=1\n".to_vec()));
        // owner already set enabled (any case/value) -> untouched
        for own in [
            &b"[tamer]\nenabled=0\n"[..],
            b"[Tamer]\r\nEnabled = 0\r\n",
            b"[tamer]\nenabled=false\n",
            b"[tamer]\nenabled=1\n",
            b"\xef\xbb\xbf; keep\r\n[tamer]\r\n  ENABLED = off \r\nk=caf\xe9\r\n",
        ] {
            assert_eq!(ensure_server_enabled_bytes(Some(own), "tamer"), None, "{}", String::from_utf8_lossy(own));
        }
        // section exists without enabled -> inserts enabled=1 keeping BOM, CRLF, ANSI bytes, comments, other sections
        let before = b"\xef\xbb\xbf; comment\r\n[Tamer]\r\nwheel_key=F3\r\nlabel=caf\xe9\r\n[other]\r\nenabled=0\r\n";
        let want = b"\xef\xbb\xbf; comment\r\n[Tamer]\r\nenabled=1\r\nwheel_key=F3\r\nlabel=caf\xe9\r\n[other]\r\nenabled=0\r\n";
        assert_eq!(ensure_server_enabled_bytes(Some(before), "tamer"), Some(want.to_vec()));
        // section absent -> appends section preserving existing bytes (with or without trailing newline)
        assert_eq!(ensure_server_enabled_bytes(Some(b"[other]\nx=1\n"), "tamer"), Some(b"[other]\nx=1\n[tamer]\nenabled=1\n".to_vec()));
        assert_eq!(ensure_server_enabled_bytes(Some(b"[other]\r\nx=1"), "tamer"), Some(b"[other]\r\nx=1\r\n[tamer]\r\nenabled=1\r\n".to_vec()));
        // UTF-16LE (written by EMF when non-ASCII values exist) -> preserves encoding and other code units
        let le = |s: &str| [b"\xff\xfe".as_slice(), &s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<_>>()].concat();
        assert_eq!(ensure_server_enabled_bytes(Some(&le("[tamer]\r\nname=caf\u{e9}\r\n")), "tamer"),
            Some(le("[tamer]\r\nenabled=1\r\nname=caf\u{e9}\r\n")));
        assert_eq!(ensure_server_enabled_bytes(Some(&le("[tamer]\r\nenabled=0\r\n")), "tamer"), None);
        // UTF-16BE (not read by kiln-emf) -> left alone
        let be = [b"\xfe\xff".as_slice(), &"[tamer]\n".encode_utf16().flat_map(u16::to_be_bytes).collect::<Vec<_>>()].concat();
        assert_eq!(ensure_server_enabled_bytes(Some(&be), "tamer"), None);
    }
}
