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
//! the setting. Read only: nothing here writes the registry.

use std::path::Path;

/// HKCU\ or HKLM\ + this (HKLM's 64-bit view): one value per program path.
pub const LAYERS_KEY: &str = r"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
/// The launcher's exe name (tauri.conf.json `mainBinaryName`).
pub const LAUNCHER_EXE: &str = "kiln-launcher.exe";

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
}

/// `~`, `$` and any other word without a letter or digit: a marker, not a layer.
fn marker(word: &str) -> bool {
    !word.chars().any(char::is_alphanumeric)
}

/// The value asks Windows to run the program as administrator (`RUNASADMIN`, any case).
pub fn run_as_admin(value: &str) -> bool {
    value.split_whitespace().any(|w| w.eq_ignore_ascii_case("RUNASADMIN"))
}

/// The value without `RUNASADMIN`, every other word (markers too) kept in order; None when only markers are left (the
/// value goes). `~ HIGHDPIAWARE RUNASADMIN` -> `~ HIGHDPIAWARE`; `~ RUNASADMIN` -> None.
pub fn without_run_as_admin(value: &str) -> Option<String> {
    let kept: Vec<&str> = value.split_whitespace().filter(|w| !w.eq_ignore_ascii_case("RUNASADMIN")).collect();
    kept.iter().any(|w| !marker(w)).then(|| kept.join(" "))
}

fn norm(p: &str) -> String {
    let p = p.trim().trim_matches('"');
    let p = p.strip_prefix(r"\\?\").unwrap_or(p);
    p.replace('/', "\\").trim_end_matches('\\').to_lowercase()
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
/// registry reader keeps such text as raw bytes); None for any other type.
#[cfg(any(windows, test))]
fn value_text(d: &crate::doctor::admin::RegData) -> Option<String> {
    use crate::doctor::admin::RegData;
    const REG_SZ: u32 = 1;
    const REG_EXPAND_SZ: u32 = 2;
    match d {
        RegData::Sz(s) | RegData::ExpandSz(s) => Some(s.clone()),
        RegData::Other { kind: REG_SZ | REG_EXPAND_SZ, bytes } => {
            let w: Vec<u16> = bytes.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            Some(String::from_utf16_lossy(&w).trim_end_matches('\0').to_string())
        }
        _ => None,
    }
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
}
