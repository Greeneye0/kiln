// SPDX-License-Identifier: MIT
// What a build of this tree calls itself: one rule, included (`#[path]`) by crates/kiln-stamp, which puts it into each
// program, by src/buildinfo.rs and by tests/contracts.rs, which runs it on the cases of
// tools/release/testdata/effective-version.json (the same table checks tools/release/version.sh build,
// native/cmake/kiln_version.cmake and managed/KilnVersion.props: tools/release/test_version.py).
//
// A release export's VERSION is the release's own (0.2.0-dev.32.37, 0.2.0) and stays as it is. A tree's committed VERSION is
// the working version (0.2.0-dev: a pre-release whose last identifier is not a number), which sorts below every release, so
// a mod's `kiln: ">=0.2.0-dev.32.36"` read as too new for a local build of 32.37's code. There the build is the tree's
// current release, from the "**Current:** Kiln 0.2.0-dev.32.37, ..." line of versions.md, plus ".local":
// 0.2.0-dev.32.37.local, which semver puts above 0.2.0-dev.32.37 and below 0.2.0-dev.32.38. The line names VERSION's own
// stable release (1.0.0 with VERSION 1.0.0-dev): the next patch's working version, 1.0.1-dev, above 1.0.0. No such line, or
// another X.Y.Z than VERSION's (after a stable release and the raise): VERSION as it is.
#![allow(dead_code)]

fn ident(s: &str) -> bool {
    !s.is_empty() && s.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-')
}

/// `X.Y.Z-<identifiers>`: (X.Y.Z, the identifiers), no build metadata, every part well formed.
fn split_pre(v: &str) -> Option<(&str, Vec<&str>)> {
    let (core, pre) = v.split_once('-')?;
    let nums: Vec<&str> = core.split('.').collect();
    let number = |n: &&str| !n.is_empty() && n.bytes().all(|c| c.is_ascii_digit());
    (nums.len() == 3 && nums.iter().all(number)).then_some(())?;
    let ids: Vec<&str> = pre.split('.').collect();
    ids.iter().all(|i| ident(i)).then_some((core, ids))
}

/// The working version: a pre-release whose last identifier is not all digits (0.2.0-dev).
pub fn is_working(v: &str) -> bool {
    split_pre(v).is_some_and(|(_, ids)| ids.last().is_some_and(|l| !l.bytes().all(|c| c.is_ascii_digit())))
}

/// The version `versions.md` calls current: the token after the first line's "**Current:** Kiln " (letters, digits and . + -).
pub fn current_release(versions_page: &str) -> Option<&str> {
    let rest = versions_page.lines().find_map(|l| l.strip_prefix("**Current:** Kiln "))?;
    let end = rest.bytes().position(|c| !(c.is_ascii_alphanumeric() || matches!(c, b'.' | b'+' | b'-'))).unwrap_or(rest.len());
    Some(&rest[..end])
}

/// VERSION's text and versions.md's text -> the version the build stamps.
pub fn effective(version_file: &str, versions_page: &str) -> String {
    resolve(version_file, versions_page).0
}

/// Why a working version stays as it is, when that is a mistake: versions.md has no "**Current:** Kiln <release>" line, or
/// one that is not a semantic version, or one of VERSION's X.Y.Z that is not a numbered release. (Another X.Y.Z is the state
/// after a stable release until the line is updated: no warning.) The same words as tools/release/version.sh build.
pub fn warning(version_file: &str, versions_page: &str) -> Option<String> {
    resolve(version_file, versions_page).1
}

/// What a program carries: [`effective`], when VERSION is the crates' own X.Y.Z (the workspace's version mirrors it).
/// `crate_version` otherwise: no VERSION file, no version in it, or another X.Y.Z.
pub fn stamp(version_file: &str, versions_page: &str, crate_version: &str) -> String {
    let base = |v: &str| v.split(['-', '+']).next().unwrap_or("").to_owned();
    let v = effective(version_file, versions_page);
    let own = version_file.lines().next().unwrap_or("").trim();
    if !v.is_empty() && !v.contains(char::is_whitespace) && base(own) == base(crate_version) { v } else { crate_version.to_owned() }
}

fn resolve(version_file: &str, versions_page: &str) -> (String, Option<String>) {
    let v = version_file.lines().next().unwrap_or("").trim();
    if !is_working(v) {
        return (v.to_string(), None);
    }
    let base = v.split('-').next().unwrap_or("");
    let cur = current_release(versions_page);
    let numbered = |ids: &[&str]| ids.last().is_some_and(|l| l.bytes().all(|c| c.is_ascii_digit()));
    match cur.map(|c| (c, semver_core(c))) {
        Some((c, Some((core, ids)))) if core == base && numbered(&ids) => (format!("{c}.local"), None),
        // the stable release is out (or this very commit is it): on the way to the next patch
        Some((c, Some((_, ids)))) if c == base && ids.is_empty() => match base.rsplit_once('.').and_then(|(xy, z)| Some((xy, z.parse::<u64>().ok()?))) {
            Some((xy, z)) => (format!("{xy}.{}-dev", z + 1), None),
            None => (v.to_string(), None),
        },
        Some((_, Some((core, _)))) if core != base => (v.to_string(), None),
        _ => (v.to_string(), Some(format!(
            "agent/skills/kiln-modding/references/versions.md has no usable \"**Current:** Kiln <release>\" line (found '{}'): \
             this build says {v}, which sorts below every numbered {base} pre-release (docs/kiln/launcher/releasing.md)",
            cur.filter(|c| !c.is_empty()).unwrap_or("nothing")))),
    }
}

/// `X.Y.Z` or `X.Y.Z-<identifiers>` (no build metadata): (X.Y.Z, the identifiers, empty for a release).
fn semver_core(v: &str) -> Option<(&str, Vec<&str>)> {
    if v.contains('-') {
        return split_pre(v);
    }
    let number = |n: &str| !n.is_empty() && n.bytes().all(|c| c.is_ascii_digit());
    (v.split('.').count() == 3 && v.split('.').all(number)).then(|| (v, Vec::new()))
}
