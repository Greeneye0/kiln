//! What the launcher learned about a host, kept per server on this PC (`<server>/host.json`), so the next change starts
//! the way the last one ended (32.18, a G-Portal server):
//! - **Direct uploads**: the host refused a file under its temporary `.kiln-up-` name (STOR, or the RNTO into place),
//!   and that file then went up under its own name. From then on every file of this server does (as FileZilla
//!   uploads: no temporary names). The journal still puts every step back when a later one fails. Learned only when
//!   that upload under the file's own name worked: a file the host refuses under both names, or a move into place
//!   that failed because another file had just appeared there, teaches nothing. **Learned again after a launcher
//!   update**: what an older launcher learned is not used (`learnedBy`), so the first change after an update offers
//!   temporary names again; a host that still refuses them costs one refused upload, which falls back at once as the
//!   first time, and a host that stopped refusing them gets staged uploads again.
//! - **Pace**: the gap the session kept between data connections after the host let one fail ([`Session::pace`]); the
//!   next session starts at half of it (and is patient from the start), so a host that stopped limiting is soon full
//!   speed again. Learned only from a session whose data connections went through at some point: one whose passive
//!   ports never answered (blocked: no limit) only halves what was kept.

use super::mirror::Layout;
use super::transport::{Session, PACE_MIN};
use crate::Result;
use serde::{Deserialize, Serialize};
use std::time::Duration;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Quirks {
    /// Upload under the final names (the host refused a temporary one, and the file's own name worked).
    #[serde(default)]
    pub direct_upload: bool,
    /// The file that taught it (for the log and the plan's note).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub refused: Option<String>,
    /// The launcher version that learned `direct_upload` (another version learns it again).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub learned_by: Option<String>,
    /// The gap between data connections the last session ended with, in milliseconds.
    #[serde(default)]
    pub pace_ms: u64,
    /// Kiln's files on the server were looked at once for what a broken upload left (super::mend) and are whole.
    #[serde(default)]
    pub whole: bool,
    /// This change: files whose temporary name the host refused (they, and every file after the first, go up under
    /// their own names). Never written.
    #[serde(skip)]
    refusing: Vec<String>,
}

impl Quirks {
    fn file(layout: &Layout) -> std::path::PathBuf {
        layout.root.join("host.json")
    }

    /// What is known about the server (nothing yet: the defaults). Direct uploads an older or newer launcher learned
    /// are not used: this one tries temporary names again.
    pub fn load(layout: &Layout) -> Quirks {
        let mut q = crate::util::read_json::<Quirks>(&Self::file(layout)).ok().flatten().unwrap_or_default();
        if q.learned_by.as_deref() != Some(crate::version()) {
            q.direct_upload = false;
            q.refused = None;
            q.learned_by = None;
        }
        q
    }

    pub fn save(&self, layout: &Layout) -> Result<()> {
        crate::util::write_json_atomic(&Self::file(layout), self)
    }

    /// The pace a new session starts with: half the last one's, none below [`PACE_MIN`].
    pub fn start_pace(&self) -> Duration {
        let half = Duration::from_millis(self.pace_ms / 2);
        if half < PACE_MIN { Duration::ZERO } else { half }
    }

    /// Starts `s` at the remembered pace.
    pub fn apply(&self, s: &mut Session) {
        s.set_pace(self.start_pace());
    }

    /// Whether this change uploads a file under its own name rather than a temporary one: on a host known to refuse
    /// temporary names, and after the host refused one in this change.
    pub fn goes_direct(&self) -> bool {
        self.direct_upload || !self.refusing.is_empty()
    }

    /// The host refused `file` under its temporary name: it and every later file of this change go up under their
    /// own names. Nothing is remembered yet ([`Self::stored_direct`]).
    pub fn refused_temp(&mut self, file: &str) {
        if !self.refusing.iter().any(|f| f == file) {
            self.refusing.push(file.to_string());
        }
    }

    /// `file` went up under its own name. When the host had refused its temporary name in this change, the server is
    /// remembered as one that refuses them.
    pub fn stored_direct(&mut self, file: &str) {
        if !self.direct_upload && self.refusing.iter().any(|f| f == file) {
            self.direct_upload = true;
            self.refused = Some(file.to_string());
            self.learned_by = Some(crate::version().to_string());
        }
    }

    /// Keeps what `s` ended with (written when it changed; a failure to write it changes nothing on the server). A
    /// session none of whose data connections went through learned no pace: what was kept halves, as after a calm one.
    pub fn keep(&mut self, layout: &Layout, s: &Session, before: &Quirks) {
        self.pace_ms = if s.data_worked() { s.pace().as_millis() as u64 } else { self.start_pace().as_millis() as u64 };
        let mut now = self.clone();
        now.refusing.clear();
        if now != *before {
            let _ = now.save(layout);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_remembered_pace_halves_at_each_new_session_and_goes_below_the_minimum_to_none() {
        let q = Quirks { pace_ms: 4000, ..Default::default() };
        assert_eq!(q.start_pace(), Duration::from_secs(2));
        assert_eq!(Quirks { pace_ms: 999, ..Default::default() }.start_pace(), Duration::ZERO);
        assert_eq!(Quirks::default().start_pace(), Duration::ZERO);
        let mut r = Quirks::default();
        r.refused_temp("kiln/a.txt");
        r.refused_temp("kiln/b.txt");
        assert!(r.goes_direct() && !r.direct_upload, "refused, not learned yet");
        // a file whose temporary name was not refused teaches nothing; the refused one, up under its own name, does
        r.stored_direct("kiln/c.txt");
        assert!(!r.direct_upload);
        r.stored_direct("kiln/b.txt");
        assert!(r.direct_upload);
        assert_eq!((r.refused.as_deref(), r.learned_by.as_deref()), (Some("kiln/b.txt"), Some(crate::version())));
    }

    #[test]
    fn direct_uploads_another_launcher_version_learned_are_learned_again() {
        let d = std::env::temp_dir().join(format!("km-quirks-relearn-{}", std::process::id()));
        let layout = Layout::new(d.clone());
        std::fs::create_dir_all(&d).unwrap();
        let file = d.join("host.json");
        // learned by this launcher: used
        std::fs::write(&file, serde_json::json!({ "directUpload": true, "refused": "kiln/a.txt", "learnedBy": crate::version(), "paceMs": 2000 }).to_string()).unwrap();
        assert!(Quirks::load(&layout).direct_upload);
        // by an older one, or by the first 32.18 builds (no version): temporary names are tried again; the pace stays
        for old in [serde_json::json!({ "directUpload": true, "refused": "kiln/a.txt", "learnedBy": "0.2.0-dev.32.17", "paceMs": 2000 }),
                    serde_json::json!({ "directUpload": true, "refused": "kiln/a.txt", "paceMs": 2000 })] {
            std::fs::write(&file, old.to_string()).unwrap();
            let q = Quirks::load(&layout);
            assert!(!q.direct_upload && !q.goes_direct() && q.refused.is_none(), "{old}");
            assert_eq!(q.pace_ms, 2000);
        }
        let _ = std::fs::remove_dir_all(&d);
    }
}
