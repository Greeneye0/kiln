// SPDX-License-Identifier: MIT
//! What a program's stamp is: the version of this tree, by the rule of build_version.rs.
#[path = "../../kiln-manage/build_version.rs"]
mod build_version;

use build_version::stamp;

const CURRENT: &str = "# Builds\n\n**Current:** Kiln 0.2.0-dev.33.33, mod API 0.2.78\n";

fn read(rel: &str) -> String {
    let p = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").join(rel);
    std::fs::read_to_string(&p).unwrap_or_else(|e| panic!("{}: {e}", p.display()))
}

#[test]
fn a_program_says_this_trees_version() {
    let want = stamp(&read("VERSION"), &read("agent/skills/kiln-modding/references/versions.md"), env!("CARGO_PKG_VERSION"));
    assert_eq!(kiln_stamp::version!(), want);
    assert!(!want.is_empty());
}

#[test]
fn a_release_says_its_own_version() {
    for (version, crate_version) in [
        ("0.2.0-dev.33.33", "0.2.0-dev"), ("0.2.0-dev.33.33.1", "0.2.0-dev"), ("0.2.0", "0.2.0-dev"),
        ("1.0.0-beta.1", "1.0.0-dev"), ("1.0.0", "1.0.0-dev"),
    ] {
        assert_eq!(stamp(&format!("{version}\n"), CURRENT, crate_version), version);
        assert_eq!(stamp(version, "", crate_version), version, "a release never needs versions.md");
    }
}

#[test]
fn a_committed_tree_says_the_current_release_and_local() {
    assert_eq!(stamp("0.2.0-dev\n", CURRENT, "0.2.0-dev"), "0.2.0-dev.33.33.local");
    // another X.Y.Z is current: the working version as it is
    assert_eq!(stamp("1.0.0-dev\n", CURRENT, "1.0.0-dev"), "1.0.0-dev");
    // 1.0's betas: the tree's working version follows the beta that is current
    assert_eq!(stamp("1.0.0-dev\n", "**Current:** Kiln 1.0.0-beta.1, mod API 1.0.0\n", "1.0.0-dev"), "1.0.0-beta.1.local");
}

#[test]
fn a_version_file_that_is_not_the_crates_is_not_used() {
    for version in ["", "\n", "0.3.0-dev", "0.3.0", "not a version", "0.2.0-dev x"] {
        assert_eq!(stamp(version, CURRENT, "0.2.0-dev"), "0.2.0-dev", "VERSION {version:?}");
    }
}
