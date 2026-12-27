//! kiln_runtime_fetch::runtime_pack and runtime_fetch: the paired runtime's pin, pack and download. No test touches the
//! network: the transport is a table in the test, behind the real client's host, URL and redirect rules.
//!
//! tests/fixtures/runtime-pack is one small release (an odd-second build time, build metadata, the one executable
//! file, a long path, an empty file) that every reader of the format is tested against: this test, the release's
//! checks (tools/release/test_runtime_pack.py) and the launcher.

use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::net::{self, Client, Response, Transport, WireRequest};
use kiln_manage::paths::DataDirs;
use kiln_runtime_fetch::runtime_fetch::{self as rf, PairState, Source};
use kiln_runtime_fetch::runtime_pack::{self as rp, RuntimePin, PIN_FILE};
use kiln_manage::task::{NoProgress, Progress};
use kiln_manage::{fetch, hash, ErrorCode};
use std::collections::{BTreeSet, HashMap, VecDeque};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

const KILN: &str = "0.2.0-dev.99.1";
/// 2026-12-20 12:34:57 UTC: an odd second, which a zip's two-second clock rounds.
const EPOCH: i64 = 1_797_770_097;

// ---------------------------------------------------------------- folders and releases

struct Tmp(PathBuf);

impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// Every folder here is below a name with spaces and letters outside ASCII, as a Windows user's folder can be.
fn tmp(name: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("Jörg Ünal 炎 kiln-runtime-{name}-{}", hash::hex(&kiln_manage::util::random_bytes::<6>().unwrap())));
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p)
}

/// Bytes deflate and zstd can do little with, the same everywhere.
fn noise(seed: u32, len: usize) -> Vec<u8> {
    let mut x = seed.wrapping_mul(2_654_435_761) | 1;
    (0..len).map(|_| {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        (x >> 11) as u8
    }).collect()
}

/// Text with matches of many lengths and distances: what a compressor's choices show in.
fn words(seed: u32, len: usize) -> Vec<u8> {
    let picks = noise(seed, len);
    let mut out = Vec::with_capacity(len + 16);
    for p in picks {
        out.extend_from_slice([&b"kiln "[..], b"runtime ", b"flame", b"\r\n", b"0123456789", b"altar/", b"\0\0\0\0", b"embervale "][p as usize % 8]);
        if out.len() >= len {
            break;
        }
    }
    out.truncate(len);
    out
}

/// A staging folder as tools/package/stage.sh lays it out.
fn stage(root: &Path, kiln: &str, salt: u32) -> PathBuf {
    let s = root.join("stage");
    let long = format!("core/kiln/{}/{}/settings.txt", "a-folder-with-a-long-name".repeat(2), "and-another-one-below-it".repeat(3));
    let files: [(&str, Vec<u8>); 7] = [
        ("core/dinput8.dll", words(salt + 1, 40_000)),
        ("core/kiln/kiln-core.dll", [words(salt + 2, 150_000), noise(salt + 3, 20_000)].concat()),
        ("core/kiln/kiln.json", b"{}\n".to_vec()),
        ("core/kiln/empty.txt", Vec::new()),
        (&long, b"a path past 100 characters\n".to_vec()),
        ("eml/kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect", noise(salt + 4, 3_000)),
        ("core/zz-last.txt", b"after the manifest, as most files are\n".to_vec()),
    ];
    for (p, data) in &files {
        let p = s.join(p);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }
    std::fs::write(s.join(bundle::MANIFEST), format!(r#"{{
  "format": 1, "kiln": "{kiln}", "abi": 1, "config": ["kiln/kiln.json"],
  "components": {{ "core": {{ "sides": ["client", "server"] }}, "eml": {{ "sides": ["client", "server"] }} }}
}}"#)).unwrap();
    s
}

/// A release as it is published: the zip, the pack and the pin.
struct Release {
    pin: RuntimePin,
    zip: Vec<u8>,
    pack: Vec<u8>,
}

fn release_at(root: &Path, name: &str, kiln: &str, git: &str, epoch: i64, salt: u32) -> Release {
    let zip = bundle::create(&stage(root, kiln, salt), &root.join("dist"), &CreateOptions { source_date_epoch: epoch, git: git.into() }).unwrap();
    let (pack, pin) = rp::write_pack(&zip, &root.join("pack"), name, &mut NoProgress).unwrap();
    Release { zip: std::fs::read(zip).unwrap(), pack: std::fs::read(pack).unwrap(), pin }
}

fn release(name: &str, kiln: &str, git: &str, salt: u32) -> Release {
    release_at(&tmp("release").0, name, kiln, git, EPOCH, salt)
}

fn fixture_dir() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/runtime-pack")
}

fn fixture() -> Release {
    let pin = RuntimePin::parse(&std::fs::read_to_string(fixture_dir().join(PIN_FILE)).unwrap()).unwrap();
    let read = |n: &str| std::fs::read(fixture_dir().join(n)).unwrap();
    Release { zip: read(&pin.zip.name), pack: read(&pin.pack.name), pin }
}

// ---------------------------------------------------------------- a network in a table

#[derive(Clone)]
enum Answer {
    /// The bytes, honouring a Range request with a 206.
    Serve(Vec<u8>),
    /// The bytes with a 200, whatever Range asked.
    IgnoreRange(Vec<u8>),
    /// As Serve, but the connection breaks after this many bytes of the answer.
    Cut(Vec<u8>, usize),
    Redirect(&'static str),
    Status(u16),
    /// The connection hangs without a byte until it is given up; the player presses Cancel meanwhile.
    Hang(Arc<AtomicBool>),
    /// The whole file arrives; meanwhile something else on the PC does this to it.
    Then(Vec<u8>, fn(&Path), PathBuf),
}

#[derive(Debug, Clone, PartialEq)]
struct Seen {
    url: String,
    headers: Vec<(String, String)>,
}

impl Seen {
    fn range(&self) -> Option<&str> {
        self.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("range")).map(|(_, v)| v.as_str())
    }
}

/// Answers by URL, in order; the last answer of a list repeats. A URL without one is a connection that never comes up.
#[derive(Default)]
struct Net {
    answers: Mutex<HashMap<String, VecDeque<Answer>>>,
    seen: Mutex<Vec<Seen>>,
}

const ASSETS: &str = "https://release-assets.githubusercontent.com/asset";

impl Net {
    fn on(&self, url: &str, answers: &[Answer]) -> &Net {
        self.answers.lock().unwrap().insert(url.to_string(), answers.iter().cloned().collect());
        self
    }

    /// GitHub as it is: the release's address leads to its asset storage.
    fn on_github(&self, url: &str, answers: &[Answer]) -> &Net {
        self.on(url, &[Answer::Redirect(ASSETS)]).on(ASSETS, answers)
    }

    fn seen(&self) -> Vec<Seen> {
        self.seen.lock().unwrap().clone()
    }

    fn forget(&self) {
        self.seen.lock().unwrap().clear();
    }
}

impl Transport for Net {
    fn exchange(&self, _: WireRequest) -> kiln_manage::Result<Response> {
        panic!("a runtime download streams")
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
        let url = req.url.wire();
        let seen = Seen { url: url.clone(), headers: req.headers.clone() };
        let start = seen.range().map(|v| v.strip_prefix("bytes=").unwrap().strip_suffix('-').unwrap().parse::<usize>().unwrap());
        self.seen.lock().unwrap().push(seen);
        let answer = {
            let mut a = self.answers.lock().unwrap();
            match a.get_mut(&url) {
                Some(q) if q.len() > 1 => q.pop_front(),
                Some(q) => q.front().cloned(),
                None => None,
            }
        };
        let status = |status| Ok(Response { status, ..Default::default() });
        let mut after = None;
        let (data, start, cut) = match answer {
            None => return Err(net::network_error(&req.url)),
            Some(Answer::Status(s)) => return status(s),
            Some(Answer::Redirect(to)) => return Ok(Response { status: 302, headers: vec![("Location".into(), to.into())], body: Vec::new() }),
            Some(Answer::Serve(d)) => (d, start, None),
            Some(Answer::Cut(d, at)) => (d, start, Some(at)),
            Some(Answer::IgnoreRange(d)) => (d, None, None),
            Some(Answer::Hang(canceled)) => {
                canceled.store(true, Ordering::SeqCst);
                return Err(net::network_error(&req.url));
            }
            Some(Answer::Then(d, act, at)) => {
                after = Some((act, at));
                (d, start, None)
            }
        };
        if start.is_some_and(|s| s >= data.len()) {
            return status(416);
        }
        let body = &data[start.unwrap_or(0)..];
        let body = &body[..cut.unwrap_or(body.len()).min(body.len())];
        let mut left = req.max_response;
        for chunk in body.chunks(1000) {
            let n = left.min(chunk.len() as u64) as usize;
            sink.write_all(&chunk[..n])?;
            left -= n as u64;
            if n < chunk.len() {
                return Err(net::too_large(&req.url));
            }
        }
        if cut.is_some() {
            return Err(net::network_error(&req.url));
        }
        if let Some((act, at)) = after {
            act(&at);
        }
        Ok(match start {
            None => Response { status: 200, ..Default::default() },
            Some(s) => Response { status: 206, headers: vec![("Content-Range".into(), format!("bytes {s}-{}/{}", data.len() - 1, data.len()))], body: Vec::new() },
        })
    }
}

/// Cancels once the messages say this, or never.
#[derive(Default)]
struct Watch {
    cancel_at: Option<(&'static str, f32)>,
    canceled: bool,
    reports: Vec<(Option<f32>, String)>,
}

impl Progress for Watch {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        self.reports.push((fraction, message.to_string()));
        if let Some((text, from)) = self.cancel_at {
            self.canceled |= message.contains(text) && fraction.unwrap_or(0.0) >= from;
        }
    }

    fn canceled(&self) -> bool {
        self.canceled
    }
}

struct Lab {
    tmp: Tmp,
    dirs: DataDirs,
    net: Net,
}

impl Lab {
    fn new(name: &str) -> Lab {
        let tmp = tmp(name);
        let dirs = DataDirs::at(tmp.0.join("data"));
        Lab { tmp, dirs, net: Net::default() }
    }

    fn get(&self, pin: &RuntimePin) -> kiln_manage::Result<rf::Fetched> {
        self.get_with(pin, &mut NoProgress)
    }

    fn get_with(&self, pin: &RuntimePin, p: &mut dyn Progress) -> kiln_manage::Result<rf::Fetched> {
        // a client of its own each time, as after a restart of the launcher: only the files remember anything
        rf::fetch(&self.dirs, pin, &Client::new(rf::policy(), &self.net, &rf::user_agent()), p)
    }

    /// Everything below `<data>/runtime/` by its path, without the locks.
    fn files(&self) -> Vec<String> {
        fn walk(root: &Path, dir: &Path, out: &mut Vec<String>) {
            for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
                if e.file_type().unwrap().is_dir() { walk(root, &e.path(), out) } else {
                    out.push(e.path().strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/"));
                }
            }
        }
        let mut out = Vec::new();
        walk(&self.dirs.runtime(), &self.dirs.runtime(), &mut out);
        out.retain(|f| f != ".download/lock" && f != ".download/notes.lock");
        out.sort();
        out
    }

    /// The bundle at the place of `pin`'s, its bytes.
    fn placed(&self, pin: &RuntimePin) -> Vec<u8> {
        std::fs::read(rf::place(&self.dirs, pin)).unwrap()
    }

    /// A zip imported by the player.
    fn import(&self, zip: &[u8]) -> bundle::RuntimeBundle {
        let p = self.tmp.0.join("by-hand.zip");
        std::fs::write(&p, zip).unwrap();
        bundle::import(&self.dirs, &p).unwrap()
    }
}

/// Which failure it is, for the launcher to say in the player's language (launcher/src/ui/format.ts).
fn why(e: &kiln_manage::Error) -> String {
    e.detail.as_ref().and_then(|d| d[bundle::SAID]["why"].as_str()).unwrap_or("nothing").to_string()
}

fn name_of(pin: &RuntimePin) -> String {
    bundle::file_name(&pin.version)
}

// ---------------------------------------------------------------- the pin

#[test]
fn a_pin_names_one_release_and_one_runtime_and_only_their_addresses() {
    let good = fixture().pin;
    assert_eq!((good.release.as_str(), good.version.as_str(), good.kiln()), (KILN, "0.2.0-dev.99.1+20261220.abc1234", KILN));
    assert_eq!(good.pack.urls, [
        "https://frostdev.io/kiln/downloads/0.2.0-dev.99.1/runtime/kiln-runtime-0.2.0-dev.99.1.tar.zst",
        "https://github.com/frostdev-ops/kiln/releases/download/v0.2.0-dev.99.1/kiln-runtime-0.2.0-dev.99.1.tar.zst",
    ]);
    // a test build: its own folder and tag, the same file names (tools/release/release.sh, publish.sh, github-draft.sh)
    let beta = release("0.2.0-dev.99.1-beta.3", KILN, "abc1234", 0).pin;
    assert_eq!(beta.version, good.version);
    assert_eq!(beta.zip.urls, [
        "https://frostdev.io/kiln/downloads/0.2.0-dev.99.1-beta.3/runtime/kiln-runtime-0.2.0-dev.99.1.zip",
        "https://github.com/frostdev-ops/kiln/releases/download/v0.2.0-dev.99.1-beta.3/kiln-runtime-0.2.0-dev.99.1.zip",
    ]);

    let cases: Vec<(&str, fn(&mut serde_json::Value))> = vec![
        ("a newer format", |v| v["format"] = 2.into()),
        ("a field this Kiln does not know", |v| v["channel"] = "stable".into()),
        ("no build metadata", |v| v["version"] = KILN.into()),
        ("empty build metadata", |v| v["version"] = format!("{KILN}+").into()),
        ("another release", |v| v["release"] = "0.2.0-dev.99.2".into()),
        ("a test build without a number", |v| v["release"] = format!("{KILN}-beta.").into()),
        ("a release that is a path", |v| v["release"] = format!("{KILN}-beta.1/../x").into()),
        ("another release's addresses", |v| v["pack"]["urls"][0] = "https://frostdev.io/kiln/downloads/0.2.0-dev.99.2/runtime/kiln-runtime-0.2.0-dev.99.1.tar.zst".into()),
        ("another host", |v| v["zip"]["urls"][0] = "https://example.com/kiln-runtime-0.2.0-dev.99.1.zip".into()),
        ("no address", |v| v["zip"]["urls"] = serde_json::json!([])),
        ("another file name", |v| v["zip"]["name"] = "kiln-runtime-latest.zip".into()),
        ("a short hash", |v| v["pack"]["sha256"] = "abc".into()),
        ("a hash in capitals", |v| v["manifest"]["sha256"] = "A".repeat(64).into()),
        ("an empty file", |v| v["zip"]["size"] = 0.into()),
        ("another runtime's description", |v| v["about"]["version"] = "0.2.0-dev.99.1+20261220.fffffff".into()),
        ("a description with files", |v| v["about"]["files"] = serde_json::json!([{ "path": "a", "size": 1, "sha256": "0".repeat(64), "component": "core" }])),
        ("no tar size", |v| { v["pack"].as_object_mut().unwrap().remove("tarSize"); }),
        ("a tar size that is no number of blocks", |v| v["pack"]["tarSize"] = 1000.into()),
    ];
    for (what, change) in cases {
        let mut v = serde_json::to_value(&good).unwrap();
        change(&mut v);
        let e = RuntimePin::parse(&v.to_string()).expect_err(what);
        assert_eq!(e.code, ErrorCode::Schema, "{what}: {}", e.message);
    }
    RuntimePin::parse("").unwrap_err();
}

// ---------------------------------------------------------------- the pack

#[cfg(feature = "runtime-pack-mt")]
#[test]
fn parallel_release_pack_is_reproducible() {
    let t = tmp("parallel");
    let s = stage(&t.0, KILN, 0);
    // Span multiple job boundaries even on a single-core builder.
    std::fs::write(s.join("core/big.dat"), noise(76, 64 * 1024).repeat(640)).unwrap();
    let zip = bundle::create(&s, &t.0.join("dist"), &CreateOptions { source_date_epoch: EPOCH, git: "abc1234".into() }).unwrap();
    let make = |name| rp::write_pack(&zip, &t.0.join(name), KILN, &mut NoProgress).unwrap();
    let (a, pin) = make("one");
    let (b, again) = make("two");
    assert_eq!(pin, again);
    // Every builder must also agree with every other builder, including a single-core one.
    assert_eq!(pin.pack.sha256, "f850ecca5c2f46298b8feb6393777f5b6e15a4c46f0f6ace8d535185a50a8db3");
    assert!(std::fs::read(a).unwrap() == std::fs::read(b).unwrap());
    println!("parallel release pack {}", pin.pack.sha256);
}

/// The checked-in release is what this code makes, and its zip comes back from its pack byte for byte, on every system
/// this runs on. After an update of the deflate or zip crate its bytes may change (each release makes its zip and its
/// launchers with the same ones): KILN_WRITE_FIXTURE=1 writes it again.
#[test]
fn the_fixture_is_this_codes_and_its_zip_comes_back_byte_for_byte() {
    let t = tmp("fixture");
    let now = release_at(&t.0, KILN, KILN, "abc1234", EPOCH, 0);
    if std::env::var_os("KILN_WRITE_FIXTURE").is_some() {
        std::fs::create_dir_all(fixture_dir()).unwrap();
        std::fs::write(fixture_dir().join(&now.pin.zip.name), &now.zip).unwrap();
        std::fs::write(fixture_dir().join(&now.pin.pack.name), &now.pack).unwrap();
        kiln_manage::util::write_json_atomic(&fixture_dir().join(PIN_FILE), &now.pin).unwrap();
    }
    let f = fixture();
    assert!(now.zip == f.zip, "the bundle made here differs from the checked-in one");
    assert_eq!((now.pin.zip, now.pin.manifest), (f.pin.zip.clone(), f.pin.manifest.clone()));
    assert_eq!(now.pin.pack.tar_size, f.pin.pack.tar_size);

    let out = t.0.join("again.zip");
    rp::rebuild_zip(&fixture_dir().join(&f.pin.pack.name), &f.pin, &out, &mut NoProgress).unwrap();
    assert!(std::fs::read(&out).unwrap() == f.zip);
    let m = bundle::verify(&out, &mut NoProgress).unwrap();
    assert_eq!((m.version.as_str(), m.created.as_deref()), (f.pin.version.as_str(), Some("2026-12-20T12:34:57Z")));
    assert!(m.files.first().unwrap().path.as_str() < bundle::MANIFEST && m.files.last().unwrap().path.as_str() > bundle::MANIFEST,
        "the manifest has files on both sides of it in the zip");
}

/// Packs `entries` as a tar.zst by hand, and a pin that says so: what is left to find is in the pack itself.
fn forged(base: &Release, dir: &Path, change: impl FnOnce(&mut Vec<(tar::Header, Vec<u8>)>), tail: &[u8]) -> (PathBuf, RuntimePin) {
    let mut entries = Vec::new();
    let mut a = tar::Archive::new(zstd::stream::read::Decoder::new(&base.pack[..]).unwrap());
    for e in a.entries().unwrap().raw(true) {
        let mut e = e.unwrap();
        let mut data = Vec::new();
        std::io::Read::read_to_end(&mut e, &mut data).unwrap();
        entries.push((e.header().clone(), data));
    }
    change(&mut entries);
    let mut b = tar::Builder::new(Vec::new());
    for (h, data) in &mut entries {
        h.set_size(data.len() as u64);
        h.set_cksum();
        b.append(h, &data[..]).unwrap();
    }
    let mut raw = b.into_inner().unwrap();
    raw.extend_from_slice(tail);
    let pack = zstd::stream::encode_all(&raw[..], 3).unwrap();
    let path = dir.join("forged.tar.zst");
    std::fs::write(&path, &pack).unwrap();
    let mut pin = base.pin.clone();
    pin.pack.size = pack.len() as u64;
    pin.pack.sha256 = hash::sha256_hex(&pack);
    pin.pack.tar_size = Some(raw.len() as u64);
    (path, pin)
}

#[test]
fn a_pack_that_is_not_exactly_the_bundles_files_gives_no_zip() {
    let f = fixture();
    let t = tmp("forged");
    let out = t.0.join("out.zip");
    type Change = fn(&mut Vec<(tar::Header, Vec<u8>)>);
    let same: Change = |_| {};
    let cases: Vec<(&str, Change, &[u8])> = vec![
        ("a file short", |e| { e.pop(); }, &[]),
        ("a file more", |e| { let mut x = e.last().unwrap().clone(); x.0.set_path("zzz.txt").unwrap(); e.push(x); }, &[]),
        ("a file twice", |e| { let x = e.last().unwrap().clone(); e.push(x); }, &[]),
        ("two files in the other order", |e| e.swap(1, 2), &[]),
        ("the manifest not first", |e| e.swap(0, 1), &[]),
        ("another byte in a file", |e| e[1].1[7] ^= 1, &[]),
        ("another byte in the manifest", |e| { let n = e[0].1.len(); e[0].1[n - 1] = b' '; }, &[]),
        ("a longer file", |e| e[1].1.push(0), &[]),
        ("a link", |e| { e[1].0.set_entry_type(tar::EntryType::Symlink); e[1].0.set_link_name("/etc/passwd").unwrap(); }, &[]),
        ("a folder", |e| { let mut x = e[1].clone(); x.0.set_entry_type(tar::EntryType::Directory); x.1.clear(); e.insert(1, x); }, &[]),
        ("another tar format", |e| { let mut h = tar::Header::new_gnu(); h.set_path("dinput8.dll").unwrap(); e[1].0 = h; }, &[]),
        ("data after the end", same, b"more"),
    ];
    for (what, change, tail) in cases {
        let (pack, pin) = forged(&f, &t.0, change, tail);
        // a tar that is no whole number of blocks is refused by the pin's own rules, the rest by the reader
        let want = if tail.len() % 512 == 0 { ErrorCode::HashMismatch } else { ErrorCode::Schema };
        let e = rp::rebuild_zip(&pack, &pin, &out, &mut NoProgress).expect_err(what);
        assert_eq!(e.code, want, "{what}: {}", e.message);
        assert!(!out.exists(), "{what}: a zip stays");
    }
    // the pack is the pin's, but the pin describes another runtime than the manifest in it
    let mut pin = f.pin.clone();
    pin.about.builds.client.push(bundle::RuntimeBuild { sha256: "0".repeat(64), steam_build: None, svn: None, verified: true });
    assert_eq!(rp::rebuild_zip(&fixture_dir().join(&f.pin.pack.name), &pin, &out, &mut NoProgress).unwrap_err().code, ErrorCode::HashMismatch);
    // a whole block behind the end, and a tar longer or shorter than the pin's
    let (pack, pin) = forged(&f, &t.0, same, &[1; 512]);
    assert_eq!(rp::rebuild_zip(&pack, &pin, &out, &mut NoProgress).unwrap_err().code, ErrorCode::HashMismatch);
    for by in [-512i64, 512, 1 << 30] {
        let (pack, mut pin) = forged(&f, &t.0, same, &[]);
        pin.pack.tar_size = pin.pack.tar_size.map(|n| n.saturating_add_signed(by));
        assert_eq!(rp::rebuild_zip(&pack, &pin, &out, &mut NoProgress).unwrap_err().code, ErrorCode::HashMismatch, "{by}");
        assert!(!out.exists());
    }
    // not zstd at all; and the untouched files packed another way are fine: the zip is what counts
    std::fs::write(t.0.join("text"), b"not a pack").unwrap();
    assert_eq!(rp::rebuild_zip(&t.0.join("text"), &f.pin, &out, &mut NoProgress).unwrap_err().code, ErrorCode::HashMismatch);
    let (pack, pin) = forged(&f, &t.0, same, &[]);
    rp::rebuild_zip(&pack, &pin, &out, &mut NoProgress).unwrap();
    assert!(std::fs::read(&out).unwrap() == f.zip);
}

// ---------------------------------------------------------------- the download

#[test]
fn the_policy_reaches_the_two_download_hosts_and_githubs_storage_without_a_credential() {
    let hosts: Vec<(String, bool)> = rf::policy().hosts.into_iter().map(|h| (h.host, h.credentials)).collect();
    let want = ["frostdev.io", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"];
    assert_eq!(hosts, want.map(|h| (h.to_string(), false)));
}

#[test]
fn a_first_download_makes_the_published_zip_and_is_ready() {
    let (lab, f) = (Lab::new("first"), fixture());
    assert_eq!(rf::status(&lab.dirs, &f.pin), rf::PairStatus {
        state: PairState::Missing,
        version: f.pin.version.clone(),
        downloaded: false,
        size: f.pack.len() as u64,
        arrived: 0,
        zip_name: "kiln-runtime-0.2.0-dev.99.1.zip".into(),
        zip_size: f.zip.len() as u64,
        zip_url: f.pin.zip.urls[0].clone(),
    });
    assert_eq!(rf::ready(&lab.dirs, &f.pin).unwrap_err().code, ErrorCode::NotFound);
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let mut p = Watch::default();
    let got = lab.get_with(&f.pin, &mut p).unwrap();
    assert_eq!((got.source, got.fetched, got.bundle.version.as_str()), (Source::Pack, f.pack.len() as u64, f.pin.version.as_str()));
    assert!(lab.placed(&f.pin) == f.zip);
    assert_eq!(got.bundle, f.pin.bundle(&rf::place(&lab.dirs, &f.pin)), "the pin described it before it was there");
    assert_eq!(lab.files(), ["fetched.json".to_string(), name_of(&f.pin)], "nothing unfinished stays");
    let (there, manifest) = rf::ready(&lab.dirs, &f.pin).unwrap();
    assert_eq!((there, &manifest), (got.bundle, &got.manifest));
    assert_eq!(manifest, bundle::read(&rf::place(&lab.dirs, &f.pin)).unwrap());
    let s = rf::status(&lab.dirs, &f.pin);
    assert_eq!((s.state, s.downloaded, s.arrived), (PairState::Ready, true, 0));
    // one request, with the tool's name and nothing about the player
    let seen = lab.net.seen();
    assert_eq!(seen.len(), 1);
    assert_eq!(seen[0].headers, [("Accept-Encoding".to_string(), "identity".to_string()), ("User-Agent".to_string(), format!("kiln/{}", kiln_manage::version()))]);
    // one bar that only goes up
    let bar: Vec<f32> = p.reports.iter().filter_map(|r| r.0).collect();
    assert!(bar.windows(2).all(|w| w[0] <= w[1]) && bar.last() == Some(&1.0), "{bar:?}");
    assert!(p.reports.iter().any(|r| r.1.starts_with("Downloading Kiln 0.2.0-dev.99.1: ")), "{:?}", p.reports);
    // there already: no request at all
    lab.net.forget();
    assert_eq!(lab.get(&f.pin).unwrap().source, Source::Kept);
    assert!(lab.net.seen().is_empty());
}

#[test]
fn a_lost_connection_goes_on_at_github_with_the_rest_only() {
    let (lab, f) = (Lab::new("fallback"), fixture());
    let cut = f.pack.len() / 2;
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Cut(f.pack.clone(), cut)]).on_github(&f.pin.pack.urls[1], &[Answer::Serve(f.pack.clone())]);
    let got = lab.get(&f.pin).unwrap();
    assert_eq!((got.source, got.fetched), (Source::Pack, f.pack.len() as u64), "no byte twice");
    assert!(lab.placed(&f.pin) == f.zip);
    let seen = lab.net.seen();
    let range = format!("bytes={cut}-");
    assert_eq!(seen.iter().map(|s| (s.url.as_str(), s.range())).collect::<Vec<_>>(),
        [(f.pin.pack.urls[0].as_str(), None), (f.pin.pack.urls[1].as_str(), Some(range.as_str())), (ASSETS, Some(range.as_str()))]);
}

#[test]
fn a_download_cut_off_everywhere_keeps_its_part_and_the_next_start_goes_on() {
    let (lab, f) = (Lab::new("restart"), fixture());
    let old = lab.import(&release("0.2.0-dev.98.1", "0.2.0-dev.98.1", "1111111", 50).zip);
    let before = std::fs::read(&old.file).unwrap();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Cut(f.pack.clone(), 10_000)]).on_github(&f.pin.pack.urls[1], &[Answer::Cut(f.pack.clone(), 5_000)]);
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!((e.code, why(&e)), (ErrorCode::Network, "stopped".to_string()));
    assert!(e.message.starts_with("The download of Kiln 0.2.0-dev.99.1 stopped: ") && e.message.ends_with("What arrived is kept: Try again goes on from there."), "{}", e.message);
    let s = rf::status(&lab.dirs, &f.pin);
    assert_eq!((s.state, s.arrived), (PairState::Missing, 15_000));
    assert_eq!(std::fs::read(&old.file).unwrap(), before, "the runtime that was there stays");
    assert!(lab.net.seen().iter().all(|s| s.url.ends_with(".tar.zst") || s.url == ASSETS), "a broken connection does not start the larger file");
    // the next start
    lab.net.forget();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let got = lab.get(&f.pin).unwrap();
    assert_eq!(got.fetched, f.pack.len() as u64 - 15_000);
    assert_eq!(lab.net.seen()[0].range(), Some("bytes=15000-"));
    assert!(lab.placed(&f.pin) == f.zip);
}

#[test]
fn offline_says_so_and_changes_nothing() {
    let (lab, f) = (Lab::new("offline"), fixture());
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!((e.code, why(&e)), (ErrorCode::Network, "offline".to_string()));
    assert!(e.message.contains("Try again when this computer is online."), "{}", e.message);
    // what blocks only Kiln (an antivirus that reads https, a firewall) looks the same from here: the way without it
    assert!(e.message.ends_with("If an antivirus or a firewall blocks it, the Runtime page has the file to get by hand."), "{}", e.message);
    assert_eq!(lab.net.seen().len(), 2, "the pack's two addresses, and not the zip's");
    assert!(lab.files().is_empty(), "{:?}", lab.files());
}

#[test]
fn a_server_that_answers_a_range_with_the_whole_file_is_asked_once_more_from_the_start() {
    let (lab, f) = (Lab::new("whole"), fixture());
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Cut(f.pack.clone(), 10_000)]);
    lab.get(&f.pin).unwrap_err();
    lab.net.forget();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::IgnoreRange(f.pack.clone())]);
    lab.get(&f.pin).unwrap();
    assert_eq!(lab.net.seen().iter().map(Seen::range).collect::<Vec<_>>(), [Some("bytes=10000-"), None]);
    assert!(lab.placed(&f.pin) == f.zip);
}

#[test]
fn cancel_stops_anywhere_keeps_what_arrived_and_changes_no_bundle() {
    let (lab, f) = (Lab::new("cancel"), fixture());
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let mut p = Watch { cancel_at: Some(("Downloading", 0.0)), ..Default::default() };
    assert_eq!(lab.get_with(&f.pin, &mut p).unwrap_err().code, ErrorCode::Canceled);
    let s = rf::status(&lab.dirs, &f.pin);
    assert!(s.state == PairState::Missing && s.arrived > 0 && s.arrived < s.size, "{s:?}");
    assert!(bundle::list(&lab.dirs).unwrap().is_empty());
    // while the zip is made: the pack is whole and is not fetched again
    let mut p = Watch { cancel_at: Some(("Unpacking", 0.0)), ..Default::default() };
    assert_eq!(lab.get_with(&f.pin, &mut p).unwrap_err().code, ErrorCode::Canceled);
    assert!(bundle::list(&lab.dirs).unwrap().is_empty());
    assert_eq!(rf::status(&lab.dirs, &f.pin).arrived, f.pack.len() as u64);
    lab.net.forget();
    assert_eq!(lab.get(&f.pin).unwrap().fetched, 0);
    assert!(lab.net.seen().is_empty());
    assert!(lab.placed(&f.pin) == f.zip);
}

#[test]
fn a_pack_that_is_missing_or_wrong_is_replaced_by_the_zip_and_a_wrong_zip_by_nothing() {
    let f = fixture();
    let mut other = f.pack.clone();
    other[100] ^= 1;
    let mut longer = f.pack.clone();
    longer.extend_from_slice(&[0; 5_000]);
    for (what, answers) in [("missing", Answer::Status(404)), ("changed", Answer::Serve(other)), ("longer", Answer::Serve(longer)),
                            ("a sign-in page", Answer::Redirect("https://login.example.com/")), ("a server's trouble", Answer::Status(503))] {
        let lab = Lab::new("zip");
        lab.net.on(&f.pin.pack.urls[0], &[answers.clone()]).on(&f.pin.pack.urls[1], &[answers]).on(&f.pin.zip.urls[0], &[Answer::Serve(f.zip.clone())]);
        let got = lab.get(&f.pin).unwrap_or_else(|e| panic!("{what}: {}", e.message));
        assert_eq!(got.source, Source::Zip, "{what}");
        assert!(lab.placed(&f.pin) == f.zip, "{what}");
        assert_eq!(lab.files(), ["fetched.json".to_string(), name_of(&f.pin)], "{what}");
    }
    // another release's files under this one's addresses: nothing is installed, and what was there stays
    let lab = Lab::new("wrong");
    let wrong = release("0.2.0-dev.99.1-beta.1", KILN, "2222222", 9);
    let old = lab.import(&wrong.zip);
    for (a, b) in [(&f.pin.pack, &wrong.pack), (&f.pin.zip, &wrong.zip)] {
        lab.net.on(&a.urls[0], &[Answer::Serve(b.clone())]).on(&a.urls[1], &[Answer::Status(404)]);
    }
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!(e.code, ErrorCode::Network);
    assert!(e.message.contains("Nothing was installed.") && e.message.contains("kiln-runtime-0.2.0-dev.99.1.zip"), "{}", e.message);
    assert_eq!(rf::status(&lab.dirs, &f.pin).state, PairState::Missing);
    assert_eq!(bundle::list(&lab.dirs).unwrap().iter().map(|b| b.version.clone()).collect::<Vec<_>>(), [old.version]);
}

/// A machine whose deflate gave other bytes than the published zip's: it takes the published zip.
#[test]
fn a_pack_that_gives_another_zip_here_falls_back_to_the_published_one() {
    let (lab, mut f) = (Lab::new("other-deflate"), fixture());
    let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
    let mut r = zip::ZipArchive::new(std::io::Cursor::new(&f.zip)).unwrap();
    for i in 0..r.len() {
        let mut e = r.by_index(i).unwrap();
        w.start_file(e.name().unwrap().to_string(), zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored)).unwrap();
        std::io::copy(&mut e, &mut w).unwrap();
    }
    f.zip = w.finish().unwrap().into_inner();
    f.pin.zip.size = f.zip.len() as u64;
    f.pin.zip.sha256 = hash::sha256_hex(&f.zip);
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]).on(&f.pin.zip.urls[0], &[Answer::Serve(f.zip.clone())]);
    let got = lab.get(&f.pin).unwrap();
    assert_eq!((got.source, got.fetched), (Source::Zip, (f.pack.len() + f.zip.len()) as u64));
    assert!(lab.placed(&f.pin) == f.zip);
}

#[test]
fn only_the_exact_bundle_is_the_paired_one() {
    let (lab, f) = (Lab::new("exact"), fixture());
    // the same Kiln version, built the same day from another commit: equal in SemVer precedence, another runtime
    let twin = release(KILN, KILN, "3333333", 0);
    assert_eq!(bundle::compare_versions(&twin.pin.version, &f.pin.version), std::cmp::Ordering::Equal);
    lab.import(&twin.zip);
    assert_eq!(rf::status(&lab.dirs, &f.pin).state, PairState::Missing);
    // the whole version, other bytes: a working bundle someone put there
    let same_name = release(KILN, KILN, "abc1234", 77);
    assert_eq!(same_name.pin.version, f.pin.version);
    lab.import(&same_name.zip);
    assert_eq!(rf::status(&lab.dirs, &f.pin).state, PairState::Different);
    assert_eq!(rf::ready(&lab.dirs, &f.pin).unwrap_err().code, ErrorCode::HashMismatch);
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    lab.get(&f.pin).unwrap();
    assert!(lab.placed(&f.pin) == f.zip);
    let aside: Vec<PathBuf> = std::fs::read_dir(lab.dirs.runtime().join("replaced")).unwrap().map(|e| e.unwrap().path()).collect();
    assert_eq!(aside.len(), 1);
    assert!(std::fs::read(&aside[0]).unwrap() == same_name.zip, "it is set aside, not lost");
    assert_eq!(bundle::list(&lab.dirs).unwrap().len(), 2, "and is not offered again");
    // damaged afterwards: noticed by the status and by the check before an install, and downloaded again
    let place = rf::place(&lab.dirs, &f.pin);
    let mut bytes = f.zip.clone();
    bytes[200] ^= 1;
    let aside = || std::fs::read_dir(lab.dirs.runtime().join("replaced")).unwrap().count();
    let downloaded = std::fs::metadata(&place).unwrap().modified().unwrap();
    std::fs::write(&place, &bytes).unwrap();
    std::fs::File::options().write(true).open(&place).unwrap().set_modified(downloaded).unwrap();
    assert_eq!(rf::ready(&lab.dirs, &f.pin).unwrap_err().code, ErrorCode::HashMismatch, "every byte is read before an install");
    lab.get(&f.pin).unwrap();
    assert!(lab.placed(&f.pin) == f.zip);
    assert_eq!(aside(), 1, "Kiln's own download went bad on the disk: the new one replaces it");
    // written by someone since, so not surely Kiln's: set aside even when it is damaged, each under its own name
    for n in 2..4 {
        std::fs::write(&place, &bytes).unwrap();
        assert_eq!(rf::status(&lab.dirs, &f.pin).state, PairState::Different);
        lab.get(&f.pin).unwrap();
        assert!(lab.placed(&f.pin) == f.zip);
        assert_eq!(aside(), n);
    }
}

#[test]
fn a_zip_imported_by_hand_is_the_paired_one_when_its_bytes_are_and_stays_the_players() {
    let (lab, f) = (Lab::new("by-hand"), fixture());
    lab.import(&f.zip);
    let s = rf::status(&lab.dirs, &f.pin);
    assert_eq!((s.state, s.downloaded), (PairState::Ready, false));
    assert_eq!(lab.get(&f.pin).unwrap().source, Source::Kept);
    assert!(lab.net.seen().is_empty());
    assert_eq!(lab.files(), [name_of(&f.pin)], "and it is not noted as a download");
}

#[test]
fn one_download_at_a_time_per_data_folder() {
    let (lab, f) = (Lab::new("two"), fixture());
    let work = lab.dirs.runtime().join(".download");
    std::fs::create_dir_all(&work).unwrap();
    let other = std::fs::File::create(work.join("lock")).unwrap();
    other.try_lock().unwrap();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!(e.code, ErrorCode::Busy, "{}", e.message);
    assert!(lab.net.seen().is_empty());
    drop(other);
    lab.get(&f.pin).unwrap();
}

#[test]
fn a_second_request_waits_for_the_running_download_and_takes_what_it_brought() {
    let (lab, f) = (Lab::new("wait"), fixture());
    let work = lab.dirs.runtime().join(".download");
    std::fs::create_dir_all(&work).unwrap();
    let other = std::fs::File::create(work.join("lock")).unwrap();
    other.try_lock().unwrap();
    let client = Client::new(rf::policy(), &lab.net, &rf::user_agent());
    // canceled while it waits: at once, and nothing was asked
    let mut p = Watch { cancel_at: Some(("already running", 0.0)), ..Default::default() };
    assert_eq!(rf::fetch_after_others(&lab.dirs, &f.pin, &client, &mut p).unwrap_err().code, ErrorCode::Canceled);
    // the other launcher finishes while this one waits
    let got = std::thread::scope(|s| {
        s.spawn(|| {
            std::thread::sleep(std::time::Duration::from_millis(600));
            lab.import(&f.zip);
            drop(other);
        });
        let mut p = Watch::default();
        let got = rf::fetch_after_others(&lab.dirs, &f.pin, &client, &mut p).unwrap();
        assert!(p.reports.iter().any(|(_, m)| m.contains("already running")), "{:?}", p.reports);
        got
    });
    assert_eq!((got.source, got.fetched), (Source::Kept, 0));
    assert!(lab.net.seen().is_empty());
}

#[test]
fn a_zip_by_hand_with_the_paired_version_must_be_the_paired_runtime() {
    let (lab, f) = (Lab::new("by-hand-wrong"), fixture());
    let give = |zip: &[u8]| {
        let p = lab.tmp.0.join("given.zip");
        std::fs::write(&p, zip).unwrap();
        rf::import_by_hand(&lab.dirs, &f.pin, &p)
    };
    // a working bundle that calls itself the same version
    let same_name = release_at(&lab.tmp.0.join("other"), KILN, KILN, "abc1234", EPOCH, 77);
    assert_eq!(same_name.pin.version, f.pin.version);
    let e = give(&same_name.zip).unwrap_err();
    assert_eq!((e.code, why(&e)), (ErrorCode::HashMismatch, "wrongFile".to_string()));
    assert!(e.message.contains(&f.pin.zip.urls[0]), "{}", e.message);
    assert!(lab.files().is_empty(), "{:?}", lab.files());
    // the right one, and a runtime of another version
    assert_eq!(give(&f.zip).unwrap().version, f.pin.version);
    assert_eq!(rf::status(&lab.dirs, &f.pin).state, PairState::Ready);
    let older = release("0.2.0-dev.98.1", "0.2.0-dev.98.1", "1111111", 50);
    assert_eq!(give(&older.zip).unwrap().version, older.pin.version);
}

#[test]
fn what_is_in_use_is_every_games_and_servers_runtime_or_unknown() {
    let lab = Lab::new("in-use");
    let folder = |name: &str, version: Option<&str>| {
        let dir = lab.tmp.0.join(name);
        std::fs::create_dir_all(dir.join("kiln")).unwrap();
        if let Some(v) = version {
            std::fs::write(dir.join("kiln/.install.json"), format!(r#"{{ "format": 1, "installId": "x", "installed": "2026-12-20T00:00:00Z",
                "runtime": {{ "version": "{v}", "components": ["core"] }}, "side": "client", "files": [], "replaced": [] }}"#)).unwrap();
        }
        dir
    };
    let record = |id: &str, dir: &Path, copy: Option<&str>| {
        std::fs::create_dir_all(lab.dirs.installs()).unwrap();
        let receipt = copy.map(|v| serde_json::json!({ "runtime": { "version": v } }));
        std::fs::write(lab.dirs.installs().join(format!("{id}.json")), serde_json::json!({ "format": 1, "receipt": receipt, "install": {
            "id": id, "kind": "client", "path": dir, "exe": "enshrouded.exe", "appId": 1203620, "library": null, "platform": "proton",
            "prefix": null, "buildId": null, "exeSha256": null, "steamFlavor": null, "pathMode": "copy", "source": "manual" } }).to_string()).unwrap();
    };
    let versions = |servers: &[PathBuf]| rf::in_use(&lab.dirs, servers).map(|s| s.into_iter().collect::<Vec<_>>());
    assert_eq!(versions(&[]), Some(vec![]), "no game yet");
    record("g-1", &folder("one", Some("0.2.0-dev.1+a")), None);
    record("g-2", &folder("without-kiln", None), None);
    // a drive that is not there: the record's copy of the receipt says what the game has
    record("g-3", &lab.tmp.0.join("unplugged"), Some("0.2.0-dev.3+c"));
    let server = folder("server", Some("0.2.0-dev.2+b"));
    assert_eq!(versions(std::slice::from_ref(&server)), Some(vec!["0.2.0-dev.1+a".into(), "0.2.0-dev.2+b".into(), "0.2.0-dev.3+c".into()]));
    // what cannot be read is unknown, not nothing
    assert_eq!(versions(&[lab.tmp.0.join("no-server")]), None);
    std::fs::write(server.join("kiln/.install.json"), "{").unwrap();
    assert_eq!(versions(&[server]), None);
    std::fs::write(lab.dirs.installs().join("g-4.json"), "{").unwrap();
    assert_eq!(versions(&[]), None);
}

#[test]
fn a_disk_without_room_is_refused_before_anything_is_fetched() {
    let (lab, f) = (Lab::new("room"), fixture());
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let e = fetch::with_free_space_for_tests(Some(1 << 20), || lab.get(&f.pin)).unwrap_err();
    assert_eq!((e.code, why(&e)), (ErrorCode::Refused, "full".to_string()));
    assert!(e.message.starts_with("The disk with Kiln's data folder has 1.0 MB free.") || e.message.contains("free. Downloading Kiln"), "{}", e.message);
    assert!(lab.net.seen().is_empty());
    fetch::with_free_space_for_tests(None, || lab.get(&f.pin)).unwrap();
}

#[cfg(unix)]
#[test]
fn a_link_in_the_way_is_refused_and_never_followed() {
    let (lab, f) = (Lab::new("link"), fixture());
    let elsewhere = lab.tmp.0.join("elsewhere");
    std::fs::create_dir_all(&elsewhere).unwrap();
    std::fs::create_dir_all(lab.dirs.runtime()).unwrap();
    std::os::unix::fs::symlink(&elsewhere, lab.dirs.runtime().join(".download")).unwrap();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!((e.code, why(&e)), (ErrorCode::Refused, "inTheWay".to_string()));
    assert_eq!(std::fs::read_dir(&elsewhere).unwrap().count(), 0);
    assert!(lab.net.seen().is_empty());
}

#[test]
fn cleaning_removes_only_kilns_own_downloads_that_nothing_uses() {
    let lab = Lab::new("clean");
    let get = |r: &Release| {
        lab.net.on(&r.pin.pack.urls[0], &[Answer::Serve(r.pack.clone())]);
        lab.get(&r.pin).unwrap();
    };
    let v: Vec<Release> = (1..=7).map(|n| {
        let kiln = format!("0.2.0-dev.90.{n}");
        release(&kiln, &kiln, "abcdef0", n * 10)
    }).collect();
    // 1: imported by hand. 2, 3, 4, 5: downloaded. 3 is then replaced by hand under the same name. 4 is a game's
    lab.import(&v[0].zip);
    for r in &v[1..5] {
        get(r);
    }
    let by_hand = release("0.2.0-dev.90.3", "0.2.0-dev.90.3", "abcdef0", 500);
    lab.import(&by_hand.zip);
    get(&v[5]);
    let in_use = BTreeSet::from([v[3].pin.version.clone()]);
    // another launcher's pin that is not downloaded: nothing goes on its account
    assert!(rf::clean(&lab.dirs, &v[6].pin, &in_use).unwrap().is_empty());
    assert_eq!(bundle::list(&lab.dirs).unwrap().len(), 6);

    assert_eq!(rf::clean(&lab.dirs, &v[5].pin, &in_use).unwrap(), [v[1].pin.version.clone()]);
    let left: Vec<String> = bundle::list(&lab.dirs).unwrap().into_iter().map(|b| b.kiln).collect();
    assert_eq!(left, ["0.2.0-dev.90.6", "0.2.0-dev.90.5", "0.2.0-dev.90.4", "0.2.0-dev.90.3", "0.2.0-dev.90.1"],
        "the paired and the one before, a game's, and the two put there by hand");
    assert!(lab.placed(&by_hand.pin) == by_hand.zip);
    // the game went on: its old runtime goes the next time
    assert_eq!(rf::clean(&lab.dirs, &v[5].pin, &BTreeSet::new()).unwrap(), [v[3].pin.version.clone()]);
    assert!(rf::clean(&lab.dirs, &v[5].pin, &BTreeSet::new()).unwrap().is_empty());
    // what the player imports is theirs, also when it is the very file Kiln downloaded before: through the launcher with
    // the pairing (5), or through one that knows nothing of the notes (4, downloaded again)
    get(&v[3]);
    let zip = lab.tmp.0.join("from the player.zip");
    std::fs::write(&zip, &v[4].zip).unwrap();
    rf::import_by_hand(&lab.dirs, &v[5].pin, &zip).unwrap();
    std::thread::sleep(std::time::Duration::from_millis(20));
    lab.import(&v[3].zip);
    get(&v[6]);
    assert!(rf::clean(&lab.dirs, &v[6].pin, &BTreeSet::new()).unwrap().is_empty());
    assert!(lab.placed(&v[4].pin) == v[4].zip && lab.placed(&v[3].pin) == v[3].zip);
    // a note that cannot be read removes nothing
    get(&v[6]);
    std::fs::write(lab.dirs.runtime().join("fetched.json"), "{").unwrap();
    assert!(rf::clean(&lab.dirs, &v[6].pin, &BTreeSet::new()).unwrap().is_empty());
}

// ---------------------------------------------------------------- the player's bad day

fn work_of(lab: &Lab, pin: &RuntimePin) -> PathBuf {
    lab.dirs.runtime().join(".download").join(&pin.pack.sha256[..16])
}

struct Canceled(Arc<AtomicBool>);

impl Progress for Canceled {
    fn report(&mut self, _: Option<f32>, _: &str) {}

    fn canceled(&self) -> bool {
        self.0.load(Ordering::SeqCst)
    }
}

#[test]
fn cancel_while_the_connection_hangs_is_a_cancel_and_asks_no_other_address() {
    let (lab, f, flag) = (Lab::new("hang"), fixture(), Arc::new(AtomicBool::new(false)));
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Hang(flag.clone())]).on(&f.pin.pack.urls[1], &[Answer::Serve(f.pack.clone())]);
    let e = lab.get_with(&f.pin, &mut Canceled(flag)).unwrap_err();
    assert_eq!(e.code, ErrorCode::Canceled, "{}", e.message);
    assert_eq!(lab.net.seen().len(), 1);
}

/// A connection that comes up (or not) and then gives nothing, as after a sleep or behind a firewall that drops
/// packets. It is given up long after any test would end.
struct Silent {
    first: Vec<u8>,
    /// The request's thread ended.
    over: Arc<AtomicBool>,
}

impl Transport for Silent {
    fn exchange(&self, _: WireRequest) -> kiln_manage::Result<Response> {
        panic!("a runtime download streams")
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
        for c in self.first.chunks(1000) {
            sink.write_all(c)?;
        }
        std::thread::sleep(std::time::Duration::from_secs(5));
        self.over.store(true, Ordering::SeqCst);
        Err(net::network_error(&req.url))
    }
}

#[test]
fn cancel_ends_a_download_at_once_also_while_the_connection_gives_nothing() {
    /// The player presses Cancel half a second after the download began.
    struct Soon(std::time::Instant, Vec<String>);
    impl Progress for Soon {
        fn report(&mut self, _: Option<f32>, message: &str) {
            self.1.push(message.into());
        }
        fn canceled(&self) -> bool {
            self.0.elapsed() > std::time::Duration::from_millis(500)
        }
    }
    let f = fixture();
    for arrives in [0, 10_000] {
        let (lab, over) = (Lab::new("silent"), Arc::new(AtomicBool::new(false)));
        let net = rf::Cancelable::new(Arc::new(Silent { first: f.pack[..arrives].to_vec(), over: over.clone() }));
        let (client, mut p) = (Client::new(rf::policy(), &net, &rf::user_agent()), Soon(std::time::Instant::now(), Vec::new()));
        let e = rf::fetch(&lab.dirs, &f.pin, &client, &mut p).unwrap_err();
        assert_eq!(e.code, ErrorCode::Canceled, "{}", e.message);
        assert!(p.0.elapsed() < std::time::Duration::from_secs(3) && !over.load(Ordering::SeqCst), "it waited for the connection: {:?}", p.0.elapsed());
        assert!(p.1.iter().any(|m| m.starts_with("Downloading Kiln ")), "the wait is shown, so its Cancel is: {:?}", p.1);
        // what arrived is there for the next try, also while that connection is still open
        assert_eq!(rf::status(&lab.dirs, &f.pin).arrived, arrives as u64);
        lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
        lab.get(&f.pin).unwrap();
        assert_eq!(lab.net.seen()[0].range().map(str::to_string), (arrives > 0).then(|| format!("bytes={arrives}-")));
        assert!(lab.placed(&f.pin) == f.zip);
    }
}

#[test]
fn a_download_through_a_thread_of_its_own_is_the_same_download() {
    let (lab, f) = (Lab::new("thread"), fixture());
    let net = Arc::new(Net::default());
    net.on(&f.pin.pack.urls[0], &[Answer::Cut(f.pack.clone(), 30_000)]).on_github(&f.pin.pack.urls[1], &[Answer::Serve(f.pack.clone())]);
    let through = rf::Cancelable::new(net.clone());
    let got = rf::fetch(&lab.dirs, &f.pin, &Client::new(rf::policy(), &through, &rf::user_agent()), &mut NoProgress).unwrap();
    assert_eq!((got.source, got.fetched), (Source::Pack, f.pack.len() as u64));
    assert!(lab.placed(&f.pin) == f.zip);
    assert_eq!(net.seen().last().unwrap().range(), Some("bytes=30000-"));
}

/// A hotel's or a company's network that answers every address with a page of its own.
#[test]
fn a_page_instead_of_the_file_installs_nothing_and_says_what_to_do() {
    let f = fixture();
    let page = b"<!doctype html><title>Sign in to the Wi-Fi</title>".repeat(20);
    for arrived in [0, 10_000] {
        let lab = Lab::new("page");
        let old = lab.import(&release("0.2.0-dev.98.1", "0.2.0-dev.98.1", "1111111", 50).zip);
        if arrived > 0 {
            lab.net.on(&f.pin.pack.urls[0], &[Answer::Cut(f.pack.clone(), arrived)]);
            lab.get(&f.pin).unwrap_err();
        }
        for url in f.pin.pack.urls.iter().chain(&f.pin.zip.urls) {
            lab.net.on(url, &[Answer::IgnoreRange(page.clone())]);
        }
        let e = lab.get(&f.pin).unwrap_err();
        assert_eq!((e.code, why(&e)), (ErrorCode::Network, "unavailable".to_string()));
        assert!(e.message.contains("Nothing was installed.") && e.message.contains(&f.pin.zip.name) && e.message.contains("Runtime page"), "{}", e.message);
        assert_eq!(bundle::list(&lab.dirs).unwrap(), [old]);
        // signed in: the same press works
        lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
        lab.get(&f.pin).unwrap();
        assert!(lab.placed(&f.pin) == f.zip);
    }
}

#[test]
fn a_file_an_antivirus_takes_away_is_said_in_plain_words_and_the_next_try_works() {
    let (lab, f) = (Lab::new("taken"), fixture());
    let part = work_of(&lab, &f.pin).join(format!("{}.part", f.pin.pack.name));
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Then(f.pack.clone(), |p| std::fs::remove_file(p).unwrap(), part), Answer::Serve(f.pack.clone())]);
    let e = lab.get(&f.pin).unwrap_err();
    assert_eq!(why(&e), "gone");
    assert!(e.message.contains("antivirus") && e.message.contains("Nothing was installed.") && e.message.contains("try again"), "{}", e.message);
    assert!(bundle::list(&lab.dirs).unwrap().is_empty());
    lab.get(&f.pin).unwrap();
    assert!(lab.placed(&f.pin) == f.zip);
}

/// A folder where a file has to go stands in for a disk or a data folder that cannot be written, on every system and
/// also for an administrator.
#[test]
fn a_disk_that_cannot_be_written_names_the_folder_and_what_to_check() {
    let f = fixture();
    for (what, way) in [("making the zip", format!("{}/{}.made", &f.pin.pack.sha256[..16], f.pin.zip.name)), ("before the download", "lock".to_string())] {
        let lab = Lab::new("unwritable");
        lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
        let way = lab.dirs.runtime().join(".download").join(way);
        std::fs::create_dir_all(way.join("in the way")).unwrap();
        let e = lab.get(&f.pin).unwrap_err();
        assert_eq!(why(&e), "unwritable", "{what}");
        assert!(e.message.starts_with("Kiln could not write its download into ") && e.message.contains(".download"), "{what}: {}", e.message);
        assert!(e.message.contains("Nothing was installed.") && e.message.contains("try again"), "{what}: {}", e.message);
        assert!(bundle::list(&lab.dirs).unwrap().is_empty(), "{what}");
        std::fs::remove_dir_all(&way).unwrap();
        lab.get(&f.pin).unwrap();
        assert!(lab.placed(&f.pin) == f.zip, "{what}");
    }
}

/// An antivirus reads a file that was just written, and Windows lets nobody rename it meanwhile.
#[cfg(windows)]
#[test]
fn a_file_an_antivirus_holds_for_a_moment_is_waited_for() {
    use std::os::windows::fs::OpenOptionsExt;
    let (lab, f) = (Lab::new("held"), fixture());
    let part = work_of(&lab, &f.pin).join(format!("{}.part", f.pin.pack.name));
    let hold = |p: &Path| {
        // FILE_SHARE_READ | FILE_SHARE_WRITE, no FILE_SHARE_DELETE
        let held = std::fs::File::options().read(true).share_mode(3).open(p).unwrap();
        std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(700));
            drop(held);
        });
    };
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Then(f.pack.clone(), hold, part)]);
    lab.get(&f.pin).unwrap();
    assert!(lab.placed(&f.pin) == f.zip);
}

#[test]
fn a_launcher_closed_at_any_moment_leaves_nothing_the_next_start_cannot_finish() {
    let f = fixture();
    let (pack, zip) = (f.pin.pack.name.clone(), f.pin.zip.name.clone());
    let half = f.zip[..f.zip.len() / 2].to_vec();
    type Left = Vec<(String, Vec<u8>)>;
    let cases: Vec<(&str, Left, bool)> = vec![
        ("while the zip is made", vec![(pack.clone(), f.pack.clone()), (format!("{zip}.made"), half)], false),
        ("before the zip is moved", vec![(pack.clone(), f.pack.clone()), (zip.clone(), f.zip.clone())], false),
        ("before the note is written", vec![(pack, f.pack.clone())], true),
    ];
    for (when, left, placed) in cases {
        let lab = Lab::new("closed");
        let work = work_of(&lab, &f.pin);
        std::fs::create_dir_all(&work).unwrap();
        for (name, data) in left {
            std::fs::write(work.join(name), data).unwrap();
        }
        if placed {
            std::fs::write(rf::place(&lab.dirs, &f.pin), &f.zip).unwrap();
        }
        lab.get(&f.pin).unwrap_or_else(|e| panic!("{when}: {}", e.message));
        assert!(lab.net.seen().is_empty(), "{when}: what is there is not fetched again");
        assert!(lab.placed(&f.pin) == f.zip, "{when}");
        assert!(!work.exists(), "{when}: the unfinished files are gone");
    }
}

// ---------------------------------------------------------------- what is trusted and what is kept

/// `<data>/runtime/` can hold a second zip that says it is the same version, under any name.
#[test]
fn the_checked_file_is_the_one_that_is_used() {
    let (lab, f) = (Lab::new("copy"), fixture());
    let other = release_at(&lab.tmp.0.join("other"), KILN, KILN, "abc1234", EPOCH + 600, 77);
    assert_eq!(other.pin.version, f.pin.version, "built ten minutes later, so it is listed first");
    std::fs::create_dir_all(lab.dirs.runtime()).unwrap();
    std::fs::write(lab.dirs.runtime().join("kiln-runtime (1).zip"), &other.zip).unwrap();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let place = rf::place(&lab.dirs, &f.pin);
    for source in [Source::Pack, Source::Kept] {
        let got = lab.get(&f.pin).unwrap();
        assert_eq!((got.source, got.bundle.file, got.bundle.sha256), (source, place.clone(), f.pin.zip.sha256.clone()));
    }
    assert_eq!(bundle::find(&lab.dirs, &f.pin.version).unwrap().file, place, "what an install looks up by the version");
    // Windows has one file for both spellings, so a folder can list the checked file in other letters
    let mut listed = [other.pin.bundle(Path::new("kiln-runtime (1).zip")), f.pin.bundle(Path::new(&name_of(&f.pin).to_ascii_uppercase()))];
    for _ in 0..2 {
        assert_eq!(bundle::named(&listed, &f.pin.version).unwrap().sha256, f.pin.zip.sha256);
        listed.reverse();
    }
}

/// The check and the install each open the file by its path: what is there in between can be another one.
#[test]
fn a_file_changed_between_the_check_and_the_install_is_not_installed() {
    let (lab, f) = (Lab::new("swap"), fixture());
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    let game = lab.tmp.0.join("game");
    std::fs::create_dir_all(&game).unwrap();
    std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
    let g = kiln_manage::game::GameInstall {
        id: "g".into(), kind: kiln_manage::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID,
        library: None, platform: kiln_manage::game::Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
        path_mode: kiln_manage::game::PathMode::Copy, source: "manual".into(),
    };
    let put_in = |checked: &bundle::RuntimeManifest, file: &Path| {
        let options = kiln_manage::install::InstallOptions { checked: Some(Box::new(checked.clone())), ..Default::default() };
        kiln_manage::install::install(&lab.dirs, &g, file, &options, &mut NoProgress)
    };
    let place = rf::place(&lab.dirs, &f.pin);
    // a whole runtime that says it is the same version; a file that is none; none at all
    let twin = release(KILN, KILN, "abc1234", 77);
    assert_eq!(twin.pin.version, f.pin.version);
    for (what, now) in [("another build", Some(twin.zip.clone())), ("no runtime", Some(b"not a zip".to_vec())), ("gone", None)] {
        let got = lab.get(&f.pin).unwrap();
        match now {
            Some(bytes) => std::fs::write(&place, bytes).unwrap(),
            None => std::fs::remove_file(&place).unwrap(),
        }
        let e = put_in(&got.manifest, &got.bundle.file).expect_err(what);
        assert_eq!((e.code, why(&e)), (ErrorCode::HashMismatch, "changed".to_string()), "{what}: {}", e.message);
        assert!(e.message.contains("Nothing was installed. Try again."), "{what}: {}", e.message);
        assert!(!game.join("dinput8.dll").exists() && !game.join("kiln/.install.json").exists(), "{what}");
    }
    // and the next press downloads it again and installs it
    let got = lab.get(&f.pin).unwrap();
    assert_eq!(put_in(&got.manifest, &got.bundle.file).unwrap().runtime.sha256.as_deref(), Some(f.pin.zip.sha256.as_str()));
}

/// A full disk while the zip is made is the disk, not a pack this machine cannot use: the pack stays and the larger zip
/// is not fetched to the same disk.
#[cfg(target_os = "linux")]
#[test]
fn a_disk_that_fills_up_while_the_zip_is_made_is_said_as_the_disk() {
    let (t, f) = (tmp("full"), fixture());
    let pack = t.0.join("pack");
    std::fs::write(&pack, &f.pack).unwrap();
    let out = t.0.join("out.zip");
    std::os::unix::fs::symlink("/dev/full", &out).unwrap();
    let e = rp::rebuild_zip(&pack, &f.pin, &out, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Io, "{}", e.message);
    assert!(std::fs::symlink_metadata(&out).is_err() && Path::new("/dev/full").exists());
}

#[cfg(unix)]
#[test]
fn a_link_where_the_zip_is_made_is_not_written_through() {
    let (lab, f) = (Lab::new("made-link"), fixture());
    let (work, mine) = (work_of(&lab, &f.pin), lab.tmp.0.join("mine.txt"));
    std::fs::create_dir_all(&work).unwrap();
    std::fs::write(&mine, b"mine").unwrap();
    std::os::unix::fs::symlink(&mine, work.join(format!("{}.made", f.pin.zip.name))).unwrap();
    lab.net.on(&f.pin.pack.urls[0], &[Answer::Serve(f.pack.clone())]);
    lab.get(&f.pin).unwrap();
    assert!(lab.placed(&f.pin) == f.zip);
    assert_eq!(std::fs::read(&mine).unwrap(), b"mine");
}

#[test]
fn notes_a_newer_launcher_wrote_are_left_alone_and_remove_nothing() {
    let lab = Lab::new("newer-notes");
    let v: Vec<Release> = (1..=4).map(|n| {
        let kiln = format!("0.2.0-dev.90.{n}");
        release(&kiln, &kiln, "abcdef0", n * 10)
    }).collect();
    for r in &v {
        lab.net.on(&r.pin.pack.urls[0], &[Answer::Serve(r.pack.clone())]);
    }
    for r in &v[..3] {
        lab.get(&r.pin).unwrap();
    }
    let ledger = lab.dirs.runtime().join("fetched.json");
    let newer = std::fs::read_to_string(&ledger).unwrap().replacen("\"format\": 1", "\"format\": 2", 1);
    assert!(newer.contains("\"format\": 2"), "{newer}");
    std::fs::write(&ledger, &newer).unwrap();
    lab.get(&v[3].pin).unwrap();
    assert!(rf::clean(&lab.dirs, &v[3].pin, &BTreeSet::new()).unwrap().is_empty());
    let given = lab.tmp.0.join("given.zip");
    std::fs::write(&given, &v[0].zip).unwrap();
    rf::import_by_hand(&lab.dirs, &v[3].pin, &given).unwrap();
    assert_eq!(std::fs::read_to_string(&ledger).unwrap(), newer);
    assert_eq!(bundle::list(&lab.dirs).unwrap().len(), 4);
}

/// Windows file names have no case: a note in other letters names the same file.
#[test]
fn a_note_in_other_letters_does_not_remove_a_runtime_in_use() {
    let lab = Lab::new("letters");
    let v: Vec<Release> = (1..=4).map(|n| {
        let kiln = format!("0.2.0-dev.90.{n}");
        release(&kiln, &kiln, "abcdef0", n * 10)
    }).collect();
    for r in &v {
        lab.net.on(&r.pin.pack.urls[0], &[Answer::Serve(r.pack.clone())]);
        lab.get(&r.pin).unwrap();
    }
    let used = rf::place(&lab.dirs, &v[0].pin);
    let loud = v[0].pin.version.to_uppercase();
    let same = lab.dirs.runtime().join(bundle::file_name(&loud));
    if !same.exists() {
        std::fs::hard_link(&used, &same).unwrap(); // a system with case: the same file under the name in the note
    }
    let ledger = lab.dirs.runtime().join("fetched.json");
    std::fs::write(&ledger, std::fs::read_to_string(&ledger).unwrap().replace(&v[0].pin.version, &loud)).unwrap();
    // the second is old and nothing uses it; the first is a game's
    assert_eq!(rf::clean(&lab.dirs, &v[3].pin, &BTreeSet::from([v[0].pin.version.clone()])).unwrap(), [v[1].pin.version.clone()]);
    assert!(same.is_file() && used.is_file());
}
