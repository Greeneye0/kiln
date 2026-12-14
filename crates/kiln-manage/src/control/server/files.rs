//! Uploads and downloads (control-port.md sections 2.1 and 6).
//! - `PUT /v1/upload`: `Content-Length` required, `Kiln-Sha256` optional (checked when sent); the disk guard first
//!   (counting the uploads still arriving); streamed to `uploads/.<id>.part` (at least 16 KiB a minute), then renamed. Answers
//!   `{upload, bytes, sha256}`. An upload is kept 1 hour or until an op takes it ([`super::OpCtx::take_upload`]); only
//!   its uploader (that login, or that token) may take it, and one uploader has at most 64 waiting. Operator and owner.
//! - `GET /v1/download/<area>/<path>`: a file from a readable area, through the jail; `Range` works (one range), for
//!   resumes. `logs/<folder>/<file>`: the first part names the log folder.

use super::http::{Body, HttpError};
use super::limits::{UPLOAD_MIN_BYTES_PER_WINDOW, lock};
use super::{Caller, Core, OpError};
use crate::control::jail;
use crate::control::proto::{self, Area, Role, UploadOk, code};
use crate::Result;
use http_body_util::BodyExt;
use hyper::body::{Bytes, Frame, Incoming};
use hyper::header::{HeaderMap, HeaderValue};
use hyper::{Request, Response, StatusCode};
use sha2::Digest;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll};
use std::time::{Duration, Instant};
use tokio::io::AsyncWriteExt;

pub const UPLOAD_TTL: Duration = Duration::from_secs(3600);
/// Uploads one uploader may have waiting for an op (a bound on the table, not on sizes).
pub const UPLOADS_PER_UPLOADER: usize = 64;

struct Entry {
    user: String,
    path: PathBuf,
    bytes: u64,
    sha256: String,
    created: Instant,
}

/// The uploads waiting for an op.
pub struct Uploads {
    dir: PathBuf,
    map: Mutex<HashMap<String, Entry>>,
    /// Bytes of uploads still arriving: the disk guard counts them, so parallel uploads cannot each pass it alone.
    arriving: std::sync::atomic::AtomicU64,
}

/// An arriving upload's share of [`Uploads::arriving`], given back when dropped.
struct Arriving<'a> {
    uploads: &'a Uploads,
    /// What it added (a `Content-Length` near `u64::MAX` adds what is left, so the sum never wraps).
    bytes: u64,
}

/// An upload's files on the way (`.<id>.part`, then `<id>`): removed when dropped unless it was listed, also when
/// the request is dropped mid-way (a connection that ends, a shutdown), so no half-written file stays behind.
struct OnTheWay {
    part: PathBuf,
    done: PathBuf,
    listed: bool,
}

impl Drop for OnTheWay {
    fn drop(&mut self) {
        if !self.listed {
            let _ = std::fs::remove_file(&self.part);
            let _ = std::fs::remove_file(&self.done);
        }
    }
}

impl Drop for Arriving<'_> {
    fn drop(&mut self) {
        self.uploads.arriving.fetch_sub(self.bytes, std::sync::atomic::Ordering::SeqCst);
    }
}

/// An upload an op took. The file is deleted when this is dropped, unless the op moved it away first.
#[derive(Debug)]
pub struct UploadFile {
    pub path: PathBuf,
    pub bytes: u64,
    pub sha256: String,
}

impl Drop for UploadFile {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.path);
    }
}

impl Uploads {
    /// The uploads folder (0700); what a previous run left there is removed.
    pub fn open(dir: &Path) -> Result<Uploads> {
        super::make_private_dir(dir)?;
        if let Ok(rd) = std::fs::read_dir(dir) {
            for e in rd.flatten() {
                if e.file_type().is_ok_and(|t| t.is_file()) {
                    let _ = std::fs::remove_file(e.path());
                }
            }
        }
        Ok(Uploads { dir: dir.to_path_buf(), map: Mutex::new(HashMap::new()), arriving: std::sync::atomic::AtomicU64::new(0) })
    }

    /// Counts `bytes` as arriving; answers what the others already arriving hold.
    fn arrive(&self, bytes: u64) -> (Arriving<'_>, u64) {
        use std::sync::atomic::Ordering::SeqCst;
        let mut others = self.arriving.load(SeqCst);
        while let Err(now) = self.arriving.compare_exchange_weak(others, others.saturating_add(bytes), SeqCst, SeqCst) {
            others = now;
        }
        (Arriving { uploads: self, bytes: bytes.min(u64::MAX - others) }, others)
    }

    /// How many uploads `owner` has waiting.
    fn waiting(&self, owner: &str) -> usize {
        lock(&self.map).values().filter(|e| e.user == owner && e.created.elapsed() < UPLOAD_TTL).count()
    }

    pub fn dir(&self) -> &Path {
        &self.dir
    }

    fn add(&self, id: String, e: Entry) {
        lock(&self.map).insert(id, e);
    }

    /// Takes `id` for its uploader (once): `owner` is [`Caller::principal`].
    pub fn take(&self, owner: &str, id: &str) -> std::result::Result<UploadFile, OpError> {
        let mut map = lock(&self.map);
        match map.get(id) {
            Some(e) if e.user == owner && e.created.elapsed() < UPLOAD_TTL => {
                let e = map.remove(id).expect("found above");
                Ok(UploadFile { path: e.path, bytes: e.bytes, sha256: e.sha256 })
            }
            _ => Err(OpError::new(code::NOT_FOUND, "no such upload (they are kept 1 hour, for the login or token that sent them)")),
        }
    }

    /// Drops uploads older than 1 hour.
    pub fn sweep(&self) {
        let mut map = lock(&self.map);
        map.retain(|_, e| {
            let keep = e.created.elapsed() < UPLOAD_TTL;
            if !keep {
                let _ = std::fs::remove_file(&e.path);
            }
            keep
        });
    }

    pub fn len(&self) -> usize {
        lock(&self.map).len()
    }
}

/// `PUT /v1/upload`.
pub(crate) async fn upload(core: &Arc<Core>, caller: &Caller, req: Request<Incoming>) -> std::result::Result<Response<Body>, HttpError> {
    if caller.role < Role::Operator {
        return Err(HttpError::new(code::FORBIDDEN, "a viewer login may not upload"));
    }
    let len: u64 = req
        .headers()
        .get(hyper::header::CONTENT_LENGTH)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.trim().parse().ok())
        .ok_or_else(|| HttpError::new(code::LENGTH_REQUIRED, "Content-Length is required"))?;
    let want_sha = match req.headers().get(proto::SHA256_HEADER) {
        Some(v) => {
            let s = v.to_str().unwrap_or("").trim().to_ascii_lowercase();
            if s.len() != 64 || proto::unhex(&s).is_none() {
                return Err(HttpError::new(code::BAD_REQUEST, "Kiln-Sha256 is 64 hex characters"));
            }
            Some(s)
        }
        None => None,
    };
    let owner = caller.principal();
    if core.uploads.waiting(&owner) >= UPLOADS_PER_UPLOADER {
        return Err(HttpError::new(code::BUSY, format!("{UPLOADS_PER_UPLOADER} uploads are waiting for an op already; use or let them expire first")));
    }
    let dir = core.uploads.dir().to_path_buf();
    // the uploads still arriving count as written: two parallel uploads cannot each pass the guard alone
    let (_arriving, others) = core.uploads.arrive(len);
    {
        let d = crate::control::jail::open_dir_handle(&dir).map_err(|e| HttpError::new(code::INTERNAL, format!("the uploads folder: {}", e.kind())))?;
        core.disk_guard().check(&d, len.saturating_add(others)).map_err(|e| HttpError::from(OpError::from(e)))?;
    }
    let id = format!("up_{}", proto::hex(&crate::control::scram::random::<16>().map_err(|e| HttpError::new(code::INTERNAL, e.message))?));
    let mut files = OnTheWay { part: dir.join(format!(".{id}.part")), done: dir.join(&id), listed: false };
    let (part, done) = (files.part.clone(), files.done.clone());
    let mut open = tokio::fs::OpenOptions::new();
    open.write(true).create_new(true);
    #[cfg(unix)]
    open.mode(0o600);
    let mut f = open.open(&part).await.map_err(|e| HttpError::new(code::INTERNAL, format!("the uploads folder: {}", e.kind())))?;
    let mut body = req.into_body();
    let mut hasher = sha2::Sha256::new();
    let mut got = 0u64;
    // an upload sent a few bytes a minute would hold its connection and its share of the disk guard for good: each
    // window (60 s) must bring 16 KiB
    let window = core.cfg.limits.body_read;
    let mut window_end = tokio::time::Instant::now() + window;
    let mut in_window = 0u64;
    let result: std::result::Result<(), HttpError> = async {
        loop {
            let frame = tokio::select! {
                f = body.frame() => f,
                _ = tokio::time::sleep_until(window_end) => {
                    if in_window < UPLOAD_MIN_BYTES_PER_WINDOW {
                        return Err(HttpError::new(code::BAD_REQUEST, "the upload is too slow (under 16 KiB a minute)"));
                    }
                    // a removed login or token stops its upload (and the share of the disk guard it holds)
                    if !core.cred_in_use(&caller.cred) {
                        return Err(HttpError::new(code::AUTH_REQUIRED, "signed out"));
                    }
                    in_window = 0;
                    window_end += window;
                    continue;
                }
            };
            let Some(frame) = frame else { break };
            let frame = frame.map_err(|e| HttpError::new(code::BAD_REQUEST, format!("the upload broke off: {e}")))?;
            if let Ok(data) = frame.into_data() {
                in_window += data.len() as u64;
                got += data.len() as u64;
                if got > len {
                    return Err(HttpError::new(code::BAD_REQUEST, "more bytes than Content-Length"));
                }
                hasher.update(&data);
                f.write_all(&data).await.map_err(|e| HttpError::new(code::INTERNAL, format!("writing the upload: {}", e.kind())))?;
            }
        }
        if got != len {
            return Err(HttpError::new(code::BAD_REQUEST, format!("the upload broke off ({got} of {len} bytes)")));
        }
        f.flush().await.and(f.sync_all().await).map_err(|e| HttpError::new(code::INTERNAL, format!("writing the upload: {}", e.kind())))?;
        Ok(())
    }
    .await;
    drop(f);
    // a failure leaves nothing behind (`files` removes the part file)
    result?;
    let sha = proto::hex(&hasher.finalize());
    if want_sha.as_deref().is_some_and(|w| w != sha) {
        return Err(HttpError::new(code::HASH_MISMATCH, "the upload's SHA-256 is not Kiln-Sha256"));
    }
    tokio::fs::rename(&part, &done).await.map_err(|e| HttpError::new(code::INTERNAL, format!("the uploads folder: {}", e.kind())))?;
    core.uploads.add(id.clone(), Entry { user: owner, path: done, bytes: got, sha256: sha.clone(), created: Instant::now() });
    files.listed = true;
    let ok = UploadOk { upload: id, bytes: got, sha256: sha };
    Ok(super::http::json_response(200, &serde_json::to_value(ok).unwrap_or_default()))
}

/// `%XX` decoding of a URL path (no `+`). `None`: a bad escape or not UTF-8.
pub fn percent_decode(s: &str) -> Option<String> {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' {
            let h = std::str::from_utf8(b.get(i + 1..i + 3)?).ok()?;
            out.push(u8::from_str_radix(h, 16).ok()?);
            i += 3;
        } else {
            out.push(b[i]);
            i += 1;
        }
    }
    String::from_utf8(out).ok()
}

/// One `Range: bytes=...` against a length: `Ok(None)` for none, `Err` when unsatisfiable or not one range.
pub fn parse_range(h: Option<&str>, len: u64) -> std::result::Result<Option<(u64, u64)>, ()> {
    let Some(h) = h else { return Ok(None) };
    let spec = h.trim().strip_prefix("bytes=").ok_or(())?;
    if spec.contains(',') {
        return Err(());
    }
    let (a, b) = spec.split_once('-').ok_or(())?;
    let (a, b) = (a.trim(), b.trim());
    let (start, end) = if a.is_empty() {
        let n: u64 = b.parse().map_err(|_| ())?;
        if n == 0 {
            return Err(());
        }
        (len.saturating_sub(n), len.checked_sub(1).ok_or(())?)
    } else {
        let s: u64 = a.parse().map_err(|_| ())?;
        let e: u64 = if b.is_empty() { len.checked_sub(1).ok_or(())? } else { b.parse::<u64>().map_err(|_| ())?.min(len.saturating_sub(1)) };
        (s, e)
    };
    if start >= len || start > end {
        return Err(());
    }
    Ok(Some((start, end)))
}

/// `GET /v1/download/<area>/<path>`.
pub(crate) async fn download(core: &Arc<Core>, caller: &Caller, rest: &str, headers: &HeaderMap) -> std::result::Result<Response<Body>, HttpError> {
    let (area, rel) = rest.split_once('/').ok_or_else(|| HttpError::new(code::NOT_FOUND, "name an area and a path"))?;
    let area = Area::parse(area).ok_or_else(|| HttpError::new(code::NOT_FOUND, "no such area"))?;
    let rel = percent_decode(rel).ok_or_else(|| HttpError::new(code::BAD_REQUEST, "a bad %-escape in the path"))?;
    let (sub, rel) = if area == Area::Logs {
        let (sub, r) = rel.split_once('/').ok_or_else(|| HttpError::new(code::NOT_FOUND, "logs/<folder>/<file>"))?;
        if !proto::LOG_FOLDERS.contains(&sub) {
            return Err(HttpError::new(code::NOT_FOUND, "no such log folder"));
        }
        (Some(sub.to_string()), r.to_string())
    } else {
        (None, rel)
    };
    if !proto::may_read(caller.role, area, sub.as_deref()) {
        return Err(HttpError::new(code::FORBIDDEN, format!("a {} login may not download from {}", caller.role.as_str(), area.as_str())));
    }
    jail::check_rel(&rel).map_err(|e| HttpError::from(OpError::from(e)))?;
    let j = core.jail(area, sub.as_deref())?;
    let file = j.open_file(&rel).map_err(|e| HttpError::from(OpError::from(e)))?;
    let len = file.metadata().map_err(|e| HttpError::new(code::INTERNAL, e.to_string()))?.len();
    let range = parse_range(headers.get(hyper::header::RANGE).and_then(|v| v.to_str().ok()), len).map_err(|_| {
        let mut e = HttpError::new(code::RANGE, "the range is outside the file");
        e.body.detail = Some(serde_json::json!({"size": len}));
        e
    });
    let range = match range {
        Ok(r) => r,
        Err(e) => {
            let mut r = e.into_response();
            r.headers_mut().insert(hyper::header::CONTENT_RANGE, HeaderValue::from_str(&format!("bytes */{len}")).expect("ascii"));
            return Ok(r);
        }
    };
    let (start, count) = match range {
        Some((s, e)) => (s, e - s + 1),
        None => (0, len),
    };
    let mut std_file = file;
    if start > 0 {
        use std::io::Seek;
        std_file.seek(std::io::SeekFrom::Start(start)).map_err(|e| HttpError::new(code::INTERNAL, e.to_string()))?;
    }
    let body = FileBody {
        file: tokio::fs::File::from_std(std_file),
        left: count,
        buf: vec![0u8; 256 * 1024].into_boxed_slice(),
        who: Some((core.clone(), caller.cred.clone())),
        next_check: Instant::now() + CRED_CHECK,
    };
    let mut r = Response::new(BodyExt::boxed(body));
    *r.status_mut() = if range.is_some() { StatusCode::PARTIAL_CONTENT } else { StatusCode::OK };
    let h = r.headers_mut();
    h.insert(hyper::header::CONTENT_TYPE, HeaderValue::from_static("application/octet-stream"));
    h.insert(hyper::header::ACCEPT_RANGES, HeaderValue::from_static("bytes"));
    h.insert(hyper::header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
    h.insert(hyper::header::CONTENT_LENGTH, HeaderValue::from(count));
    if let Some((s, e)) = range {
        h.insert(hyper::header::CONTENT_RANGE, HeaderValue::from_str(&format!("bytes {s}-{e}/{len}")).expect("ascii"));
    }
    Ok(r)
}

/// How often a download checks that its login or token is still good.
const CRED_CHECK: Duration = Duration::from_secs(1);

/// A file's bytes from where it was opened, `left` of them.
struct FileBody {
    file: tokio::fs::File,
    left: u64,
    buf: Box<[u8]>,
    /// The caller: a removed login or token stops its download (checked every [`CRED_CHECK`]).
    who: Option<(Arc<Core>, super::Cred)>,
    next_check: Instant,
}

impl hyper::body::Body for FileBody {
    type Data = Bytes;
    type Error = std::io::Error;

    fn poll_frame(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Option<std::result::Result<Frame<Bytes>, std::io::Error>>> {
        let this = self.get_mut();
        if this.left == 0 {
            return Poll::Ready(None);
        }
        if let Some((core, cred)) = &this.who {
            let now = Instant::now();
            if now >= this.next_check {
                this.next_check = now + CRED_CHECK;
                if !core.cred_in_use(cred) {
                    return Poll::Ready(Some(Err(std::io::Error::new(std::io::ErrorKind::PermissionDenied, "signed out"))));
                }
            }
        }
        let want = this.left.min(this.buf.len() as u64) as usize;
        let mut rb = tokio::io::ReadBuf::new(&mut this.buf[..want]);
        match tokio::io::AsyncRead::poll_read(Pin::new(&mut this.file), cx, &mut rb) {
            Poll::Ready(Ok(())) => {
                let n = rb.filled().len();
                if n == 0 {
                    return Poll::Ready(Some(Err(std::io::Error::new(std::io::ErrorKind::UnexpectedEof, "the file got shorter"))));
                }
                this.left -= n as u64;
                Poll::Ready(Some(Ok(Frame::data(Bytes::copy_from_slice(rb.filled())))))
            }
            Poll::Ready(Err(e)) => Poll::Ready(Some(Err(e))),
            Poll::Pending => Poll::Pending,
        }
    }

    fn is_end_stream(&self) -> bool {
        self.left == 0
    }

    fn size_hint(&self) -> hyper::body::SizeHint {
        hyper::body::SizeHint::with_exact(self.left)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ranges() {
        assert_eq!(parse_range(None, 10), Ok(None));
        assert_eq!(parse_range(Some("bytes=0-4"), 10), Ok(Some((0, 4))));
        assert_eq!(parse_range(Some("bytes=5-"), 10), Ok(Some((5, 9))));
        assert_eq!(parse_range(Some("bytes=-3"), 10), Ok(Some((7, 9))));
        assert_eq!(parse_range(Some("bytes=8-100"), 10), Ok(Some((8, 9))));
        assert_eq!(parse_range(Some("bytes=-30"), 10), Ok(Some((0, 9))));
        for bad in ["bytes=10-", "bytes=5-4", "bytes=0-1,3-4", "items=0-1", "bytes=-0", "bytes=x-1"] {
            assert!(parse_range(Some(bad), 10).is_err(), "{bad}");
        }
        assert!(parse_range(Some("bytes=0-"), 0).is_err());
    }

    /// Uploads still arriving count for the disk guard: each sees what the others hold, and gives it back when done.
    #[test]
    fn arriving_uploads_are_counted() {
        let d = std::env::temp_dir().join(format!("km-ctl-arrive-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
        let u = Uploads::open(&d).unwrap();
        let (a, others) = u.arrive(10);
        assert_eq!(others, 0);
        let (b, others) = u.arrive(5);
        assert_eq!(others, 10);
        drop(a);
        assert_eq!(u.arrive(1).1, 5);
        drop(b);
        assert_eq!(u.arriving.load(std::sync::atomic::Ordering::SeqCst), 0);
        let _ = std::fs::remove_dir_all(&d);
    }

    /// A `Content-Length` near `u64::MAX` cannot wrap the count of bytes arriving (others would then pass the guard).
    #[test]
    fn arriving_bytes_never_wrap() {
        let d = std::env::temp_dir().join(format!("km-ctl-wrap-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
        let u = Uploads::open(&d).unwrap();
        let (a, _) = u.arrive(10);
        let (huge, others) = u.arrive(u64::MAX);
        assert_eq!(others, 10);
        assert_eq!(u.arrive(1).1, u64::MAX, "full, not wrapped");
        drop(huge);
        assert_eq!(u.arriving.load(std::sync::atomic::Ordering::SeqCst), 10);
        drop(a);
        assert_eq!(u.arriving.load(std::sync::atomic::Ordering::SeqCst), 0);
        // an upload dropped on the way leaves no file
        let w = OnTheWay { part: d.join(".up_x.part"), done: d.join("up_x"), listed: false };
        std::fs::write(&w.part, b"half").unwrap();
        drop(w);
        assert!(!d.join(".up_x.part").exists());
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn percent() {
        assert_eq!(percent_decode("a%20b/%C3%A9").as_deref(), Some("a b/é"));
        assert_eq!(percent_decode("%2e%2e/x").as_deref(), Some("../x"));
        assert_eq!(percent_decode("%zz"), None);
        assert_eq!(percent_decode("%4"), None);
        assert_eq!(percent_decode("%ff"), None);
    }
}
