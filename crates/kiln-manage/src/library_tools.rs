// SPDX-License-Identifier: MIT
//! Offline library discovery, compatibility, contract export and Gate migration.
//! No assembly execution, network, target grants or profile changes.
use crate::community_libraries::{self, FIXTURE_API, GAME_FUNCTION_API, LOCAL_API, Member, Target};
use crate::manifest::{self, KILN_MANIFEST, KilnManifest, RunSide};
use crate::resolver::{self, Candidate, Environment, ModState, Rejection};
use crate::semver::{ApiRequirement, SemVersion};
use crate::{Error, Result, jsonc, mod_package};
use serde::Serialize;
use serde_json::json;
use std::collections::BTreeMap;
use std::path::Path;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Artifact {
    pub id: String,
    pub version: Option<String>,
    pub gate: Option<u8>,
    pub source: &'static str,
    pub provides: BTreeMap<String, Member>,
    pub uses: BTreeMap<String, Member>,
    #[serde(skip)]
    package: Option<KilnManifest>,
}

#[cfg(feature = "zip")]
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReferencePin {
    pub owner: String,
    pub version: String,
    pub members: usize,
    pub archive_sha256: String,
    pub reference_sha256: String,
}

/// Extract only the portable public projection from a verified local package. Serialize
/// fields in KilnLibraryKeys order, validate through the reference reader, then publish
/// without replacing any existing file. A pin never implies a dependency or a grant.
#[cfg(feature = "zip")]
pub fn add_reference(input: &Path, output: &Path, expected: Option<&str>) -> Result<ReferencePin> {
    #[derive(Serialize)]
    struct Reference<'a> {
        format: u32, binding: u32, owner: &'a str, members: Vec<Row<'a>>,
    }
    #[derive(Serialize)]
    struct Row<'a> {
        version: &'a str, sha256: &'a str, shape: serde_json::Value,
    }
    if !output.extension().is_some_and(|e| e.eq_ignore_ascii_case("json")) {
        return Err(Error::invalid("Select a new JSON file for the consumer reference."));
    }
    let parent = output.parent().filter(|p| !p.as_os_str().is_empty()).unwrap_or(Path::new("."));
    // Keep the provider implementation out of the consumer tree, including during a concurrent build.
    let source = crate::library::TempDir::create_new(std::env::temp_dir().join(format!("kiln-provider-{}",
        crate::hash::hex(&crate::util::random_bytes::<16>()?))))?;
    let (pin, m) = crate::community_offers::snapshot(input, &source.path().join("provider.kiln"))?;
    if expected.is_some_and(|hash| hash != pin.sha256) {
        return Err(Error::new(crate::ErrorCode::HashMismatch, "The selected package does not match the supplied SHA-256."));
    }
    let libraries = m.libraries.as_ref().filter(|l| !l.provides.is_empty())
        .ok_or_else(|| Error::invalid("This package has no public library members."))?;
    let mut reference = Reference { format: 1, binding: libraries.binding, owner: &m.id, members: Vec::new() };
    for member in libraries.provides.values() {
        reference.members.push(Row {
            version: member.version.as_deref().ok_or_else(|| Error::invalid("Missing provider version."))?,
            sha256: &member.fingerprint, shape: serde_json::from_str(&member.canonical)?,
        });
    }
    // Utf8JsonWriter escapes '+' in a member version's optional build metadata.
    let mut bytes = serde_json::to_string_pretty(&reference)?.replace('+', "\\u002B").into_bytes();
    bytes.push(b'\n');
    let stage = crate::library::TempDir::create_new(parent.join(format!(".kiln-reference-{}",
        crate::hash::hex(&crate::util::random_bytes::<16>()?))))?;
    let file = stage.path().join("contract.json");
    std::fs::write(&file, &bytes)?;
    let check = inspect(&file)?;
    if check.id != m.id || check.provides != libraries.provides {
        return Err(Error::invalid("The public reference does not round trip."));
    }
    if !crate::util::rename_no_replace(&file, output)? {
        return Err(Error::new(crate::ErrorCode::Conflict, "The reference file already exists. Select a new path and compare with library diff."));
    }
    Ok(ReferencePin { owner: m.id, version: m.version, members: libraries.provides.len(),
        archive_sha256: pin.sha256, reference_sha256: crate::hash::sha256_hex(&bytes) })
}

fn is_package(path: &Path) -> bool {
    path.is_file() && path.extension().is_some_and(|ext| ext.eq_ignore_ascii_case(mod_package::EXTENSION))
}

fn manifest_text(path: &Path) -> Result<String> {
    if path.is_dir() { return manifest::read_text(&path.join(KILN_MANIFEST)); }
    if !is_package(path) { return manifest::read_text(path); }
    use std::io::Read;
    let mut text = None;
    mod_package::visit_files(path, &|name| name == KILN_MANIFEST, |_, entry| {
        let mut bytes = Vec::new();
        entry.take((4 << 20) + 1).read_to_end(&mut bytes)?;
        if bytes.len() > 4 << 20 { return Err(Error::invalid(".kiln kiln.mod.json is larger than 4 MiB")); }
        text = Some(manifest::decode_text(&bytes));
        Ok(())
    })?;
    text.ok_or_else(|| Error::invalid("Expected a single root kiln.mod.json in the package"))
}

/// Code files and private mappings never enter the output. A thin manifest is useful for a
/// contract diff, but cannot establish that installed bytes match its claims.
pub fn inspect(path: &Path) -> Result<Artifact> {
    // The manifest call below still checks the complete archive and its inventory.
    let text = if is_package(path) {
        let bytes = mod_package::small_entry(path, KILN_MANIFEST, 4 << 20)
            .ok_or_else(|| Error::invalid("Expected a root kiln.mod.json of at most 4 MiB in the package"))?;
        manifest::decode_text(&bytes)
    } else { manifest_text(path)? };
    let (m, source) = if path.is_dir() {
        (manifest::read_kiln(path)?, "folder")
    } else if is_package(path) {
        (mod_package::manifest(path)?, "package")
    } else {
        let doc = jsonc::parse_tree(&text).map_err(|e| Error::invalid(e.to_string()))?;
        if doc.get("owner").is_some() && doc.get("members").is_some() {
            let (id, provides) = community_libraries::reference(&doc)?;
            return Ok(Artifact { id, version: None, gate: None, source: "reference", provides,
                uses: BTreeMap::new(), package: None });
        }
        (manifest::parse_kiln(&text)?, "manifest")
    };
    if manifest::parse_kiln(&text)? != m {
        return Err(Error::invalid("Library inputs changed during inspection. Retry with stable packages."));
    }
    let provides = m.libraries.as_ref().map(|l| l.provides.clone()).unwrap_or_default();
    let uses = m.libraries.as_ref().map(|l| l.uses.clone()).unwrap_or_default();
    Ok(Artifact {
        id: m.id.clone(), version: Some(m.version.clone()), gate: Some(manifest::gate_generation(&text)?),
        source, provides, uses, package: Some(m),
    })
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Compatibility {
    pub owner: String,
    pub added: Vec<String>,
    pub breaking: Vec<String>,
    pub changed_versions: Vec<String>,
    pub changed_imports: Vec<String>,
    pub gate_changed: bool,
    pub review: &'static str,
}

pub fn diff(old: &Artifact, next: &Artifact) -> Result<Compatibility> {
    if old.id != next.id { return Err(Error::invalid("Compare two versions of the same library owner")); }
    let mut result = Compatibility {
        owner: old.id.clone(), added: vec![], breaking: vec![], changed_versions: vec![], changed_imports: vec![],
        gate_changed: old.gate.zip(next.gate).is_some_and(|(a, b)| a != b),
        review: "Verify units, behavior and consumer version ranges separately. A shape comparison cannot prove semantics.",
    };
    for (id, prior) in &old.provides {
        match next.provides.get(id) {
            Some(new) if new.canonical == prior.canonical && new.fingerprint == prior.fingerprint => {
                if new.version != prior.version { result.changed_versions.push(id.clone()); }
            }
            _ => result.breaking.push(id.clone()),
        }
    }
    result.added.extend(next.provides.keys().filter(|id| !old.provides.contains_key(*id)).cloned());
    result.changed_imports.extend(old.uses.keys().chain(next.uses.keys())
        .filter(|id| old.uses.get(*id) != next.uses.get(*id)).cloned());
    result.changed_imports.sort();
    result.changed_imports.dedup();
    Ok(result)
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Preview {
    pub status: &'static str,
    pub can_switch: bool,
    pub order: Vec<String>,
    pub rejected: Vec<Rejection>,
    pub optional: Vec<String>,
    pub remedy: &'static str,
}

/// A hypothetical format-1 target is only a model for checking static edges. This call cannot
/// grant activation even when all contracts agree. Reference-only inputs are never providers.
pub fn preview(artifacts: &[Artifact], side: RunSide, hosting: bool) -> Result<Preview> {
    let candidates = artifacts.iter().enumerate().filter_map(|(i, a)| a.package.clone().map(|m| Candidate {
        dir: format!("input-{}", i + 1), manifest: Some(m), error: None,
    })).collect::<Vec<_>>();
    let target = Target::offline(candidates.iter().filter_map(|c| c.manifest.as_ref()));
    let env = Environment {
        kiln: crate::version().into(), api: target.api.clone(), side, hosting, loaded: vec![], unavailable_features: vec![],
    };
    let resolution = resolver::resolve_process(&candidates, &env, Some(&target), hosting)?;
    // A thin reference leaves only edges to that missing implementation unknown. It must
    // never hide a concrete incompatibility between two other supplied packages.
    let missing_references = artifacts.iter().filter(|a| a.package.is_none()
        && !candidates.iter().any(|c| c.id() == a.id))
        .map(|a| format!("missing dependency {} ", a.id)).collect::<Vec<_>>();
    let broken = resolution.rejected.iter().any(|r| {
        // Resolver nests transitive rejections in "dependency ... did not load (failed: ...)".
        let root = r.reason.rsplit("(failed: ").next().unwrap_or(&r.reason);
        r.state == ModState::Failed && !root.starts_with("Unavailable:")
            && !missing_references.iter().any(|prefix| root.starts_with(prefix))
    });
    let status = if broken { "Incompatible" } else { "Unknown" };
    Ok(Preview { status, can_switch: false, order: resolution.order, rejected: resolution.rejected,
        optional: resolution.optional_libraries,
        remedy: "Static format 1 preview only. Verify the complete enabled profile, compiled pins and selected target before activation." })
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Migration {
    pub id: String,
    pub frozen: u8,
    pub proposed: u8,
    pub restart_required: bool,
    pub manifest: String,
}

/// Return a source preview. Splice only the two values and retain existing layout and comments.
/// An archive is never rewritten and changing the floor does not introduce an implementation.
pub fn migrate(path: &Path, frozen: Option<u8>, proposed: Option<u8>) -> Result<Migration> {
    let text = manifest_text(path)?;
    let old = manifest::parse_kiln(&text)?;
    let parsed = jsonc::parse_tree(&text)?;
    // ConfigDoc edits case-insensitively. Manifest readers use exact names and take the
    // last repeated property. Reject ambiguous inputs before previewing any edit.
    for key in ["id", "apiVersion", "gate", "kilnBuild", "entryAssembly", "libraries"] {
        let mut matches = parsed.members().iter().filter(|m| jsonc::eq_ci(&m.key, key));
        if matches.next().is_some_and(|m| m.key != key) || matches.next().is_some() {
            return Err(Error::invalid(format!("Resolve ambiguous manifest key {key} before migration")));
        }
    }
    // The range as written: a library binding names one 0.x API, so the Kiln 1.0 carry of a bare 0.x floor
    // (ApiRequirement::admits) never widens what a migration may request.
    let api = ApiRequirement::parse(&old.api_version)?.range;
    // Migrating an existing fixture never turns its prerelease binary into
    // a local package. A local package must be rebuilt by the new SDK.
    let requested = if old.api_version == format!("={FIXTURE_API}") || old.api_version == GAME_FUNCTION_API {
        old.api_version.clone()
    } else if api.satisfies(&SemVersion::parse(LOCAL_API)?) {
        LOCAL_API.to_string()
    } else {
        GAME_FUNCTION_API.to_string()
    };
    if !api.satisfies(&SemVersion::parse(requested.trim_start_matches('='))?) {
        return Err(Error::invalid("The existing API requirement excludes this preview. Review compatibility before migrating."));
    }
    let frozen = frozen.unwrap_or(manifest::gate_generation(&text)?);
    let proposed = proposed.unwrap_or(frozen);
    if frozen > 1 || proposed > 1 { return Err(Error::invalid("Gate generations are 0 or 1")); }
    let mut doc = jsonc::ConfigDoc::parse(text)?;
    doc.set(&jsonc::split_path("gate"), &json!(proposed))?;
    doc.set(&jsonc::split_path("apiVersion"), &json!(requested))?;
    let manifest = doc.into_text();
    if manifest::parse_kiln(&manifest)?.api_version != requested
        || manifest::gate_generation(&manifest)? != proposed {
        return Err(Error::invalid("The migrated manifest does not select the requested Gate generation"));
    }
    Ok(Migration { id: old.id, frozen, proposed, restart_required: frozen != proposed, manifest })
}
