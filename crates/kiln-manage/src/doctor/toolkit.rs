//! The Embervale Toolkit next to the game ([`crate::engines::embervale_toolkit_in`]): another author's building and
//! creative mod, which nobody has tested together with Kiln. Kiln Doctor names it and says what it explains. It never
//! blocks a start for it (its own finding is Info, which the check before Play does not show) and never moves its
//! files.

use super::*;
use crate::engines::{embervale_toolkit_in, EmbervaleToolkit};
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

/// The sentences of the Doctor's finding and the support report's. Probable: the folder and the renamed files stay when
/// the toolkit is removed, so the DLL can be somebody else's.
pub(crate) fn text(t: &EmbervaleToolkit) -> String {
    let left = match &t.sign {
        Some(_) => format!(" If you have removed the toolkit, {} is from another mod.", t.file),
        None => String::new(),
    };
    format!("{}{left} Nobody has tested the toolkit together with Kiln.", here(t))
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

/// What Steam's check costs. No way to have both is promised: the finding stays away only with a clean copy next to the
/// game, and Kiln makes that copy only at a start with an EML or ShroudForge mod on (whose pass then builds the files
/// from the copy, without the toolkit's changes).
const AGAIN: &str = "Steam's check takes Tweaks and Creations out of these files. If you install them again in the toolkit, this \
     message can come back.";

/// The values [`note_game_data`] adds to the finding.
pub(super) const NOTE_ARGS: [&str; 4] = ["toolkit", "toolkitFile", "toolkitSign", "toolkitWriter"];

/// Adds to the game-data finding that the toolkit's Tweaks and Creations change these files. "The likely cause" only
/// while Kiln knows of no other writer; Kiln has no proof who wrote them. Before Play (`deadline`) every file is read
/// within the check's time, and when that runs out nothing is added: no statement rather than a guessed one. The
/// finding's fingerprint is the same with and without the note ([`quick::fingerprint`]).
pub(super) fn note_game_data(game: &Path, hash: bool, f: &mut DoctorFinding, deadline: Option<Instant>) {
    let reason = f.args.get("reason").map(String::as_str);
    // Steam's own files and Kiln's output, proven by their digests: nothing of the toolkit's is in them
    if matches!(reason, Some("staleBackupAfterVerify" | "mixed")) || deadline.is_some_and(|d| Instant::now() >= d) {
        return;
    }
    let mismatch = match reason {
        Some("verifyLoop") => f.args.get("mismatch").map(String::as_str),
        r => r,
    };
    // a file that is missing, or a finding that already names another loader, is not laid on the toolkit
    let may_be_it = matches!(mismatch, Some("size" | "different"));
    let (found, unread) = loader_read::within(deadline, || {
        let t = embervale_toolkit_in(game)?;
        Some((t, may_be_it && !another_writer(game, hash, f)))
    });
    let Some((t, alone)) = found else { return };
    if unread == Some(loader_read::Unread::OutOfTime) {
        return;
    }
    // (a DLL that could not be read may be another writer)
    let likely = alone && unread.is_none();
    let cause = if likely {
        "If you use its Tweaks or Creations, they are the likely cause, because they change these files. Kiln cannot tell who \
         wrote them. What helps: switch them off in the toolkit, or let Steam check the files."
    } else {
        "Its Tweaks and Creations can change these files too."
    };
    f.text = format!("{} {} {cause} {AGAIN}", f.text, here(&t));
    f.args.insert("toolkit".into(), if t.sign.is_some() { "probably" } else { "certain" }.into());
    f.args.insert("toolkitFile".into(), t.file);
    if let Some(sign) = t.sign {
        f.args.insert("toolkitSign".into(), sign);
    }
    f.args.insert("toolkitWriter".into(), if likely { "likely" } else { "also" }.into());
}

/// Whether Kiln knows of another writer of the data files: the profile's own data mods, ShroudForge (its marks, its own
/// loader, Kiln's hosted one, its last pass), kiln-eml's output, or another loader that writes them itself.
fn another_writer(game: &Path, hash: bool, f: &DoctorFinding) -> bool {
    let live = f.args.get("file").zip(f.args.get("size").and_then(|s| s.parse().ok()));
    // (`mods`: the profile's switched-on EML and ShroudForge mods, which Kiln's own loaders write these files for)
    f.args.contains_key("mods")
        || f.args.contains_key("staleBackupLoaders")
        || live.is_some_and(|(file, size)| mixed::kiln_eml_wrote(game, file, size))
        || mixed::kiln_eml_pass_end(game, hash).is_some()
        || crate::sf_startup::applied(game).is_some()
        || mixed::has_shroudforge_data_ownership(game)
        || data_loader_beside(game)
}
