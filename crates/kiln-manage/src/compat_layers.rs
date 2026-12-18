//! (0.2.0-dev.33.17, MrIngramm) Windows' compatibility settings of a program: the Compatibility tab of its
//! Properties writes one value per program to `AppCompatFlags\Layers`, named by the program's full path, in HKCU (the
//! player's own: "Run this program as an administrator" ticked on the tab) or HKLM ("Change settings for all users").
//! The value is a list of words: markers (`~`, `$`; any word without a letter or digit) and layers (`RUNASADMIN`,
//! `HIGHDPIAWARE`, `WIN8RTM`, ...), any case, separated by any run of spaces.
//!
//! `RUNASADMIN` on `shroudforge.exe` makes every start of it from the game (which runs without administrator rights)
//! fail with Windows error 740: ShroudForge's Modloader and World Editor windows and its keyboard helper do not open.
//! Kiln's ShroudForge adapter starts them with `__COMPAT_LAYER=RunAsInvoker` so the setting no longer stops them
//! (native/plugins/shroudforge/src/elevation.h); the support report lists these values ([`concerning`]) so support sees
//! the setting, and Kiln Doctor ([`crate::doctor::compat`], [`crate::doctor::admin`]) clears breaking layers with the
//! player's confirmation and Undo. Nothing in this module writes the registry.

use std::path::Path;

/// HKCU\ or HKLM\ + this (HKLM's 64-bit view): one value per program path.
pub const LAYERS_KEY: &str = r"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
/// The launcher's exe name (tauri.conf.json `mainBinaryName`).
pub const LAUNCHER_EXE: &str = "kiln-launcher.exe";
/// The game's own executables in the game folder.
pub const GAME_EXES: [&str; 2] = ["enshrouded.exe", "enshrouded_server.exe"];
/// ShroudForge's helper executable relative to the game folder.
pub const SHROUDFORGE_REL: &str = r"shroudforge\shroudforge.exe";

/// Whose setting a value is.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Scope {
    /// HKCU: this Windows account's ("Run this program as an administrator" on the Compatibility tab).
    User,
    /// HKLM: all accounts' ("Change settings for all users").
    AllUsers,
}

impl Scope {
    pub fn hive(self) -> &'static str {
        match self {
            Scope::User => "HKCU",
            Scope::AllUsers => "HKLM",
        }
    }
}

/// One `Layers` value.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Layer {
    pub scope: Scope,
    /// The value's name: the program's full path.
    pub path: String,
    /// The value's text (`~ RUNASADMIN`).
    pub value: String,
}

impl Layer {
    pub fn run_as_admin(&self) -> bool {
        run_as_admin(&self.value)
    }

    pub fn has_breaking_layer(&self) -> bool {
        has_breaking_layer(&self.value)
    }
}

/// `~`, `$` and any other word without a letter or digit: a marker, not a layer.
fn marker(word: &str) -> bool {
    !word.chars().any(char::is_alphanumeric)
}

/// A layer that asks Windows for administrator rights or elevates child processes (causing error 740 when started from
/// an unelevated game, or mismatched elevation between launcher, game, and helpers).
pub fn elevation_layer(flag: &str) -> bool {
    matches!(
        flag.to_ascii_uppercase().as_str(),
        "RUNASADMIN" | "RUNASHIGHEST" | "ELEVATECREATEPROCESS"
    )
}

/// An older Windows version compatibility mode (spoofs OS version/APIs and breaks modern Vulkan/.NET/Kiln startup).
pub fn compat_mode_layer(flag: &str) -> bool {
    matches!(
        flag.to_ascii_uppercase().as_str(),
        "WIN95"
            | "WIN98"
            | "WINNT4SP5"
            | "WIN2000"
            | "WINXPSP2"
            | "WINXPSP3"
            | "WINSRV03SP1"
            | "WINSRV08SP1"
            | "VISTARTM"
            | "VISTASP1"
            | "VISTASP2"
            | "WIN7RTM"
            | "WIN8RTM"
    )
}

/// A Kiln-relevant compatibility layer that breaks starts from the game or stops Kiln from loading.
/// Display/DPI settings (`HIGHDPIAWARE`, `DISABLEDXMAXIMIZEDWINDOWEDMODE`, ...) and unknown flags stay.
pub fn breaking_layer(flag: &str) -> bool {
    elevation_layer(flag) || compat_mode_layer(flag)
}

/// The value asks Windows to run the program as administrator (`RUNASADMIN`, any case).
pub fn run_as_admin(value: &str) -> bool {
    value.split_whitespace().any(|w| w.eq_ignore_ascii_case("RUNASADMIN"))
}

/// The value has at least one [`breaking_layer`] word.
pub fn has_breaking_layer(value: &str) -> bool {
    value.split_whitespace().any(breaking_layer)
}

/// Non-marker words of a layer value (`~`, `$`, `#`, ... left out).
pub fn layer_flags(value: &str) -> Vec<String> {
    value.split_whitespace().filter(|w| !marker(w)).map(str::to_string).collect()
}

/// The [`breaking_layer`] words in `value`, in their original order and case.
pub fn breaking_flags(value: &str) -> Vec<String> {
    value.split_whitespace().filter(|w| breaking_layer(w)).map(str::to_string).collect()
}

/// Unique [`breaking_layer`] words across `values` (case-insensitive deduplication, preserving first spelling/order).
pub fn unique_breaking_flags<'a>(values: impl IntoIterator<Item = &'a str>) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for v in values {
        for flag in breaking_flags(v) {
            if !out.iter().any(|existing| existing.eq_ignore_ascii_case(&flag)) {
                out.push(flag);
            }
        }
    }
    out
}

/// The value without `RUNASADMIN`, every other word (markers too) kept in order; None when only markers are left (the
/// value goes). `~ HIGHDPIAWARE RUNASADMIN` -> `~ HIGHDPIAWARE`; `~ RUNASADMIN` -> None.
pub fn without_run_as_admin(value: &str) -> Option<String> {
    let kept: Vec<&str> = value.split_whitespace().filter(|w| !w.eq_ignore_ascii_case("RUNASADMIN")).collect();
    kept.iter().any(|w| !marker(w)).then(|| kept.join(" "))
}

/// The value without any [`breaking_layer`], every other word (display/DPI settings, unknown flags, markers) kept in
/// order; None when only markers (or nothing) are left so the registry value should be removed.
pub fn without_breaking_layers(value: &str) -> Option<String> {
    let kept: Vec<&str> = value.split_whitespace().filter(|w| !breaking_layer(w)).collect();
    kept.iter().any(|w| !marker(w)).then(|| kept.join(" "))
}

pub(crate) fn norm(p: &str) -> String {
    let p = p.trim().trim_matches('"');
    let p = p.strip_prefix(r"\\?\").unwrap_or(p);
    p.replace('/', "\\").trim_end_matches('\\').to_lowercase()
}

/// A well-formed local Windows path (`C:\...`, `\\?\C:\...`, `C:/...`): no UNC shares, no `..`, no control chars.
pub fn is_valid_local_windows_path(path: &str) -> bool {
    let p = path.strip_prefix(r"\\?\").unwrap_or(path);
    let b = p.as_bytes();
    let local = b.len() > 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/');
    local
        && !p.chars().any(char::is_control)
        && p.len() <= 1024
        && p[3..]
            .split(['\\', '/'])
            .all(|part| !part.is_empty() && !part.ends_with(['.', ' ']) && !part.contains([':', '"', '<', '>', '|', '?', '*']))
}

/// Path safety check for a Doctor registry value name (allows local Windows paths, plus Unix absolute paths for
/// temp-dir test fixtures on Linux; rejects UNC, relative paths, control chars, wildcards and traversal).
pub(crate) fn is_safe_registry_path(path: &str) -> bool {
    if is_valid_local_windows_path(path) {
        return true;
    }
    if path.starts_with('/') && !path.starts_with("//") && !path.chars().any(char::is_control) && path.len() <= 1024 {
        let rest = &path[1..];
        return !rest.is_empty()
            && rest
                .split(['\\', '/'])
                .all(|part| !part.is_empty() && part != "." && part != ".." && !part.contains(['"', '<', '>', '|', '?', '*']));
    }
    false
}

fn is_plain_exe_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 128
        && !name.contains(['/', '\\', ':', '"', '<', '>', '|', '?', '*'])
        && !name.chars().any(char::is_control)
        && !name.ends_with(['.', ' '])
        && name.to_ascii_lowercase().ends_with(".exe")
}

/// Programs Kiln Doctor checks and repairs in `AppCompatFlags\Layers`: the game's exes (`enshrouded.exe`,
/// `enshrouded_server.exe`, and `install_exe`), `<game>\shroudforge\shroudforge.exe`, and the Kiln launcher
/// (`launcher` or any valid local Windows path to `kiln-launcher.exe`).
pub fn is_doctor_target(path: &str, game: &Path, install_exe: &str, launcher: Option<&Path>) -> bool {
    if !is_safe_registry_path(path) {
        return false;
    }
    let p = norm(path);
    let g = norm(&game.to_string_lossy());
    if !g.is_empty() {
        for exe in GAME_EXES {
            if p == format!(r"{g}\{exe}") {
                return true;
            }
        }
        if is_plain_exe_name(install_exe) && p == format!(r"{g}\{}", install_exe.to_ascii_lowercase()) {
            return true;
        }
        if p == format!(r"{g}\{SHROUDFORGE_REL}") {
            return true;
        }
    }
    if launcher.is_some_and(|l| {
        let ls = l.to_string_lossy();
        is_safe_registry_path(&ls) && norm(&ls) == p
    }) {
        return true;
    }
    is_valid_local_windows_path(path) && program(path).eq_ignore_ascii_case(LAUNCHER_EXE)
}

/// A program the report cares about: one inside the game folder (`shroudforge\shroudforge.exe`, the game itself, a
/// tool next to it), or the Kiln launcher (`launcher`: its own path; any `kiln-launcher.exe` counts too).
pub fn concerns(path: &str, game: &Path, launcher: Option<&Path>) -> bool {
    let p = norm(path);
    let g = norm(&game.to_string_lossy());
    if !g.is_empty() && p.strip_prefix(&g).is_some_and(|rest| rest.starts_with('\\') && rest.len() > 1) {
        return true;
    }
    if launcher.is_some_and(|l| norm(&l.to_string_lossy()) == p) {
        return true;
    }
    p.rsplit('\\').next() == Some(LAUNCHER_EXE)
}

/// The values of `all` that [`concerns`] the game folder or the launcher, the player's own first, then by path.
pub fn concerning(all: Vec<Layer>, game: &Path, launcher: Option<&Path>) -> Vec<Layer> {
    let mut out: Vec<Layer> = all.into_iter().filter(|l| concerns(&l.path, game, launcher)).collect();
    out.sort_by(|a, b| (a.scope, norm(&a.path)).cmp(&(b.scope, norm(&b.path))));
    out
}

/// The program's file name (`shroudforge.exe`) from a value's path.
pub fn program(path: &str) -> &str {
    path.trim_end_matches(['\\', '/']).rsplit(['\\', '/']).next().unwrap_or(path)
}

/// The file names of these values' programs, each once (Windows names compare without case), in their order.
pub fn programs<'a>(layers: &[&'a Layer]) -> Vec<&'a str> {
    let mut out: Vec<&str> = Vec::new();
    for l in layers {
        let p = program(&l.path);
        if !out.iter().any(|o| o.eq_ignore_ascii_case(p)) {
            out.push(p);
        }
    }
    out
}

/// What to untick for a value with `RUNASADMIN`, in the player's words.
pub fn untick_advice(l: &Layer) -> String {
    let exe = program(&l.path);
    match l.scope {
        Scope::User => format!(
            "right-click {exe}, open Properties > Compatibility and untick \"Run this program as an administrator\""
        ),
        Scope::AllUsers => format!(
            "right-click {exe}, open Properties > Compatibility, click \"Change settings for all users\" and untick \"Run this program as an administrator\" there (Windows asks for administrator rights)"
        ),
    }
}

/// A value's text: REG_SZ or REG_EXPAND_SZ, also when another program wrote it without its terminating NUL (the
/// registry reader keeps such text as raw bytes); None for any other type or odd-byte raw data.
pub(crate) fn value_text(d: &crate::doctor::admin::RegData) -> Option<String> {
    use crate::doctor::admin::RegData;
    const REG_SZ: u32 = 1;
    const REG_EXPAND_SZ: u32 = 2;
    match d {
        RegData::Sz(s) | RegData::ExpandSz(s) => Some(s.clone()),
        RegData::Other { kind: REG_SZ | REG_EXPAND_SZ, bytes } if bytes.len() % 2 == 0 => {
            let w: Vec<u16> = bytes.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            Some(String::from_utf16_lossy(&w).trim_end_matches('\0').to_string())
        }
        _ => None,
    }
}

/// Computes the cleaned `RegData` for a `Layers` entry with breaking layers removed:
/// - `None`: not a text value, or contains no [`breaking_layer`] (nothing to repair).
/// - `Some(None)`: only breaking layers and markers were present (the registry value should be removed).
/// - `Some(Some(after))`: non-breaking flags stay, preserving `ExpandSz` vs `Sz`.
pub fn after_reg_data(d: &crate::doctor::admin::RegData) -> Option<Option<crate::doctor::admin::RegData>> {
    use crate::doctor::admin::RegData;
    let text = value_text(d)?;
    if !has_breaking_layer(&text) {
        return None;
    }
    let expand = matches!(d, RegData::ExpandSz(_) | RegData::Other { kind: 2, .. });
    let after = without_breaking_layers(&text).map(|s| if expand { RegData::ExpandSz(s) } else { RegData::Sz(s) });
    Some(after)
}

/// HKCU's and HKLM's `Layers` values (read only: the registry is opened for reading values, never written), or why the
/// player's own (HKCU) could not be read. HKLM's (all users) may be closed to an account without administrator rights:
/// then only HKCU's are listed, quietly.
#[cfg(windows)]
pub fn read() -> std::result::Result<Vec<Layer>, String> {
    use crate::doctor::admin::{Registry, win::Hklm};
    let mut out = Vec::new();
    for (scope, reg) in [(Scope::User, Hklm::current_user()), (Scope::AllUsers, Hklm::new())] {
        match reg.values(LAYERS_KEY) {
            Ok(values) => out.extend(values.into_iter().filter_map(|(path, d)| {
                Some(Layer { scope, path, value: value_text(&d)? })
            })),
            Err(e) if scope == Scope::User => return Err(format!("{}: {}", scope.hive(), e.message)),
            Err(_) => {}
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    #[test]
    fn run_as_admin_is_a_word_of_the_value() {
        assert!(run_as_admin("~ RUNASADMIN"));
        assert!(run_as_admin("~ HIGHDPIAWARE RUNASADMIN"));
        assert!(run_as_admin("$ ~ RUNASADMIN WIN8RTM"));
        assert!(run_as_admin("~ runasadmin"));
        assert!(!run_as_admin("~ HIGHDPIAWARE"));
        assert!(!run_as_admin("~ RUNASINVOKER"));
        assert!(!run_as_admin("~ NOTRUNASADMIN"));
        assert!(!run_as_admin(""));
        assert!(run_as_admin("  $  ~\tRunAsAdmin  "), "extra spaces, tabs, mixed case");
        assert!(!run_as_admin("~ RUNASADMIN2"));
    }

    #[test]
    fn without_run_as_admin_keeps_the_other_words() {
        assert_eq!(without_run_as_admin("~ RUNASADMIN"), None);
        assert_eq!(without_run_as_admin("~ HIGHDPIAWARE RUNASADMIN").as_deref(), Some("~ HIGHDPIAWARE"));
        assert_eq!(without_run_as_admin("$ ~ RUNASADMIN WIN8RTM").as_deref(), Some("$ ~ WIN8RTM"));
        assert_eq!(without_run_as_admin("$ ~ RUNASADMIN"), None);
        assert_eq!(without_run_as_admin("RUNASADMIN"), None);
        assert_eq!(without_run_as_admin("~ RunAsAdmin  DISABLEDXMAXIMIZEDWINDOWEDMODE").as_deref(), Some("~ DISABLEDXMAXIMIZEDWINDOWEDMODE"));
        assert_eq!(without_run_as_admin("~ HIGHDPIAWARE").as_deref(), Some("~ HIGHDPIAWARE"));
        assert_eq!(without_run_as_admin("  ~   runAsAdmin\tHIGHDPIAWARE  ").as_deref(), Some("~ HIGHDPIAWARE"), "spaces and tabs");
        assert_eq!(without_run_as_admin("# ~ RUNASADMIN"), None, "any word without a letter is a marker");
        assert_eq!(without_run_as_admin(""), None);
        assert_eq!(without_run_as_admin("$ ~ win8rtm RUNASADMIN").as_deref(), Some("$ ~ win8rtm"), "case kept");
    }

    #[test]
    fn value_text_reads_text_values_also_without_their_nul() {
        use crate::doctor::admin::RegData;
        let bytes = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
        assert_eq!(value_text(&RegData::Sz("~ RUNASADMIN".into())).as_deref(), Some("~ RUNASADMIN"));
        assert_eq!(value_text(&RegData::ExpandSz("~ RUNASADMIN".into())).as_deref(), Some("~ RUNASADMIN"));
        assert_eq!(value_text(&RegData::Other { kind: 1, bytes: bytes("~ RUNASADMIN") }).as_deref(), Some("~ RUNASADMIN"));
        assert_eq!(value_text(&RegData::Other { kind: 2, bytes: bytes("~ RUNASADMIN\0\0") }).as_deref(), Some("~ RUNASADMIN"));
        assert_eq!(value_text(&RegData::Dword(1)), None);
        assert_eq!(value_text(&RegData::Other { kind: 3, bytes: bytes("~ RUNASADMIN") }), None);
    }

    #[test]
    fn concerns_the_game_folder_and_the_launcher() {
        let game = PathBuf::from(r"F:\SteamLibrary\steamapps\common\Enshrouded");
        let sf = r"F:\SteamLibrary\steamapps\common\Enshrouded\shroudforge\shroudforge.exe";
        assert!(concerns(sf, &game, None));
        assert!(concerns(&sf.to_lowercase(), &game, None), "Windows paths compare without case");
        assert!(concerns(r"F:/SteamLibrary/steamapps/common/Enshrouded/enshrouded.exe", &game, None));
        assert!(concerns(r"\\?\F:\SteamLibrary\steamapps\common\Enshrouded\enshrouded.exe", &game, None));
        assert!(!concerns(r"F:\SteamLibrary\steamapps\common\Enshrouded2\enshrouded.exe", &game, None), "a sibling folder");
        assert!(!concerns(r"F:\SteamLibrary\steamapps\common\Enshrouded", &game, None), "the folder itself is no program");
        assert!(!concerns(r"C:\Program Files\Steam\steam.exe", &game, None));
        let launcher = PathBuf::from(r"C:\Users\x\AppData\Local\Kiln Launcher\kiln-launcher.exe");
        assert!(concerns(r"C:\Users\x\AppData\Local\Kiln Launcher\kiln-launcher.exe", &game, Some(&launcher)));
        assert!(concerns(r"D:\Tools\Kiln\Kiln-Launcher.exe", &game, None), "any kiln-launcher.exe");
        assert!(!concerns(r"D:\Tools\kilnctl.exe", &game, None));
        assert!(concerns(r"D:\Tools\kilnctl.exe", &game, Some(Path::new(r"d:\tools\KILNCTL.exe"))), "the running tool");
    }

    #[test]
    fn concerning_filters_and_sorts() {
        let game = PathBuf::from(r"F:\Games\Enshrouded");
        let l = |scope, path: &str, value: &str| Layer { scope, path: path.into(), value: value.into() };
        let all = vec![
            l(Scope::AllUsers, r"F:\Games\Enshrouded\shroudforge\shroudforge.exe", "~ RUNASADMIN"),
            l(Scope::User, r"C:\Windows\notepad.exe", "~ RUNASADMIN"),
            l(Scope::User, r"F:\Games\Enshrouded\shroudforge\shroudforge.exe", "$ ~ RUNASADMIN WIN8RTM"),
            l(Scope::User, r"F:\Games\Enshrouded\enshrouded.exe", "~ HIGHDPIAWARE"),
        ];
        let got = concerning(all, &game, None);
        let paths: Vec<(Scope, &str)> = got.iter().map(|l| (l.scope, l.path.as_str())).collect();
        assert_eq!(paths, vec![
            (Scope::User, r"F:\Games\Enshrouded\enshrouded.exe"),
            (Scope::User, r"F:\Games\Enshrouded\shroudforge\shroudforge.exe"),
            (Scope::AllUsers, r"F:\Games\Enshrouded\shroudforge\shroudforge.exe"),
        ]);
        assert!(got[1].run_as_admin() && !got[0].run_as_admin());
    }

    #[test]
    fn programs_are_named_once() {
        let l = |scope, path: &str| Layer { scope, path: path.into(), value: "~ RUNASADMIN".into() };
        let a = l(Scope::User, r"F:\G\shroudforge\shroudforge.exe");
        let b = l(Scope::AllUsers, r"f:\g\shroudforge\ShroudForge.exe");
        let c = l(Scope::User, r"F:\G\enshrouded.exe");
        assert_eq!(programs(&[&a, &b, &c]), vec!["shroudforge.exe", "enshrouded.exe"]);
        assert_eq!(program("C:/x/kiln-launcher.exe"), "kiln-launcher.exe");
        assert_eq!(program("kiln-launcher.exe"), "kiln-launcher.exe");
    }

    /// The real read on this Windows machine: HKCU is always readable by its own account (an HKLM failure is quiet).
    #[cfg(windows)]
    #[test]
    fn read_works_on_windows() {
        read().expect("HKCU's Layers key reads");
    }

    #[test]
    fn advice_says_what_to_untick() {
        let user = Layer { scope: Scope::User, path: r"F:\G\shroudforge\shroudforge.exe".into(), value: "~ RUNASADMIN".into() };
        let all = Layer { scope: Scope::AllUsers, ..user.clone() };
        assert!(untick_advice(&user).starts_with("right-click shroudforge.exe, open Properties > Compatibility and untick \"Run this program as an administrator\""));
        assert!(untick_advice(&all).contains("\"Change settings for all users\""));
    }

    #[test]
    fn breaking_layers_and_without_breaking_layers_keep_display_flags() {
        for flag in [
            "RUNASADMIN",
            "RunAsAdmin",
            "RUNASHIGHEST",
            "ELEVATECREATEPROCESS",
            "WIN95",
            "WIN98",
            "WINNT4SP5",
            "WIN2000",
            "WINXPSP2",
            "WINXPSP3",
            "WINSRV03SP1",
            "WINSRV08SP1",
            "VISTARTM",
            "VISTASP1",
            "VISTASP2",
            "WIN7RTM",
            "WIN8RTM",
        ] {
            assert!(breaking_layer(flag), "{flag}");
        }
        for keep in [
            "HIGHDPIAWARE",
            "DPIUNAWARE",
            "GDIDPISCALING",
            "DISABLEDXMAXIMIZEDWINDOWEDMODE",
            "RUNASINVOKER",
            "CustomFlag",
            "~",
            "$",
        ] {
            assert!(!breaking_layer(keep), "{keep}");
        }
        assert!(has_breaking_layer("~ HIGHDPIAWARE RUNASADMIN WIN8RTM"));
        assert!(has_breaking_layer("$ ~ RunAsHighest"));
        assert!(has_breaking_layer("~ ElevateCreateProcess"));
        assert!(!has_breaking_layer("~ HIGHDPIAWARE DISABLEDXMAXIMIZEDWINDOWEDMODE"));
        assert_eq!(breaking_flags("$ ~ RUNASADMIN WIN8RTM HIGHDPIAWARE"), vec!["RUNASADMIN", "WIN8RTM"]);
        assert_eq!(
            unique_breaking_flags(["~ RUNASADMIN WIN7RTM", "$ ~ runasadmin RunAsHighest"]),
            vec!["RUNASADMIN", "WIN7RTM", "RunAsHighest"]
        );
        assert_eq!(without_breaking_layers("~ RUNASADMIN"), None);
        assert_eq!(without_breaking_layers("$ ~ RUNASADMIN WIN8RTM"), None);
        assert_eq!(without_breaking_layers("# ~ RunAsHighest ElevateCreateProcess"), None);
        assert_eq!(
            without_breaking_layers("$ ~ RUNASADMIN WIN7RTM HIGHDPIAWARE").as_deref(),
            Some("$ ~ HIGHDPIAWARE")
        );
        assert_eq!(
            without_breaking_layers("~ RUNASINVOKER RUNASADMIN").as_deref(),
            Some("~ RUNASINVOKER")
        );
    }

    #[test]
    fn after_reg_data_preserves_type_and_handles_nul_less_text() {
        use crate::doctor::admin::RegData;
        let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
        assert_eq!(after_reg_data(&RegData::Sz("~ HIGHDPIAWARE".into())), None);
        assert_eq!(after_reg_data(&RegData::Dword(1)), None);
        assert_eq!(after_reg_data(&RegData::Sz("~ RUNASADMIN".into())), Some(None));
        assert_eq!(
            after_reg_data(&RegData::Sz("~ RUNASADMIN HIGHDPIAWARE".into())),
            Some(Some(RegData::Sz("~ HIGHDPIAWARE".into())))
        );
        assert_eq!(
            after_reg_data(&RegData::ExpandSz("$ ~ WIN8RTM HIGHDPIAWARE".into())),
            Some(Some(RegData::ExpandSz("$ ~ HIGHDPIAWARE".into())))
        );
        assert_eq!(
            after_reg_data(&RegData::Other { kind: 1, bytes: utf16("~ RUNASADMIN") }),
            Some(None)
        );
        assert_eq!(
            after_reg_data(&RegData::Other { kind: 2, bytes: utf16("~ WIN7RTM HIGHDPIAWARE") }),
            Some(Some(RegData::ExpandSz("~ HIGHDPIAWARE".into())))
        );
        assert_eq!(after_reg_data(&RegData::Other { kind: 1, bytes: vec![1] }), None, "odd byte count");
    }

    #[test]
    fn doctor_targets_only_game_exes_shroudforge_and_launcher() {
        let game = PathBuf::from(r"F:\SteamLibrary\steamapps\common\Enshrouded");
        let launcher = PathBuf::from(r"C:\Users\player\AppData\Local\Kiln Launcher\kiln-launcher.exe");
        for ok in [
            r"F:\SteamLibrary\steamapps\common\Enshrouded\enshrouded.exe",
            r"f:\steamlibrary\steamapps\common\enshrouded\ENSHROUDED.EXE",
            r"\\?\F:\SteamLibrary\steamapps\common\Enshrouded\enshrouded.exe",
            r"F:/SteamLibrary/steamapps/common/Enshrouded/enshrouded_server.exe",
            r"F:\SteamLibrary\steamapps\common\Enshrouded\shroudforge\shroudforge.exe",
            r"F:\SteamLibrary\steamapps\common\Enshrouded\SHROUDFORGE\ShroudForge.EXE",
            r"C:\Users\player\AppData\Local\Kiln Launcher\kiln-launcher.exe",
            r"D:\Tools\Kiln\Kiln-Launcher.exe",
        ] {
            assert!(is_doctor_target(ok, &game, "enshrouded.exe", Some(&launcher)), "should match: {ok}");
        }
        for no in [
            r"F:\SteamLibrary\steamapps\common\Enshrouded\other_tool.exe",
            r"F:\SteamLibrary\steamapps\common\Enshrouded\shroudforge\other.exe",
            r"F:\SteamLibrary\steamapps\common\Enshrouded2\enshrouded.exe",
            r"F:\SteamLibrary\steamapps\common\Enshrouded",
            r"C:\Windows\notepad.exe",
            r"\\server\share\kiln-launcher.exe",
            "kiln-launcher.exe",
            r"C:\Tools\..\kiln-launcher.exe",
            "C:\\Tools\\kiln-launcher.exe\0x",
        ] {
            assert!(!is_doctor_target(no, &game, "enshrouded.exe", Some(&launcher)), "must not match: {no}");
        }
    }
}
