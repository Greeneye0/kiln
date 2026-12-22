//! The Embervale Toolkit next to the game ([`crate::engines::embervale_toolkit_in`]): another author's building and
//! creative mod, which nobody has tested together with Kiln. Kiln Doctor names it and says what it explains. It never
//! blocks a start for it (its own finding is Info, which the check before Play does not show) and never moves its
//! files.

use super::*;
use crate::engines::{embervale_toolkit_by, embervale_toolkit_in, EmbervaleToolkit};
use std::time::Instant;

/// That it is there, certain and probable told apart.
fn here(t: &EmbervaleToolkit) -> String {
    match &t.sign {
        None => format!("The Embervale Toolkit is in the game folder ({}).", t.file),
        Some(sign) => format!(
            "The Embervale Toolkit is probably in the game folder: Kiln does not know {}, and {sign} is next to it.",
            t.file
        ),
    }
}

/// The sentences of the Doctor's finding and the support report's.
pub(crate) fn text(t: &EmbervaleToolkit) -> String {
    format!("{} Nobody has tested it together with Kiln.", here(t))
}

pub(super) fn check(game: &Path) -> Option<DoctorFinding> {
    let t = embervale_toolkit_in(game)?;
    let mut args = BTreeMap::from([("file".to_string(), t.file.clone())]);
    if let Some(sign) = &t.sign {
        args.insert("reason".into(), "probably".into());
        args.insert("sign".into(), sign.clone());
    }
    Some(DoctorFinding {
        id: "embervale-toolkit".into(),
        check: Check::EmbervaleToolkit,
        level: Level::Info,
        title: if t.sign.is_some() { "The Embervale Toolkit is probably installed." } else { "The Embervale Toolkit is installed." }.into(),
        text: text(&t),
        args,
        fix: None,
        fingerprint: None,
    })
}

/// Adds to the game-data finding that the toolkit's Tweaks and Creations change these files. "The likely cause" only
/// while Kiln knows of no other writer; Kiln has no proof who wrote them. Before Play (`deadline`) every DLL is read
/// within the check's time, and when that runs out nothing is added: no statement rather than a guessed one.
pub(super) fn note_game_data(game: &Path, hash: bool, f: &mut DoctorFinding, deadline: Option<Instant>) {
    let reason = f.args.get("reason").map(String::as_str);
    // the live files are Steam's there: only an old backup is wrong
    if reason == Some("staleBackupAfterVerify") {
        return;
    }
    let mismatch = match reason {
        Some("verifyLoop") => f.args.get("mismatch").map(String::as_str),
        r => r,
    };
    // a file that is missing, or a finding that already names another loader, is not laid on the toolkit
    let may_be_it = matches!(mismatch, Some("size" | "different"));
    let Some(t) = present(game, deadline) else { return };
    let likely = may_be_it && match another_writer(game, hash, f, deadline) {
        Some(other) => !other,
        None => return,
    };
    let cause = if likely {
        "Its Tweaks and Creations change these files, so they are the likely cause, though Kiln cannot tell who wrote them. \
         What helps: switch them off in the toolkit, or let Steam check the files and then install them again in the toolkit."
    } else {
        "Its Tweaks and Creations change these files too. Steam's check removes their changes as well: if you use them, \
         install them again in the toolkit afterwards."
    };
    f.text = format!("{} {} {cause}", f.text, here(&t));
    f.args.insert("toolkit".into(), if t.sign.is_some() { "probably" } else { "certain" }.into());
    f.args.insert("toolkitFile".into(), t.file);
    if let Some(sign) = t.sign {
        f.args.insert("toolkitSign".into(), sign);
    }
    f.args.insert("toolkitWriter".into(), if likely { "likely" } else { "also" }.into());
}

/// [`embervale_toolkit_in`], before Play within the check's time.
fn present(game: &Path, deadline: Option<Instant>) -> Option<EmbervaleToolkit> {
    let Some(deadline) = deadline else { return embervale_toolkit_in(game) };
    if Instant::now() >= deadline {
        return None;
    }
    embervale_toolkit_by(game, |path| loader_read::loader_class(path, Some(deadline))).ok().flatten()
}

/// Whether Kiln knows of another writer of the data files: the profile's own data mods, ShroudForge's marks, kiln-eml's
/// last pass, or a loader that writes them itself. None: the check before Play ran out of time first.
fn another_writer(game: &Path, hash: bool, f: &DoctorFinding, deadline: Option<Instant>) -> Option<bool> {
    // (`mods`: the profile's switched-on EML and ShroudForge mods, which Kiln's own loaders write these files for)
    if f.args.contains_key("mods") || mixed::has_shroudforge_data_marks(game) {
        return Some(true);
    }
    let Some(deadline) = deadline else {
        return Some(
            mixed::kiln_eml_pass_end(game, hash).is_some() || data_loader_beside(game) || mixed::has_shroudforge_data_ownership(game),
        );
    };
    if Instant::now() >= deadline {
        return None;
    }
    // not `has_shroudforge_data_ownership` here: it reads every loader DLL, however long that takes
    if mixed::kiln_eml_pass_end(game, hash).is_some() || shroudforge_dropins(game) {
        return Some(true);
    }
    data_loader_beside_by(game, deadline)
}

/// Kiln hosts ShroudForge for the drop-in mods in the game folder, as far as the profile and those mods' files say.
fn shroudforge_dropins(game: &Path) -> bool {
    quick::small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE)
        .filter(|p| p.format == 1)
        .is_some_and(|p| crate::own_loaders::ProfileView::of_file(&p).dropins_shroudforge)
        && crate::sf_paths::adapter_hosts_dropins(game)
}
