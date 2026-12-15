// SPDX-License-Identifier: MIT
//! Only the installed companion can confirm managed image metadata. No program name,
//! arguments, command line or search path comes from a mod, lock, workspace or profile.
use super::*;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct FilePin<'a> {
    id: &'a str,
    version: &'a str,
    path: PathBuf,
    archive_sha256: Option<String>,
}

#[derive(Serialize)]
struct Request<'a> {
    format: u32,
    mode: Mode,
    order: &'a [String],
    files: Vec<FilePin<'a>>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Reply {
    format: u32,
    digest: String,
    accepted: bool,
    reason: Option<String>,
}

fn file_pin<'a>(dirs: &DataDirs, row: &'a ProfileMod, plan: Option<&Prepared>) -> Result<FilePin<'a>> {
    let (path, archive_sha256) = if let Some((plan, index, item)) = plan.and_then(|p| p.preview.selection.iter()
        .enumerate().find(|(_, item)| item.id == row.id).map(|(index, item)| (p, index, item))) {
        (plan.scratch.path().join(format!("{index}.kiln")), Some(item.archive_sha256.clone()))
    } else {
        let r = reference(row);
        let folder = library::path_of(dirs, &r)?;
        refuse_symlink_path(&dirs.root, &folder)?;
        let rec = library::record(dirs, &r)?;
        let file = match mod_package::payload(&rec) {
            Some(name) => {
                let path = folder.join(name);
                refuse_symlink_path(&dirs.root, &path)?;
                let sha = hash::sha256_file(&path)?.0;
                (path, Some(sha))
            }
            None => (folder.clone(), None),
        };
        if hash::mod_identity(&folder)? != row.hash { return Err(library::changed_error(&r, &folder)); }
        file
    };
    Ok(FilePin { id: &row.id, version: &row.version, path: fs::canonicalize(path)?, archive_sha256 })
}

pub(super) fn check(dirs: &DataDirs, profile: &Profile, mode: Mode, order: &[String], plan: Option<&Prepared>) -> Result<()> {
    let exe = std::env::current_exe()?;
    let parent = exe.parent().ok_or_else(|| conflict("Cannot locate the application directory."))?;
    let tool = parent.join("library-check").join(format!("Kiln.LibraryCheck{}", std::env::consts::EXE_SUFFIX));
    refuse_symlink_path(parent, &tool)?;
    if !tool.is_file() {
        return Err(Error::new(ErrorCode::Unsupported,
            "Kiln.LibraryCheck is missing. Use a matching CLI and checker together before changing or verifying a profile."));
    }
    let files = profile.mods.kiln.iter().filter(|row| row.enabled)
        .map(|row| file_pin(dirs, row, plan)).collect::<Result<Vec<_>>>()?;
    let request = serde_json::to_vec(&Request { format: 1, mode, order, files })?;
    if request.len() > 16 * 1024 * 1024 { return Err(conflict("The profile check exceeds 16 MiB.")); }
    let temp = TempDir::create_new(std::env::temp_dir().join(format!("kiln-check-{}",
        hash::hex(&crate::util::random_bytes::<16>()?))))?;
    let input = temp.path().join("input.json");
    let output = temp.path().join("reply.json");
    fs::write(&input, &request)?;
    let mut child = Command::new(&tool).current_dir(tool.parent().unwrap())
        .env_remove("DOTNET_STARTUP_HOOKS").env_remove("DOTNET_ADDITIONAL_DEPS")
        .stdin(fs::File::open(input)?).stdout(fs::File::create_new(&output)?).stderr(Stdio::null())
        .spawn().map_err(|_| conflict("Could not start Kiln.LibraryCheck. Repair the CLI and its .NET runtime."))?;
    let started = Instant::now();
    let status = loop {
        if let Some(status) = child.try_wait()? { break status; }
        if started.elapsed() >= Duration::from_secs(90) {
            let _ = child.kill();
            let _ = child.wait();
            return Err(conflict("Kiln.LibraryCheck timed out. Review the profile before retrying."));
        }
        std::thread::sleep(Duration::from_millis(20));
    };
    confirm(&read_bounded(&output, 8192)?, &request, status.success())
}

fn confirm(bytes: &[u8], request: &[u8], success: bool) -> Result<()> {
    let reply: Reply = serde_json::from_slice(bytes)
        .map_err(|_| conflict("Invalid Kiln.LibraryCheck response. Repair the CLI and its .NET runtime."))?;
    if reply.format != 1 || reply.digest != hash::sha256_hex(request) {
        return Err(conflict("Kiln.LibraryCheck did not confirm this selection. Review it again."));
    }
    if !success || !reply.accepted {
        return Err(conflict(format!("Managed preflight refused the selection. {}",
            reply.reason.as_deref().unwrap_or("Check the selected package versions."))));
    }
    Ok(())
}

#[cfg(test)]
#[test]
fn approval_must_identify_the_exact_request_and_successful_process() {
    let request = b"first selection";
    let reply = serde_json::to_vec(&serde_json::json!({
        "format":1, "accepted":true, "digest": hash::sha256_hex(request)
    })).unwrap();
    assert!(confirm(&reply, request, true).is_ok());
    assert!(confirm(&reply, b"second selection", true).is_err());
    assert!(confirm(&reply, request, false).is_err());
    assert!(confirm(b"{}", request, true).is_err());
    assert!(confirm(b"", request, true).is_err());
}
