//! The release's tool for the runtime pack (tools/release/release.sh, checks.sh; kiln_runtime_fetch::runtime_pack). Not shipped.
//!
//! ```text
//! runtime-pack make <kiln-runtime-<version>.zip> --release NAME --out DIR
//!     DIR/kiln-runtime-<kiln>.tar.zst and DIR/kiln-runtime-pin.json; the pack is proven to give the zip back
//! runtime-pack check --pin FILE --zip FILE --pack FILE
//!     the published files are the pinned ones, and the pack gives the zip back, byte for byte
//! ```

use kiln_runtime_fetch::runtime_pack::{self, RuntimePin, PIN_FILE};
use kiln_manage::task::NoProgress;
use kiln_manage::{Error, ErrorCode, Result};
use std::path::{Path, PathBuf};

fn main() {
    kiln_manage::buildinfo::set(kiln_stamp::version!());
    if let Err(e) = run(&std::env::args().skip(1).collect::<Vec<_>>()) {
        eprintln!("runtime-pack: {}", e.message);
        std::process::exit(1);
    }
}

fn usage() -> Error {
    Error::invalid("make <zip> --release NAME --out DIR | check --pin FILE --zip FILE --pack FILE")
}

fn run(args: &[String]) -> Result<()> {
    let (command, rest) = args.split_first().ok_or_else(usage)?;
    let (mut zip, mut release, mut out, mut pin, mut pack) = (None, None, None, None, None);
    let mut it = rest.iter();
    while let Some(a) = it.next() {
        let slot = match a.as_str() {
            "--release" => &mut release,
            "--out" => &mut out,
            "--pin" => &mut pin,
            "--pack" => &mut pack,
            "--zip" => &mut zip,
            _ if !a.starts_with('-') && command == "make" && zip.is_none() => {
                zip = Some(a.clone());
                continue;
            }
            _ => return Err(usage()),
        };
        *slot = Some(it.next().ok_or_else(usage)?.clone());
    }
    match (command.as_str(), zip, release, out, pin, pack) {
        ("make", Some(zip), Some(release), Some(out), None, None) => {
            let out = PathBuf::from(out);
            let (pack, pin) = runtime_pack::write_pack(Path::new(&zip), &out, &release, &mut NoProgress)?;
            kiln_manage::util::write_json_atomic(&out.join(PIN_FILE), &pin)?;
            println!("{}: {} bytes for a zip of {} ({} in the tar); it gives the zip back, byte for byte", pack.display(), pin.pack.size, pin.zip.size,
                pin.pack.tar_size.unwrap_or_default());
            Ok(())
        }
        ("check", Some(zip), None, None, Some(pin), Some(pack)) => {
            let text = std::fs::read_to_string(&pin).map_err(|e| Error::new(ErrorCode::Io, format!("{pin}: {e}")))?;
            let pin = RuntimePin::parse(&text)?;
            runtime_pack::check_zip(Path::new(&zip), &pin)?;
            let (sha256, size) = kiln_manage::hash::sha256_file(Path::new(&pack))?;
            if (size, sha256.as_str()) != (pin.pack.size, pin.pack.sha256.as_str()) {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{pack} is not the pinned pack")));
            }
            let dir = std::env::temp_dir().join(format!("kiln-runtime-pack-check-{}", std::process::id()));
            std::fs::create_dir(&dir).map_err(|e| Error::new(ErrorCode::Io, format!("{}: {e}", dir.display())))?;
            let r = runtime_pack::rebuild_zip(Path::new(&pack), &pin, &dir.join("runtime.zip"), &mut NoProgress);
            let _ = std::fs::remove_dir_all(&dir);
            r?;
            println!("runtime {} of release {}: the zip and the pack are the pinned ones, and the pack gives the zip back", pin.version, pin.release);
            Ok(())
        }
        _ => Err(usage()),
    }
}
