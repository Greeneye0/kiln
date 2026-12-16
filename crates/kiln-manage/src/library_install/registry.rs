// SPDX-License-Identifier: MIT
//! A registry dependency can be an ordinary mod. Only the exact input named by the
//! provider is selectable here. Review never grants an edit or proves it has applied.
use super::*;
use crate::community_libraries::{self, DeclaredNumber, is_local_api};
use crate::manifest::{Clients, Side};

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum RegistryKind { Declaration, Contributor }

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub struct RegistryInput {
    pub kind: RegistryKind,
    pub provider: String,
}

pub(super) fn review(selection: &[Selection], staged: &BTreeMap<String, Staged>, mode: Mode) -> Result<()> {
    for item in selection {
        let Some(input) = &item.registry_input else { continue };
        let m = &staged[&item.id].manifest;
        if mode != Mode::Server || m.side != Side::Server || m.clients != Clients::None || !is_local_api(&m.api_version) ||
            m.boot || m.libraries.is_some() || !m.exports.is_empty() || m.steam_messages {
            return Err(conflict(format!("{} is not a standalone server registry input. Check its manifest and role.", m.id)));
        }
        let missing = || conflict(format!("{} needs a matching registry input in {}. Select that provider in this review.",
            m.id, input.provider));
        let provider = staged.get(&input.provider).map(|s| &s.manifest)
            .filter(|p| is_local_api(&p.api_version) && p.side == Side::Server)
            .ok_or_else(missing)?;
        let library = provider.libraries.as_ref().ok_or_else(missing)?;
        match input.kind {
            RegistryKind::Declaration => {
                if !library.numbers.values().any(|n| n.data_pack.as_deref() == Some(&m.id)) {
                    return Err(missing());
                }
            }
            RegistryKind::Contributor => {
                if !library.numbers.values().any(|n| n.contributor.as_deref() == Some(&m.id)) ||
                    !m.entry_assembly.ends_with(".dll") || m.entry_assembly.contains(['/', '\\']) {
                    return Err(missing());
                }
                mod_package::registry_input(&staged[&item.id].archive, &m.entry_assembly, true)?;
            }
        }
    }
    Ok(())
}

// Re-check every consumer against the same immutable data, including when a later
// review replaces just the provider. A valid archive hash alone cannot prove that
// the source still declares the field required by the new provider version.
pub(super) fn declarations(dirs: &DataDirs, profile: &Profile, staged: &BTreeMap<String, Staged>,
    candidates: &[Candidate]) -> Result<()> {
    let mut required = BTreeMap::<&str, Vec<&DeclaredNumber>>::new();
    for m in candidates.iter().filter_map(|c| c.manifest.as_ref()).filter(|m| is_local_api(&m.api_version)) {
        let Some(library) = &m.libraries else { continue };
        for number in library.numbers.values() {
            if let Some(id) = &number.data_pack { required.entry(id).or_default().push(number); }
        }
    }
    for (id, numbers) in required {
        let missing = || conflict(format!("Select {id} as a server data-only registry archive with its matching declaration."));
        let source = candidates.iter().filter_map(|c| c.manifest.as_ref()).find(|m| m.id == id)
            .filter(|m| m.entry_assembly.is_empty() && m.entry_type.is_none() && !m.boot && m.libraries.is_none()
                && m.side == Side::Server && m.clients == Clients::None).ok_or_else(missing)?;
        let path = if let Some(input) = staged.get(id) { input.archive.clone() } else {
            let r = reference(profile.mods.kiln.iter().find(|m| m.enabled && m.id == id).ok_or_else(missing)?);
            let rec = library::record(dirs, &r)?;
            library::path_of(dirs, &r)?.join(mod_package::payload(&rec).ok_or_else(missing)?)
        };
        let local = numbers[0].registry.strip_prefix(&format!("{id}:")).ok_or_else(missing)?;
        let file = format!("registries/{local}.json");
        let schema = mod_package::registry_input(&path, &file, false)?.ok_or_else(missing)?;
        for number in numbers {
            if !community_libraries::declares_number(source, number, &schema) {
                return Err(conflict(format!("{id} needs the exact cold declaration {} {} {}. Restore the matching data pack.",
                    number.registry, number.entry, number.field)));
            }
        }
    }
    Ok(())
}
