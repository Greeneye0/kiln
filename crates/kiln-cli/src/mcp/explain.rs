// SPDX-License-Identifier: MIT
//! `kiln_explain_log`: findings in a pasted kiln.log, with the rules of kiln-manage's support report (the last boot as
//! `kiln_manage::logs::boot_state` reads it, its safe-idle and overlay findings) and the loader's, the fault policy's and
//! kiln.hooks' own log lines. Pure: the text in, findings out.
//!
//! Privacy (frostdev.io/kiln/privacy): a log holds paths, user names, Steam ids and other players' names. A finding
//! quotes at most a short excerpt of one line, and every quote goes through `kiln_manage::report::redact` with the
//! home folders found in the text itself, the players it names, Steam ids, addresses and mail addresses taken out.

use kiln_manage::logs::{boot_state, parse_line};
use kiln_manage::report::{Redactor, redact};

/// The longest log this tool reads.
pub const MAX_LOG: usize = 256 * 1024;
/// At most this many findings (the rest are counted).
const MAX_FINDINGS: usize = 25;
/// A quoted line, at most.
const QUOTE: usize = 160;

/// The same id at most this many times from [`LINES`] (a fault that repeats says the same thing again).
const PER_ID: usize = 3;
/// A quoted line of [`LINES`], at most: what to do often stands at its end.
const LONG_QUOTE: usize = 300;

/// A line Kiln writes when something went wrong, and the next step: `needles` are pieces of the line that hold no
/// values, all of them present.
struct Line {
    needles: &'static [&'static str],
    id: &'static str,
    level: &'static str,
    what: &'static str,
    fix: &'static str,
}

const fn line(needles: &'static [&'static str], id: &'static str, level: &'static str, what: &'static str, fix: &'static str) -> Line {
    Line { needles, id, level, what, fix }
}

const FEATURE_OFF_FIX: &str = "Kiln leaves the feature off because the game ended while it was tried. The line or its capability row names the file in kiln/state to delete to try again (kiln_capabilities); report it if it happens again";
const BUFF_CLONE_FIX: &str = "the mod's copy of that buff is not made: kiln_capabilities gamedata.expanded_buff_room says why; make fewer copies or update Kiln";

const LINES: &[Line] = &[
    // .NET under Wine and Proton (0.2.0-dev.33.40)
    line(&["clr: .NET did not start (0x8007013d). Wine or Proton loaded "], "foreign-dbghelp", "problem", "another tool's dbghelp.dll is loaded from the game folder and .NET did not start",
        "send the log's `clr:` lines to the Kiln team (kiln_request_api or Discord). The file belongs to another tool: without it in the game folder Wine loads its own, and that tool then does not run"),
    line(&["clr: Wine: could not supply "], "foreign-dll-import", "warning", "Kiln could not give another tool's DLL a function .NET needs",
        "if the C# mods did not load, move that tool's DLL out of the game folder; report the line"),
    line(&["clr: loaded from the game folder: "], "foreign-dll", "info", "DLLs of another tool in the game folder stand in for system ones",
        "nothing to do while the C# mods load"),
    // a mod's long loop under an old Wine (0.2.0-dev.33.27)
    line(&["this Wine is too old to interrupt a computing thread"], "wine-long-loop", "warning", "under this Wine a mod's long calculation can freeze the game or server",
        "run it with Wine 10 or newer (GE-Proton 11 can too); until then a mod's long loop needs a Thread.Yield() (docs: modding/tasks.md)"),
    line(&[".NET did not start the way Kiln prepares it"], "wine-long-loop", "warning", "Kiln could not set up .NET for Wine; a mod's long calculation can freeze the game or server",
        "report the line to the Kiln team; until then a mod's long loop needs a Thread.Yield() (docs: modding/tasks.md)"),
    // the effect program list (0.2.0-dev.33.40)
    line(&["program(s) of mods left out"], "effect-programs-full", "problem", "effects of mods are left out of this world",
        "what the mods named do with those effects does nothing in this world. The end of the line says why Kiln could not make the list longer (an unverified game build or `\"expandedRoom\": false` in kiln/config/content.json: update Kiln or remove the switch); otherwise use fewer of those mods. The next world tries again"),
    // a player's effect slots (0.2.0-dev.33.38)
    line(&["buff slots full "], "buff-slots-full", "warning", "a player has no room for another effect",
        "an admin's `/kiln.buffs <player>` shows what holds the room: gear, food, potions and mods share it. A player holds 128 (16 on an unverified build or with `\"expandedRoom\": false` in kiln/config/content.json)"),
    line(&["buff window full "], "buff-window-full", "warning", "all 16 effects a player's own game sees are protected",
        "the server still has room, but that game can refuse a potion or a scroll; `/kiln.buffs <player>` shows which effects hold the 16"),
    line(&["saved buffs over 16 "], "saved-buffs-over", "warning", "more saved effects than a character can take along",
        "the game carries at most 16 of them over; the others end when the player leaves. Nothing is broken"),
    // the world save's 64 MiB (0.2.0-dev.33.35)
    line(&["saves: this world does not fit the "], "save-too-big", "problem", "the world is not being saved",
        "back the world up now, and add or enlarge no more Flame Altars in it. Removing altars or making their areas smaller frees room, but the game no longer saves blocks outside the areas that are left: they are lost. Do it only for buildings nobody needs"),
    line(&["saves: this world save takes "], "save-size", "info", "how full the world save is",
        "a world that no longer fits can't be saved: back it up, and from about 80 % on add or enlarge no more Flame Altars. Don't remove altars or make their areas smaller to save room: blocks outside the areas that are left are lost"),
    // things of mods a start does not have (0.2.0-dev.33.23)
    line(&["was saved with things from mods that this start does not have"], "mods-missing-world", "problem", "the world holds things of mods that did not load",
        "stop before anyone plays on: install those mods again or repair the block the log refuses. The next lines say where Kiln copied the world"),
    line(&["the copy of world ", " from before that is "], "world-copy", "info", "Kiln copied the world before the mods' things were lost",
        "to get them back: stop the game or the server, install the mod again, restore that copy in the Kiln Launcher (Backups), then start"),
    line(&["world ", " is NOT copied ("], "world-not-copied", "problem", "Kiln could not copy the world before its next save",
        "copy the save folder yourself now; its \"backup\" folder has the game's own older saves"),
    // blocks (0.2.0-dev.33.31)
    line(&["blocks: ", "is left out", "the mod goes on"], "block-left-out", "problem", "a block of a mod was refused; the rest of the mod loads",
        "fix the block the line names (kiln_validate checks a blocks file, kiln_schema shows its fields)"),
    // a task that holds the world (0.2.0-dev.33.27)
    line(&["tick: no server step for "], "server-stalled", "warning", "the server made no step while a mod's task ran",
        "the line names the task: its mod's author checks that it does not block (`.Result` or `Wait()` on an AsTask() task) and looks at ctx.Cancellation in long loops (docs: modding/tasks.md)"),
    line(&["player-storage: slot ", "storage is not ready"], "storage-not-ready", "warning", "a player's mod storage did not get ready",
        "the end of the line names the cause; a mod sees `Waiting` and tries again shortly, it does not treat the storage as empty"),
    // a hosted world's own player (0.2.0-dev.33.28)
    line(&["prediction: the local player seems to be out of the game's prediction"], "prediction-lost", "warning", "the host's own player fell out of the game's movement prediction",
        "if movement jitters, leave the world and join it again, or restart the game"),
    line(&["prediction: ", " m in "], "prediction-corrections", "info", "the server moved the host's own player back",
        "the line names the longest server step just before and, when known, what took it: a slow handler of a mod is worth telling its author"),
    line(&["could not be read at start, so it is not written over"], "keybinds-unreadable", "warning", "the key settings could not be read",
        "fix or delete that file and restart; key changes are not saved until then"),
    line(&["the saved look of character ", "can't be read"], "saved-look-unreadable", "info", "a character's saved look can't be read, so it is not shown",
        "it stays saved as it is; the player can choose the look again"),
    line(&["buff clones are not available"], "buff-clones", "warning", "mods' copies of buffs are off", BUFF_CLONE_FIX),
    line(&["near memory had no room for ", "buff clones"], "buff-clones", "warning", "less room for mods' buff copies than usual", BUFF_CLONE_FIX),
    line(&["Kiln's buff collection is full"], "buff-clones", "warning", "no room for another copy of a buff", BUFF_CLONE_FIX),
    line(&["type order differs from name order"], "type-order", "problem", "a mod's ECS program was refused for the order of its components",
        "a C# mod: update Kiln to 0.2.0-dev.33.25 or newer (an EMF mod: 33.24). A `\"world\": \"both\"` program refused in one world: declare it once for \"server\" and once for \"client\""),
    line(&["the game ended while"], "feature-off", "warning", "a feature is off since an earlier start", FEATURE_OFF_FIX),
    line(&["it ended the game before with this Kiln"], "feature-off", "info", "a feature stays off for this Kiln and game build", FEATURE_OFF_FIX),
];

#[derive(Debug, Clone, PartialEq)]
pub struct Finding {
    /// Stable id: boot, clr-failed, optiscaler-dbghelp-wine, optiscaler-menu-key, safe-idle, overlay-off, not-booted,
    /// mod-refused, missing-member, api-version, kiln-range, capability-off, non-ntfs-filesystem, stale-mods-state,
    /// mod-faulted, mod-disabled, mod-errors, hook-refused, hook-overlap, native-unsupported, unverified-build,
    /// vk-suboptimal, world-writes-off, world-programs-full, late-dll-ended-game, mods-loaded, mod-skipped, errors,
    /// not-kiln-log, and the ids of [`LINES`].
    pub id: &'static str,
    /// problem, warning, info
    pub level: &'static str,
    pub text: String,
    /// What to do.
    pub fix: Option<String>,
}

/// The home folders a text names: `/home/x`, `/Users/x`, `/var/home/x`, `C:\Users\x` (also with doubled backslashes)
/// and Wine's `Z:\home\x`.
pub fn homes_in(text: &str) -> Vec<String> {
    let mut out: Vec<String> = vec![];
    let push = |h: String, out: &mut Vec<String>| {
        if !out.contains(&h) {
            out.push(h);
        }
    };
    let name_at = |s: &str| -> String { s.chars().take_while(|c| !matches!(c, '/' | '\\' | '"' | '\'' | ' ' | ':' | ')' | ']' | ',' | ';' | '\n')).collect() };
    for (needle, linux) in [("/home/", true), ("/Users/", true), ("/var/home/", true)] {
        let mut rest = text;
        while let Some(i) = rest.find(needle) {
            let n = name_at(&rest[i + needle.len()..]);
            if !n.is_empty() {
                let base = &needle[..needle.len() - 1];
                push(if linux { format!("{base}/{n}") } else { n.clone() }, &mut out);
            }
            rest = &rest[i + needle.len()..];
        }
    }
    // Wine's Z:\home\x (also with doubled backslashes): the Linux home, which add_home also matches in Z: form
    for pat in ["z:\\home\\", "z:\\\\home\\\\"] {
        let lower = text.to_ascii_lowercase();
        let mut from = 0;
        while let Some(j) = lower[from..].find(pat) {
            let at = from + j + pat.len();
            let n = name_at(&text[at..]);
            if !n.is_empty() {
                push(format!("/home/{n}"), &mut out);
            }
            from = at;
        }
    }
    // C:\Users\x, C:\\Users\\x, C:/Users/x, any drive
    let lower = text.to_ascii_lowercase();
    for pat in ["\\users\\", "\\\\users\\\\", "/users/"] {
        let mut from = 0;
        while let Some(j) = lower[from..].find(pat) {
            let at = from + j;
            if at >= 2 && text.as_bytes()[at - 1] == b':' && text.as_bytes()[at - 2].is_ascii_alphabetic() {
                let drive = &text[at - 2..at];
                let n = name_at(&text[at + pat.len()..]);
                if !n.is_empty() {
                    push(format!("{drive}\\Users\\{n}"), &mut out);
                }
            }
            from = at + pat.len();
        }
    }
    out
}

/// The redactor for a pasted text: its own home folders and players.
pub fn redactor_for(text: &str) -> Redactor {
    let mut r = Redactor::default();
    for h in homes_in(text) {
        r.add_home(&h);
        if let Some(name) = h.rsplit(['/', '\\']).next() {
            r.add_word(name, "<user>");
        }
    }
    r.add_players_from(text);
    // the buff lines name a player as `player <name> (entity N)`, a shape the shared redactor does not know
    for l in text.lines().filter(|l| l.contains("buff slots full ") || l.contains("buff window full ") || l.contains("saved buffs over 16 ")) {
        if let Some(rest) = after(l, ", player ")
            && let Some(end) = rest.find(" (entity ")
        {
            r.add_word(&rest[..end], "<player>");
        }
    }
    r
}

/// A short, redacted quote of one line.
pub fn quote(line: &str, r: &Redactor) -> String {
    super::text::cut(&redact(line.trim(), r), QUOTE)
}

fn after<'a>(s: &'a str, key: &str) -> Option<&'a str> {
    s.find(key).map(|i| &s[i + key.len()..])
}

/// The mod id of `mod <id> ...`.
fn mod_id(m: &str) -> Option<&str> {
    m.strip_prefix("mod ")?.split([' ', ':']).next().filter(|s| !s.is_empty())
}

pub struct Explained {
    pub findings: Vec<Finding>,
    /// Findings left out over the cap.
    pub more: usize,
    pub lines: usize,
    pub kiln_lines: usize,
}

pub fn explain(text: &str) -> Explained {
    let text = text.replace('\r', "");
    let r = redactor_for(&text);
    let st = boot_state(&text);
    let mut f: Vec<Finding> = vec![];
    let add = |f: &mut Vec<Finding>, id: &'static str, level: &'static str, text: String, fix: Option<&str>| {
        if !f.iter().any(|x| x.id == id && x.text == text) {
            f.push(Finding { id, level, text, fix: fix.map(str::to_string) });
        }
    };
    let lines: Vec<&str> = text.lines().collect();
    let kiln_lines = lines.iter().filter(|l| parse_line(l).is_some()).count();
    if st.started {
        let mut s = format!("Kiln {} started", st.kiln.as_deref().unwrap_or("?"));
        if let Some(x) = &st.side {
            s += &format!(" as the {x}");
        }
        if let Some(x) = &st.start_time {
            s += &format!(" at {x}");
        }
        s += &format!("; boot complete: {}; {} warning(s), {} error(s) in this boot", if st.boot_complete { "yes" } else { "no" }, st.warnings, st.errors.len());
        if !st.services.is_empty() {
            s += &format!("; {} service(s)", st.services.len());
        }
        add(&mut f, "boot", "info", s, None);
        if st.verified == Some(false) {
            add(&mut f, "unverified-build", "warning", format!("the game build is not in Kiln's verified list ({}): features whose symbols did not resolve are off", quote(st.build.as_deref().unwrap_or(""), &r)),
                Some("update Kiln (a new game patch usually needs a Kiln update); kiln_capabilities says what is off"));
        }
        if !st.boot_complete && !st.world_started {
            add(&mut f, "not-booted", "warning", "the log ends before `boot complete`: Kiln was still starting, or stopped while starting".into(), Some("paste the whole log of one start, up to the first world (or the crash)"));
        }
    } else if kiln_lines == 0 {
        add(&mut f, "not-kiln-log", "warning", "no kiln.log lines (`[I 10:56:23.738] [kiln] ...`) in the text".into(), Some("paste <game or server folder>/kiln/logs/kiln.log (kiln logs prints it)"));
    }
    if let Some(x) = &st.safe_idle {
        add(&mut f, "safe-idle", "problem", format!("Kiln stayed idle and loaded no mods: {}", quote(x, &r)), Some("an unverified or unknown game build: update Kiln; until then mods do not load"));
    }
    if st.ui_swapchain && !st.ui_device {
        let who = st.ui_patched_by.as_deref().map(|w| format!(" ({w} has its hook on the same graphics functions)")).unwrap_or_default();
        add(&mut f, "overlay-off", "problem", format!("Kiln could not draw in the game: it never saw the game's graphics device{who}; the in-game Mods page and Kiln's menus stay empty"),
            Some("another program that hooks the game's graphics (ReShade, an overlay, another loader's window) does this: start without it"));
    }
    if !st.clr_started && !st.clr_errors.is_empty() {
        // Use the latest boot's actual error, even if an older loader logged advice before it.
        let assembly = st.clr_errors.iter().find(|e| e.eq_ignore_ascii_case("clr: loading Kiln.Host.Entry.Init failed (0x8007013d)"));
        let fix = if assembly.is_some() {
            "Under Wine or Proton, a dbghelp.dll in the game folder may lack a function .NET needs. If present, update Kiln and check the clr lines in kiln.log."
        } else {
            "Check the clr and hostfxr lines in kiln.log and repair the Kiln runtime."
        };
        add(&mut f, "clr-failed", "problem",
            format!("Kiln's .NET host failed to start ({}). C# mods did not load and any kiln/state/mods.json from an earlier run is stale", quote(assembly.unwrap_or(&st.clr_errors[0]), &r)),
            Some(fix));
        if assembly.is_some() && st.clr_errors.iter().any(|e| e.starts_with("clr: OptiScaler is loaded as dbghelp.dll under Wine/Proton")) {
            add(&mut f, "optiscaler-dbghelp-wine", "problem",
                "Wine or Proton loaded dbghelp.dll from the game folder and .NET failed to start (0x8007013d).".into(), Some(fix));
        }
    }
    if let Some(words) = &st.world_writes_off {
        add(&mut f, "world-writes-off", "problem",
            format!("Kiln's own world write program did not start, so World.Write is off in this start ({}); mods that change entities through it do nothing", quote(words, &r)),
            Some("if world-programs-full is listed too, update Kiln (a newer one keeps a slot for this program) and the mods that register world programs"));
    }
    if !st.world_programs_refused.is_empty() {
        add(&mut f, "world-programs-full", "warning",
            format!("kiln.world's 64 program slots were full, so these programs were refused and the parts of their mods that use them do not run: {}",
                quote(&st.world_programs_refused.join(", "), &r)),
            Some("put several systems or event types into one program (docs: modding/limits.md); a player updates Kiln and the mods"));
    }
    let mut loaded = vec![];
    let mut errors_by_mod: std::collections::BTreeMap<String, (usize, String)> = Default::default();
    let mut other_errors = vec![];
    for l in &lines {
        if is_non_ntfs_line(l) {
            if !f.iter().any(|x| x.id == "non-ntfs-filesystem") {
                add(&mut f, "non-ntfs-filesystem", "problem", format!("filesystem lacks NTFS hard links or file-ID support: {}", quote(l, &r)),
                    Some("game-folder mod staging requires an NTFS drive (move the game off exFAT/FAT32 to NTFS, or update Kiln >= 0.2.0-dev.32.30 for non-NTFS C# directory scans)"));
            }
            if parse_line(l).is_some() {
                continue;
            }
        }
        if is_stale_mods_line(l) {
            if !f.iter().any(|x| x.id == "stale-mods-state") {
                add(&mut f, "stale-mods-state", "warning", format!("mods.json state is stale relative to the current boot: {}", quote(l, &r)),
                    Some("ignore mod statuses from an earlier bootId until Kiln starts cleanly on a matching bootId (or fix the .NET host failure first)"));
            }
            if parse_line(l).is_some() {
                continue;
            }
        }
        let Some(p) = parse_line(l) else {
            if let Some(m) = missing_member_in(l) {
                add(&mut f, "missing-member", "problem", format!("a mod uses {m}, which this Kiln runtime does not have"), Some(MISSING_FIX));
            }
            continue;
        };
        let m = p.message.as_str();
        // Older logs include rename advice. Do not repeat it or infer a failed start from installation alone.
        if m.starts_with("clr: OptiScaler is loaded as dbghelp.dll") || m.starts_with("ui: OptiScaler is installed as dbghelp.dll") {
            continue;
        }
        // "late: loading x (if the log ends here, the game ended while ...)" is no fault of its own: see below
        if !m.starts_with("late: loading ")
            && let Some(rule) = LINES.iter().find(|x| x.needles.iter().all(|n| m.contains(n)))
        {
            if f.iter().filter(|x| x.id == rule.id).count() < PER_ID {
                // the save's size is news below 90 % and a warning above it, as the line's own level says
                let level = if rule.id == "save-size" && p.level == 'W' { "warning" } else { rule.level };
                let quoted = super::text::cut(&redact(m.trim(), &r), LONG_QUOTE);
                add(&mut f, rule.id, level, format!("{}: {quoted}", rule.what), Some(rule.fix));
            }
            continue;
        }
        if m.contains("both default to Insert (VK_INSERT)") {
            if !f.iter().any(|x| x.id == "optiscaler-menu-key") {
                add(&mut f, "optiscaler-menu-key", "warning",
                    "Kiln's overlay and OptiScaler's menu both default to Insert (VK_INSERT), so opening the menu may toggle both or trap input".into(),
                    Some("rebind one hotkey (e.g. ShortcutKey=0x24 in OptiScaler.ini for Home, or Kiln > Keys) or disable one overlay (OverlayMenu=false in OptiScaler.ini or ui.overlay \"auto\")"));
            }
            continue;
        }
        if m.contains("KILN_NATIVE_INIT_UNSUPPORTED") {
            add(&mut f, "native-unsupported", "info", format!("a native mod declined this game build or side (status unsupported, not a crash): {}", quote(m, &r)),
                Some("check preceding log lines from that native mod for why it stood down (unsupported build, side, or missing symbol) and update the mod for this game build"));
            continue;
        }
        if m.contains("VK_SUBOPTIMAL_KHR") && (p.source == "service:kiln-ui.dll" || m.contains("swapchain") || m.contains("present")) {
            if m.contains("continues drawing") {
                add(&mut f, "vk-suboptimal", "info", "swapchain present returned VK_SUBOPTIMAL_KHR (common on Wine/Proton); Kiln keeps drawing the overlay".into(), None);
            } else {
                add(&mut f, "vk-suboptimal", "warning", format!("swapchain present returned VK_SUBOPTIMAL_KHR: {}", quote(m, &r)),
                    Some("update Kiln to 0.2.0-dev.32.30 or newer so sustained VK_SUBOPTIMAL_KHR on Wine/Proton keeps drawing the overlay"));
            }
            continue;
        }
        if (p.source == "host" || p.source == "kiln" || p.source.starts_with("mod:") || p.source.starts_with("service:"))
            && let Some(rest) = m.strip_prefix("mod ")
        {
            {
                let id = mod_id(m).unwrap_or("?");
                if rest.contains(" loaded in ") && p.level == 'I' {
                    loaded.push(id.to_string());
                    continue;
                }
                if let Some(why) = after(m, " not loaded: ") {
                    let nested = why.starts_with("dependency ");
                    let (fid, fix): (&'static str, &str) = if why.contains("needs a newer Kiln runtime") {
                        ("missing-member", MISSING_FIX)
                    } else if why.contains("apiVersion") || why.contains("mod API") || why.contains("needs Kiln API ") {
                        if nested {
                            ("api-version", "check the failed dependency's apiVersion with kiln_versions. Install a version of that dependency compatible with this Kiln")
                        } else {
                            ("api-version", "check apiVersion with kiln_versions. Stable Kiln 1.x accepts a bare 0.x floor up to the last 0.x mod API. Explicit ranges keep their bounds. Update Kiln for a newer API or choose a mod release compatible with this Kiln")
                        }
                    } else if why.contains("needs Kiln ") {
                        ("kiln-range", if nested {
                            "check the failed dependency's `kiln` range with kiln_versions. Choose a release of that dependency compatible with this Kiln"
                        } else {
                            "check the manifest's `kiln` range with kiln_versions. Choose compatible releases of Kiln and the mod"
                        })
                    } else if why.contains("unavailable") || why.contains("features") || why.contains("capabilit") {
                        ("capability-off", if nested {
                            "check the failed dependency's `features` with kiln_capabilities to see what this game build provides"
                        } else {
                            "a `features` entry of the manifest is off here: kiln_capabilities says why and what to do"
                        })
                    } else {
                        ("mod-refused", "the reason names the field or the dependency: fix the manifest, then `kiln deploy --reload`")
                    };
                    add(&mut f, fid, "problem", format!("mod {id} was not loaded: {}", quote(why, &r)), Some(fix));
                    continue;
                }
                if let Some(why) = after(m, " skipped: ") {
                    add(&mut f, "mod-skipped", "info", format!("mod {id} was skipped: {}", quote(why, &r)), None);
                    continue;
                }
                if m.contains(" disabled after ") && m.contains(" faults") {
                    add(&mut f, "mod-disabled", "problem", format!("mod {id} was disabled by the fault policy: {}", quote(after(m, " disabled after ").map(|x| x.split(';').next().unwrap_or(x)).unwrap_or(""), &r)),
                        Some("5 exceptions in 60 s disable a mod: fix the exception the `fault in` lines name, then `reload <id>` (kiln_reload)"));
                    continue;
                }
                if (m.contains(" fault in ") || m.contains(" threw in ")) && p.level != 'I' {
                    let what = after(m, " in ").unwrap_or(m);
                    add(&mut f, "mod-faulted", "warning", format!("mod {id} threw: {}", quote(what, &r)), Some("the exception is in the mod's own code: its type and message say where; a KilnUnavailableException means a capability is off (kiln_capabilities)"));
                    if let Some(c) = capability_in(m) {
                        add(&mut f, "capability-off", "problem", format!("capability {c} is off where mod {id} used it"), Some("ask `Capabilities.Is(name)` (or the service's Available) first and degrade; kiln_capabilities says why it is off"));
                    }
                    if let Some(mm) = missing_member_in(m) {
                        add(&mut f, "missing-member", "problem", format!("mod {id} uses {mm}, which this Kiln runtime does not have"), Some(MISSING_FIX));
                    }
                    continue;
                }
            }
        }
        if let Some(mm) = missing_member_in(m) {
            add(&mut f, "missing-member", "problem", format!("{} uses {mm}, which this Kiln runtime does not have", who(&p.source)), Some(MISSING_FIX));
            continue;
        }
        if let Some(c) = capability_in(m) && p.level != 'I' && p.level != 'D' {
            add(&mut f, "capability-off", "warning", format!("{}: capability {c} is off: {}", who(&p.source), quote(after(m, "available").unwrap_or(m).trim_start_matches([':', ' ']), &r)),
                Some("ask `Capabilities.Is(name)` first and degrade; kiln_capabilities says why it is off and the fix"));
            continue;
        }
        if let Some(h) = m.strip_prefix("hooks: ") {
            if p.level == 'W' && (h.contains("refused") || h.contains("rejected") || h.contains("cannot be opened")) {
                let fid = if h.contains("overlaps") { "hook-overlap" } else { "hook-refused" };
                add(&mut f, fid, "warning", format!("kiln.hooks: {}", quote(h, &r)), Some("another module's patch or a protected range is in the way, or the descriptor is wrong: kiln/state/hooks.json shows each target's links (api-hooks.md)"));
                continue;
            }
            if h.contains(" chained over ") && !h.contains(" 0 chained over") && !h.starts_with(|c: char| c.is_ascii_digit()) {
                add(&mut f, "hook-overlap", "info", format!("kiln.hooks: {}", quote(h, &r)), Some("another module hooked the same function first; Kiln's link runs after it. Usually fine; if the feature misbehaves, test without the other loader"));
                continue;
            }
        }
        if m.contains("hooked the function before Kiln did") || m.contains("another module patched the game code first") {
            add(&mut f, "hook-overlap", "warning", quote(m, &r), Some("another loader patched the same game code: try without it to see which one misbehaves"));
            continue;
        }
        if p.level == 'E' {
            if let Some(id) = p.source.strip_prefix("mod:") {
                let e = errors_by_mod.entry(id.to_string()).or_insert((0, String::new()));
                e.0 += 1;
                if e.1.is_empty() {
                    e.1 = quote(m, &r);
                }
            } else if other_errors.len() < 5 {
                other_errors.push(format!("[{}] {}", p.source, quote(m, &r)));
            }
        }
    }
    // Kiln names a late DLL before it loads it: a log that stops right there is a game that ended in that DLL's start
    if let Some(p) = lines.iter().rev().find_map(|l| parse_line(l))
        && let Some(rest) = p.message.strip_prefix("late: loading ")
        && let Some((path, _)) = rest.split_once(" (if the log ends here")
    {
        add(&mut f, "late-dll-ended-game", "problem", format!("the log ends while the late DLL {} was starting: the game ended there", quote(path, &r)),
            Some("take that DLL out of kiln/chain.ini's [late] list (or remove the mod that brought it) and start again; tell its author"));
    }
    for (id, (n, first)) in errors_by_mod {
        add(&mut f, "mod-errors", "warning", format!("mod {id} logged {n} error line(s); the first: {first}"), Some("`kiln logs --mod <id> --level E` (kiln_logs) shows them all"));
    }
    if !other_errors.is_empty() {
        add(&mut f, "errors", "warning", format!("other error lines: {}", other_errors.join(" | ")), None);
    }
    if !loaded.is_empty() {
        loaded.sort();
        loaded.dedup();
        let names = if loaded.len() > 12 { format!("{} and {} more", loaded[..12].join(", "), loaded.len() - 12) } else { loaded.join(", ") };
        add(&mut f, "mods-loaded", "info", format!("{} mod(s) loaded: {names}", loaded.len()), None);
    }
    // problems first
    let rank = |l: &str| match l {
        "problem" => 0,
        "warning" => 1,
        _ => 2,
    };
    f.sort_by_key(|x| (rank(x.level), x.id == "boot"));
    if let Some(i) = f.iter().position(|x| x.id == "boot") {
        let b = f.remove(i);
        f.insert(0, b);
    }
    let more = f.len().saturating_sub(MAX_FINDINGS);
    f.truncate(MAX_FINDINGS);
    Explained { findings: f, more, lines: lines.len(), kiln_lines }
}

const MISSING_FIX: &str = "the mod was built against a newer Kiln than the one running: update Kiln (the launcher's Runtime page), or build the mod against the MDK of the installed release; kiln_api <name> says which release added it";

fn who(source: &str) -> String {
    match source.strip_prefix("mod:") {
        Some(id) => format!("mod {id}"),
        None => source.to_string(),
    }
}

/// `Kiln.X.Y` from a missing-member line: the loader's "needs a newer Kiln runtime (it uses Kiln.X.Y, ...", or the
/// runtime's MissingMethodException / MissingFieldException / TypeLoadException text.
fn missing_member_in(m: &str) -> Option<String> {
    if let Some(rest) = after(m, "needs a newer Kiln runtime (it uses ") {
        return Some(rest.split([',', ')']).next().unwrap_or(rest).trim().to_string());
    }
    for key in ["MissingMethodException", "MissingFieldException", "MissingMemberException", "TypeLoadException"] {
        if let Some(rest) = after(m, key) {
            // Method not found: 'Void Kiln.Blocks.Define(System.String)'. / Could not load type 'Kiln.X' from assembly ...
            let q = rest.split('\'').nth(1).unwrap_or("");
            let head = q.split('(').next().unwrap_or(q);
            let name = head.rsplit(' ').next().unwrap_or(head);
            if name.starts_with("Kiln.") {
                return Some(name.to_string());
            }
            return Some(format!("a member ({key})"));
        }
    }
    None
}

/// The capability a line says is off: `x.y is not available`, `x.y is unavailable`, `KilnUnavailableException: x.y`.
fn capability_in(m: &str) -> Option<String> {
    for key in [" is not available", " is unavailable"] {
        if let Some(i) = m.find(key) {
            let name = m[..i].rsplit([' ', ':', '(', '\'']).next().unwrap_or("");
            if is_cap_name(name) {
                return Some(name.to_string());
            }
        }
    }
    None
}

fn is_cap_name(s: &str) -> bool {
    s.contains('.') && s.len() <= 96 && s.chars().all(|c| c.is_ascii_alphanumeric() || "._/-".contains(c)) && s.chars().next().is_some_and(|c| c.is_ascii_lowercase())
}

fn is_non_ntfs_line(s: &str) -> bool {
    s.contains("lacks NTFS hard links")
        || s.contains("exFAT and FAT32 lack hard links")
        || s.contains("FileIdUnsupported")
        || (s.contains("ERROR_INVALID_PARAMETER") && (s.contains("hard link") || s.contains("FileAttributeTagInfo")))
        || (s.contains("ModFileDirectory") && (s.contains("The parameter is incorrect") || s.contains("Incorrect function") || s.contains("not supported") || s.contains("GetFileInformationByHandleEx")))
        || (s.contains("mod file ") && s.contains("The parameter is incorrect"))
}

fn is_stale_mods_line(s: &str) -> bool {
    s.contains("mods.json")
        && (s.contains("stale")
            || s.contains("previous run")
            || s.contains(".NET host failed")
            || s.contains("from bootId")
            || s.contains("has no bootId")
            || (s.contains("bootId") && s.contains("!=")))
}

#[cfg(test)]
mod tests {
    use super::*;

    const LOG: &str = "\
[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.31.30 starting (pid 4242)
[I 10:00:00.001] [kiln] side: server
[I 10:00:00.002] [kiln] build c5c9fe50: verified
[I 10:00:00.100] [kiln] boot complete; handing control to the game
[I 10:00:01.000] [host] mod good-mod 1.0.0 loaded in 12.5 ms
[E 10:00:01.100] [host] mod new-mod not loaded: new-mod needs a newer Kiln runtime (it uses Kiln.ActionSpeed.SetDefault, which runtime 0.2.0-dev.31.29 doesn't have): update Kiln on the launcher's Runtime page
[E 10:00:01.200] [host] mod old-api not loaded: apiVersion 0.3 is not provided by this Kiln (mod API 0.2.28)
[E 10:00:01.300] [host] mod ranged not loaded: needs Kiln API ^0.2; this Kiln provides API 1.0.0
[W 10:00:02.000] [host] mod flaky fault in OnTick (1/5): KilnUnavailableException: combat.action_speed is not available: kiln.combat.speed is not loaded
[E 10:00:03.000] [host] mod flaky disabled after 5 faults in 60 s; `reload flaky` to try again
[W 10:00:04.000] [kiln] hooks: typed hook on game/Foo refused: another module patched it
[I 10:00:04.100] [kiln] hooks: [mod:x] FooTick chained over version.dll+0x1234
[E 10:00:05.000] [mod:good-mod] could not read C:\\Users\\Ivan\\Documents\\x.json for Ivan
";

    #[test]
    fn findings_name_the_problem_and_the_fix() {
        let e = explain(LOG);
        let ids: Vec<&str> = e.findings.iter().map(|f| f.id).collect();
        assert_eq!(ids[0], "boot", "{ids:?}");
        for want in ["missing-member", "api-version", "mod-faulted", "capability-off", "mod-disabled", "hook-refused", "hook-overlap", "mod-errors", "mods-loaded"] {
            assert!(ids.contains(&want), "{want} in {ids:?}");
        }
        // the loader's own refusal text ("needs Kiln API ...") is the apiVersion, not the `kiln` dependency
        let api: Vec<_> = e.findings.iter().filter(|f| f.id == "api-version").collect();
        assert!(api.iter().any(|f| f.text.contains("ranged")) && api.iter().any(|f| f.text.contains("old-api")), "{api:?}");
        assert!(!e.findings.iter().any(|f| f.id == "kiln-range"), "{:?}", e.findings);
        assert!(api[0].fix.as_deref().unwrap().contains("up to the last 0.x mod API"), "{api:?}");
        let mm = e.findings.iter().find(|f| f.id == "missing-member").unwrap();
        assert!(mm.text.contains("new-mod") && mm.fix.as_deref().unwrap().contains("update Kiln"), "{mm:?}");
        let cap = e.findings.iter().find(|f| f.id == "capability-off").unwrap();
        assert!(cap.text.contains("combat.action_speed"), "{cap:?}");
        // problems before warnings before infos (after the boot line)
        let first_info = e.findings.iter().skip(1).position(|f| f.level == "info").unwrap_or(usize::MAX);
        let last_problem = e.findings.iter().skip(1).rposition(|f| f.level == "problem").unwrap_or(0);
        assert!(last_problem < first_info);
    }

    #[test]
    fn explains_the_dependency_whose_api_was_rejected() {
        let log = "[E 10:00:01.300] [host] mod needs-caret not loaded: dependency caret * did not load (failed: needs Kiln API ^0.2; this Kiln provides API 1.0.0)\n\
                   [E 10:00:01.400] [host] mod core-pinned not loaded: needs Kiln ^0.2; this is Kiln 1.0.0\n";
        let e = explain(log);
        let dep = e.findings.iter().find(|f| f.text.contains("needs-caret")).unwrap();
        assert_eq!(dep.id, "api-version");
        assert!(dep.fix.as_deref().unwrap().contains("dependency"), "{dep:?}");
        assert!(e.findings.iter().any(|f| f.id == "kiln-range" && f.text.contains("core-pinned")));
    }

    #[test]
    fn explains_the_dependency_whose_core_or_feature_requirement_was_rejected() {
        for (reason, id) in [
            ("needs Kiln ^0.2; this is Kiln 1.0.0", "kiln-range"),
            ("needs feature tick, unavailable on this game build", "capability-off"),
        ] {
            let e = explain(&format!("[E 10:00:01.300] [host] mod client not loaded: dependency base * did not load (failed: {reason})"));
            let dep = e.findings.iter().find(|f| f.id == id).unwrap();
            assert!(dep.fix.as_deref().unwrap().contains("failed dependency"), "{dep:?}");
        }
    }

    #[test]
    fn quotes_are_short_and_redacted() {
        let e = explain(LOG);
        let all: String = e.findings.iter().map(|f| f.text.clone()).collect::<Vec<_>>().join("\n");
        assert!(!all.contains("Ivan"), "{all}");
        assert!(e.findings.iter().all(|f| f.text.chars().count() <= 400), "{all}");
        let big = format!("[E 10:00:00.000] [mod:m] {}\n", "x".repeat(5000));
        let e = explain(&big);
        assert!(e.findings.iter().all(|f| f.text.chars().count() < 300));
    }

    #[test]
    fn homes_in_every_form() {
        let h = homes_in(r"/home/alice/x C:\Users\Bob\y Z:\home\carol\z C:\\Users\\dave\\w");
        assert!(h.contains(&"/home/alice".to_string()), "{h:?}");
        assert!(h.contains(&r"C:\Users\Bob".to_string()), "{h:?}");
        assert!(h.contains(&"/home/carol".to_string()), "{h:?}");
        assert!(h.contains(&r"C:\Users\dave".to_string()), "{h:?}");
        let r = redactor_for(r"/home/alice/.steam C:\Users\Bob\AppData");
        assert!(!quote("open /home/alice/.steam/x failed", &r).contains("alice"));
        assert!(!quote(r"open C:\Users\Bob\AppData\x failed", &r).contains("Bob"));
    }

    #[test]
    fn not_a_kiln_log() {
        let e = explain("hello world\nnothing here");
        assert_eq!(e.findings[0].id, "not-kiln-log");
    }

    #[test]
    fn a_full_program_table_names_the_refused_programs_and_a_dead_world_write() {
        // kiln#364: the lines of a real start with 64 programs, and of one where Kiln's own write program got no slot
        let full = "\
[I 08:58:20.000] [kiln] Kiln 0.2.0-dev.33.22 starting (pid 77)
[E 08:58:26.142] [service:kiln-world.dll] managed program lab-mod/lab_fill_10 refused: the last 8 of kiln.world's 64 program slots stay for Kiln's own services
[E 08:58:26.327] [service:kiln-world.dll] program 'loot_magnet' refused: kiln.world holds 64 programs at most (all of Kiln's services and mods together); the last is kept for Kiln's own write program (World.Write)
[W 08:58:26.327] [emf:loot_magnet] register_program refused: kiln.world refused program loot_magnet
[I 08:58:36.551] [service:kiln-world.dll] program kiln_world_writes accepted (raw, flags 0x14, iterator 136 bytes)
";
        let e = explain(full);
        let f = e.findings.iter().find(|f| f.id == "world-programs-full").expect("the full table");
        assert_eq!(f.level, "warning");
        assert!(f.text.contains("lab-mod/lab_fill_10") && f.text.contains("loot_magnet"), "{f:?}");
        assert!(!e.findings.iter().any(|f| f.id == "world-writes-off"), "{:?}", e.findings);

        let off = explain("\
[I 08:58:20.000] [kiln] Kiln 0.2.0-dev.33.22 starting (pid 77)
[E 08:58:36.327] [service:kiln-world.dll] program 'kiln_world_writes' refused: kiln.world holds 64 programs at most (all of Kiln's services and mods together)
[E 08:58:36.327] [service:kiln-world.dll] tracked writes: program kiln_world_writes could not be made; World.Write is off
");
        let f = off.findings.iter().find(|f| f.id == "world-writes-off").expect("World.Write is off");
        assert_eq!(f.level, "problem");
        assert!(f.fix.is_some());
    }

    #[test]
    fn dbghelp_advice_requires_a_matching_failure_in_the_current_boot() {
        let old = "[E 10:00:00.100] [kiln] clr: OptiScaler is loaded as dbghelp.dll under Wine/Proton (0x8007013d)\n";
        let start = "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n";
        let note = "[I 11:00:00.100] [service:kiln-ui.dll] ui: OptiScaler is installed as dbghelp.dll under Wine/Proton\n";
        let failed = "[E 11:00:00.200] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)\n";
        let up = "[I 11:00:00.300] [kiln] clr: .NET up in 42 ms, Kiln.Host initialised in 15 ms\n";
        for text in [format!("{start}{note}"), format!("{old}{start}{failed}{up}"), format!("{old}{start}{failed}")] {
            assert!(!explain(&text).findings.iter().any(|x| x.id == "optiscaler-dbghelp-wine"), "{text}");
        }
        let unrelated = explain(&format!("{start}{note}{}", failed.replace("0x8007013d", "0x8007007e")));
        assert!(!unrelated.findings.iter().any(|x| x.fix.as_deref().unwrap_or("").contains("dbghelp.dll")));
        let e = explain(&format!("{start}{failed}"));
        let fix = e.findings.iter().find(|x| x.id == "clr-failed").unwrap().fix.as_deref().unwrap();
        assert!(fix.contains("dbghelp.dll") && fix.contains("update Kiln") && !fix.contains("move") && !fix.contains("rename"), "{fix}");
    }

    #[test]
    fn explains_3230_runtime_and_optiscaler_diagnostics() {
        let log = "\
[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.30 starting (pid 77)
[I 10:00:00.001] [kiln] side: client
[E 10:00:00.100] [kiln] clr: OptiScaler is loaded as dbghelp.dll under Wine/Proton, which breaks .NET host startup (0x8007013d); rename dbghelp.dll to dxgi.dll in the game folder and change WINEDLLOVERRIDES from dbghelp=n,b to dxgi=n,b
[E 10:00:00.101] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)
[W 10:00:00.200] [service:kiln-ui.dll] ui: OptiScaler is installed as dbghelp.dll under Wine/Proton, which breaks .NET host startup (error 0x8007013d); rename dbghelp.dll to dxgi.dll and change WINEDLLOVERRIDES from dbghelp=n,b to dxgi=n,b
[W 10:00:00.201] [service:kiln-ui.dll] ui: Kiln's overlay and OptiScaler's menu are both enabled and both default to Insert (VK_INSERT); opening the menu may trigger both or leave input captured by OptiScaler.
[W 10:00:00.300] [kiln] native mod acme-native 1.0.0: kiln_native_init returned KILN_NATIVE_INIT_UNSUPPORTED (2) on client build deadbeef1234; mod authors: log the reason via ctx->api->log
[I 10:00:00.400] [service:kiln-ui.dll] ui: present of swapchain 0x1234 returned 1000001003 (VK_SUBOPTIMAL_KHR); overlay continues drawing
[E 10:00:00.500] [kiln] D:\\Users\\Marek\\Enshrouded: game-folder mods cannot be used on exFAT (exFAT and FAT32 lack hard links, which Kiln needs to verify file ownership safely)
[W 10:00:00.600] [kiln] the .NET host failed at the last start (mods.json is from bootId bootold01)
[I 10:00:01.000] [kiln] boot complete; handing control to the game
";
        let e = explain(log);
        let ids: Vec<&str> = e.findings.iter().map(|f| f.id).collect();
        for want in ["boot", "clr-failed", "optiscaler-dbghelp-wine", "non-ntfs-filesystem", "optiscaler-menu-key", "stale-mods-state", "native-unsupported", "vk-suboptimal"] {
            assert!(ids.contains(&want), "missing {want} in {ids:?}");
        }
        assert_eq!(ids.iter().filter(|&&id| id == "optiscaler-dbghelp-wine").count(), 1, "{ids:?}");
        let dbghelp = e.findings.iter().find(|f| f.id == "optiscaler-dbghelp-wine").unwrap();
        assert_eq!(dbghelp.level, "problem");
        assert!(dbghelp.fix.as_deref().unwrap().contains("update Kiln"), "{dbghelp:?}");
        let clr = e.findings.iter().find(|f| f.id == "clr-failed").unwrap();
        assert_eq!(clr.level, "problem");
        assert!(clr.text.contains("0x8007013d") && clr.text.contains("mods.json"), "{clr:?}");
        assert!(!clr.text.contains("rename") && !clr.text.contains("OptiScaler"), "{clr:?}");
        let nat = e.findings.iter().find(|f| f.id == "native-unsupported").unwrap();
        assert_eq!(nat.level, "info");
        assert!(nat.text.contains("acme-native"), "{nat:?}");
        let vk = e.findings.iter().find(|f| f.id == "vk-suboptimal").unwrap();
        assert_eq!(vk.level, "info");
        assert!(vk.text.contains("keeps drawing"), "{vk:?}");
        let fs_err = e.findings.iter().find(|f| f.id == "non-ntfs-filesystem").unwrap();
        assert!(!fs_err.text.contains("Marek"), "path user must be redacted: {fs_err:?}");

        // Older runtime stopping on VK_SUBOPTIMAL_KHR gets a warning telling the user to update.
        let old_vk = explain("[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.29 starting (pid 8)\n[W 10:00:01.000] [service:kiln-ui.dll] ui: present returned VK_SUBOPTIMAL_KHR; pausing overlay\n");
        let vk_warn = old_vk.findings.iter().find(|f| f.id == "vk-suboptimal").unwrap();
        assert_eq!(vk_warn.level, "warning");
        assert!(vk_warn.fix.as_deref().unwrap().contains("0.2.0-dev.32.30"), "{vk_warn:?}");

        // Older runtime ModFileDirectory error on exFAT/FAT32 (ERROR_INVALID_PARAMETER) is detected and redacted.
        let legacy_exfat = explain("[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.29 starting (pid 9)\n[E 10:00:00.500] [host] package preflight failed: System.IO.IOException: mod file D:/Users/Marek/mods/foo: The parameter is incorrect.\n");
        let legacy_fs = legacy_exfat.findings.iter().find(|f| f.id == "non-ntfs-filesystem").unwrap();
        assert_eq!(legacy_fs.level, "problem");
        assert!(!legacy_fs.text.contains("Marek"), "forward-slash path user must be redacted: {legacy_fs:?}");
        assert!(!legacy_exfat.findings.iter().any(|f| f.id == "errors"), "handled non-ntfs line must not duplicate into errors: {:?}", legacy_exfat.findings);

        // Healthy mention of mods.json + bootId does not false-positive; mismatching bootId does.
        let healthy = explain("[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.30 starting (pid 10)\n[I 10:00:00.100] [kiln] mods.json bootId matches boot.json\n[I 10:00:00.200] [kiln] boot complete\n");
        assert!(!healthy.findings.iter().any(|f| f.id == "stale-mods-state"), "{:?}", healthy.findings);
        let mismatch = explain("[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.30 starting (pid 11)\nKiln mods (mods.json, 2026-12-09T00:00:00Z): stale from an earlier run (bootId aaa != last start's bbb); skipped.\n");
        assert!(mismatch.findings.iter().any(|f| f.id == "stale-mods-state"), "{:?}", mismatch.findings);
    }
}
