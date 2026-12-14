//! `auth.json` (schema/control-auth.schema.json): the control port's logins (a verifier each, never a password), the
//! owner's script tokens (their SHA-256 only) and the secret behind unknown users' salts. Mode 0600, written whole
//! through a temporary file and a rename. control-port.md sections 3 and 8.

use super::proto::{self, Role, Verifier, ct_eq, hex, unhex};
use super::scram;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

pub const AUTH_FILE: &str = "auth.json";
pub const FORMAT: u32 = 1;
/// The owner's login name when the daemon makes it (`KILN_CONTROL_PASSWORD`, or a generated password).
pub const OWNER: &str = "owner";
/// A generated password: 24 characters in groups of 4 (`abcd-efgh-...`; the dashes are part of it), from an alphabet
/// without look-alikes (no 0/o, 1/l/i): about 119 bits.
pub const GENERATED_CHARS: usize = 24;
/// The most logins, and the most tokens, a server keeps: `auth.json`, the session table (32 a login) and each token
/// check stay bounded whatever an owner's script does.
pub const MAX_USERS: usize = 256;
pub const MAX_TOKENS: usize = 256;
const ALPHABET: &[u8] = b"23456789abcdefghjkmnpqrstuvwxyz";

/// How a login's password was set.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Origin {
    /// `KILN_CONTROL_PASSWORD(_FILE)`: set again at every start.
    Env,
    /// Made by the daemon and shown once (`control-password.txt` until the owner changes it).
    Generated,
    /// From a client's verifier (`host.user_add`, `host.user_set_verifier`).
    #[default]
    Set,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UserRecord {
    pub name: String,
    pub role: Role,
    pub verifier: Verifier,
    #[serde(default)]
    pub origin: Origin,
    pub created: String,
    pub changed: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TokenRecord {
    /// 16 hex characters: `kct_<id>_...`.
    pub id: String,
    pub name: String,
    pub role: Role,
    /// SHA-256 (hex) of the whole bearer string.
    pub sha256: String,
    pub created: String,
    #[serde(default)]
    pub last_used: Option<String>,
}

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AuthFile {
    pub format: u32,
    /// 32 bytes, hex: unknown users' salts are `HMAC(secret, "salt\n" + user)`, so they look like real ones and stay
    /// the same across restarts.
    pub secret: String,
    #[serde(default)]
    pub users: Vec<UserRecord>,
    #[serde(default)]
    pub tokens: Vec<TokenRecord>,
}

/// Never prints the secret (a `{:?}` in a log line must not leak it).
impl std::fmt::Debug for AuthFile {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("AuthFile").field("format", &self.format).field("secret", &"<secret>").field("users", &self.users).field("tokens", &self.tokens).finish()
    }
}

/// The public view of a login (`host.users`): no verifier.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UserInfo {
    pub name: String,
    pub role: Role,
    pub origin: Origin,
    pub created: String,
    pub changed: String,
}

/// The public view of a token (`host.tokens`): no hash.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TokenInfo {
    pub id: String,
    pub name: String,
    pub role: Role,
    pub created: String,
    pub last_used: Option<String>,
}

pub struct AuthStore {
    path: PathBuf,
    data: AuthFile,
}

impl AuthStore {
    /// Reads `path`, or starts an empty store with a fresh secret (written at the first [`AuthStore::save`]). A file
    /// that is not this format is an error, never replaced.
    pub fn open(path: &Path) -> Result<AuthStore> {
        let data = match std::fs::read(path) {
            Ok(bytes) => {
                let data: AuthFile = serde_json::from_slice(&bytes).map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", path.display())))?;
                if data.format != FORMAT {
                    return Err(Error::new(ErrorCode::Schema, format!("{}: format {} (this Kiln reads {FORMAT})", path.display(), data.format)));
                }
                if unhex(&data.secret).map(|s| s.len()) != Some(32) {
                    return Err(Error::new(ErrorCode::Schema, format!("{}: the secret is not 32 bytes of hex", path.display())));
                }
                data
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                AuthFile { format: FORMAT, secret: hex(&scram::random::<32>()?), users: Vec::new(), tokens: Vec::new() }
            }
            Err(e) => return Err(Error::new(ErrorCode::Io, format!("{}: {e}", path.display()))),
        };
        Ok(AuthStore { path: path.to_path_buf(), data })
    }

    /// Writes the file: owner-only (0600 on Unix), through a temporary file and a rename.
    pub fn save(&self) -> Result<()> {
        let text = serde_json::to_vec_pretty(&self.data)?;
        write_private(&self.path, &text)
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn file(&self) -> &AuthFile {
        &self.data
    }

    pub fn secret(&self) -> scram::Key {
        scram::key_from_hex(&self.data.secret).expect("checked at open")
    }

    pub fn user(&self, name: &str) -> Option<&UserRecord> {
        self.data.users.iter().find(|u| u.name == name)
    }

    pub fn users(&self) -> Vec<UserInfo> {
        self.data.users.iter().map(|u| UserInfo { name: u.name.clone(), role: u.role, origin: u.origin, created: u.created.clone(), changed: u.changed.clone() }).collect()
    }

    pub fn has_owner(&self) -> bool {
        self.data.users.iter().any(|u| u.role == Role::Owner)
    }

    pub fn add_user(&mut self, name: &str, role: Role, verifier: Verifier) -> Result<()> {
        if !proto::valid_user_name(name) {
            return Err(Error::invalid("a login name is 1 to 64 of A-Z a-z 0-9 . _ - (not starting with . or -)"));
        }
        verifier.check().map_err(Error::invalid)?;
        if self.user(name).is_some() {
            return Err(Error::new(ErrorCode::AlreadyExists, format!("the login {name:?} exists")));
        }
        if self.data.users.len() >= MAX_USERS {
            return Err(Error::new(ErrorCode::Refused, format!("a server has at most {MAX_USERS} logins; remove one first")));
        }
        let now = crate::util::now_rfc3339();
        self.data.users.push(UserRecord { name: name.into(), role, verifier, origin: Origin::Set, created: now.clone(), changed: now });
        Ok(())
    }

    /// A new verifier for a login. Answers the login's origin before the change (a `Generated` password's file is
    /// then the caller's to delete).
    pub fn set_verifier(&mut self, name: &str, verifier: Verifier, origin: Origin) -> Result<Origin> {
        verifier.check().map_err(Error::invalid)?;
        let u = self.data.users.iter_mut().find(|u| u.name == name).ok_or_else(|| Error::not_found(format!("no login {name:?}")))?;
        let was = u.origin;
        u.verifier = verifier;
        u.origin = origin;
        u.changed = crate::util::now_rfc3339();
        Ok(was)
    }

    /// Removes a login; the last owner stays (the host would be locked out).
    pub fn remove_user(&mut self, name: &str) -> Result<UserRecord> {
        let i = self.data.users.iter().position(|u| u.name == name).ok_or_else(|| Error::not_found(format!("no login {name:?}")))?;
        if self.data.users[i].role == Role::Owner && self.data.users.iter().filter(|u| u.role == Role::Owner).count() == 1 {
            return Err(Error::new(ErrorCode::Refused, "the last owner login cannot be removed"));
        }
        Ok(self.data.users.remove(i))
    }

    pub fn tokens(&self) -> Vec<TokenInfo> {
        self.data.tokens.iter().map(|t| TokenInfo { id: t.id.clone(), name: t.name.clone(), role: t.role, created: t.created.clone(), last_used: t.last_used.clone() }).collect()
    }

    /// Makes a token; answers its record and the bearer string, which is never stored and shown once. Names are
    /// unique: the audit log and `host.status` name a token's caller `token:<name>`.
    pub fn add_token(&mut self, name: &str, role: Role) -> Result<(TokenInfo, String)> {
        if name.trim().is_empty() || name.chars().count() > 64 || name.chars().any(char::is_control) {
            return Err(Error::invalid("a token's name is 1 to 64 characters"));
        }
        if self.data.tokens.iter().any(|t| t.name == name) {
            return Err(Error::new(ErrorCode::AlreadyExists, format!("a token named {name:?} exists (remove it first)")));
        }
        if self.data.tokens.len() >= MAX_TOKENS {
            return Err(Error::new(ErrorCode::Refused, format!("a server has at most {MAX_TOKENS} tokens; remove one first")));
        }
        let id = loop {
            let id = hex(&scram::random::<8>()?);
            if !self.data.tokens.iter().any(|t| t.id == id) {
                break id;
            }
        };
        let bearer = format!("{}{id}_{}", proto::TOKEN_PREFIX, b64url(&scram::random::<32>()?));
        let rec = TokenRecord { id: id.clone(), name: name.into(), role, sha256: crate::hash::sha256_hex(bearer.as_bytes()), created: crate::util::now_rfc3339(), last_used: None };
        let info = TokenInfo { id, name: rec.name.clone(), role, created: rec.created.clone(), last_used: None };
        self.data.tokens.push(rec);
        Ok((info, bearer))
    }

    pub fn remove_token(&mut self, id: &str) -> Result<()> {
        let n = self.data.tokens.len();
        self.data.tokens.retain(|t| t.id != id);
        if self.data.tokens.len() == n {
            return Err(Error::not_found(format!("no token {id:?}")));
        }
        Ok(())
    }

    /// The token a bearer string is, compared in constant time. `None`: not a token of this server.
    pub fn check_token(&self, bearer: &str) -> Option<&TokenRecord> {
        let rest = bearer.strip_prefix(proto::TOKEN_PREFIX)?;
        let (id, _) = rest.split_once('_')?;
        let want = crate::hash::sha256_hex(bearer.as_bytes());
        let rec = self.data.tokens.iter().find(|t| t.id == id)?;
        ct_eq(rec.sha256.as_bytes(), want.as_bytes()).then_some(rec)
    }

    /// Notes a token's use (kept to the minute, so a busy script does not rewrite the file on every call). Answers
    /// whether anything changed.
    pub fn touch_token(&mut self, id: &str) -> bool {
        let now = crate::util::now_rfc3339();
        // `YYYY-MM-DDTHH:MM`: by `get`, so a hand-edited value that is not ASCII cannot panic here
        let minute = |s: &str| s.get(..16).map(str::to_string).unwrap_or_else(|| s.to_string());
        match self.data.tokens.iter_mut().find(|t| t.id == id) {
            Some(t) if t.last_used.as_deref().map(minute) != Some(minute(&now)) => {
                t.last_used = Some(now);
                true
            }
            _ => false,
        }
    }

    /// `KILN_CONTROL_PASSWORD(_FILE)`: the owner login's password at every start (the environment wins). An unchanged
    /// password keeps its verifier (and salt); a changed one gets a new verifier. Answers whether the store changed.
    pub fn apply_env_password(&mut self, password: &str) -> Result<bool> {
        proto::check_password_rules(password).map_err(|why| Error::invalid(format!("KILN_CONTROL_PASSWORD: {why}")))?;
        if let Some(u) = self.user(OWNER) {
            if scram::verifier_matches(password, &u.verifier)? {
                if u.origin != Origin::Env || u.role != Role::Owner {
                    let u = self.data.users.iter_mut().find(|u| u.name == OWNER).expect("found above");
                    u.origin = Origin::Env;
                    u.role = Role::Owner;
                    return Ok(true);
                }
                return Ok(false);
            }
            let v = scram::new_verifier(password)?;
            let u = self.data.users.iter_mut().find(|u| u.name == OWNER).expect("found above");
            u.verifier = v;
            u.origin = Origin::Env;
            u.role = Role::Owner;
            u.changed = crate::util::now_rfc3339();
            return Ok(true);
        }
        let now = crate::util::now_rfc3339();
        self.data.users.push(UserRecord { name: OWNER.into(), role: Role::Owner, verifier: scram::new_verifier(password)?, origin: Origin::Env, created: now.clone(), changed: now });
        Ok(true)
    }

    /// With no owner login yet: makes the `owner` login with a generated password and answers it (to show once and
    /// write to the password file). `None`: an owner exists.
    pub fn ensure_owner(&mut self) -> Result<Option<String>> {
        if self.has_owner() {
            return Ok(None);
        }
        let password = generate_password()?;
        let v = scram::new_verifier(&password)?;
        let now = crate::util::now_rfc3339();
        self.data.users.retain(|u| u.name != OWNER);
        self.data.users.push(UserRecord { name: OWNER.into(), role: Role::Owner, verifier: v, origin: Origin::Generated, created: now.clone(), changed: now });
        Ok(Some(password))
    }
}

/// An unknown user's salt: `HMAC(secret, "salt\n" + user)`, first 16 bytes: stable, and like a real one.
pub fn fake_salt(secret: &scram::Key, user: &str) -> [u8; 16] {
    use hmac::{Hmac, KeyInit, Mac};
    let mut m = <Hmac<sha2::Sha256> as KeyInit>::new_from_slice(secret).expect("HMAC takes any key length");
    m.update(b"salt\n");
    m.update(user.as_bytes());
    let full = m.finalize().into_bytes();
    let mut out = [0u8; 16];
    out.copy_from_slice(&full[..16]);
    out
}

/// A strong password: 24 characters from [`ALPHABET`] (uniform, by rejection), in groups of 4 joined by `-`.
pub fn generate_password() -> Result<String> {
    let mut chars = Vec::with_capacity(GENERATED_CHARS);
    while chars.len() < GENERATED_CHARS {
        for b in scram::random::<32>()? {
            // 256 = 8 * 31 + 8: values of 248 and up would bias the first 8 symbols
            if (b as usize) < ALPHABET.len() * (256 / ALPHABET.len()) && chars.len() < GENERATED_CHARS {
                chars.push(ALPHABET[b as usize % ALPHABET.len()]);
            }
        }
    }
    let groups: Vec<String> = chars.chunks(4).map(|c| String::from_utf8_lossy(c).into_owned()).collect();
    Ok(groups.join("-"))
}

/// base64url without padding.
pub fn b64url(bytes: &[u8]) -> String {
    use base64::Engine;
    base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(bytes)
}

/// Writes a file only its owner can read (0600 on Unix), through an exclusively created temporary file and a rename.
/// For `auth.json`, the TLS key and the generated password's file.
pub fn write_private(path: &Path, data: &[u8]) -> Result<()> {
    #[cfg(unix)]
    let perms = {
        use std::os::unix::fs::PermissionsExt;
        Some(std::fs::Permissions::from_mode(0o600))
    };
    #[cfg(not(unix))]
    let perms = None;
    crate::util::write_atomic_reader_exclusive(path, data, perms)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tmp(tag: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("km-ctl-auth-{tag}-{}-{}", std::process::id(), hex(&scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn store_round_trip_users_and_tokens() {
        let d = tmp("rt");
        let path = d.join(AUTH_FILE);
        let mut s = AuthStore::open(&path).unwrap();
        assert!(!path.exists(), "nothing is written before save");
        let pw = s.ensure_owner().unwrap().expect("a generated password");
        assert_eq!(pw.len(), GENERATED_CHARS + 5);
        assert!(pw.split('-').all(|g| g.len() == 4 && g.bytes().all(|c| ALPHABET.contains(&c))));
        assert_eq!(s.ensure_owner().unwrap(), None);
        assert!(scram::verifier_matches(&pw, &s.user(OWNER).unwrap().verifier).unwrap());
        let v = scram::new_verifier("viewer password").unwrap();
        s.add_user("watcher", Role::Viewer, v.clone()).unwrap();
        assert_eq!(s.add_user("watcher", Role::Viewer, v.clone()).unwrap_err().code, ErrorCode::AlreadyExists);
        assert_eq!(s.add_user("bad name", Role::Viewer, v.clone()).unwrap_err().code, ErrorCode::InvalidArgument);
        let weak = Verifier { kdf: proto::Kdf { m: 1024, ..Default::default() }, ..v.clone() };
        assert_eq!(s.add_user("weak", Role::Viewer, weak).unwrap_err().code, ErrorCode::InvalidArgument);
        let (info, bearer) = s.add_token("backup script", Role::Operator).unwrap();
        assert!(bearer.starts_with("kct_") && bearer.contains(&info.id));
        assert_eq!(s.add_token("backup script", Role::Viewer).unwrap_err().code, ErrorCode::AlreadyExists, "names are unique");
        assert!(!format!("{:?}", s.file()).contains(&s.file().secret), "Debug never prints the secret");
        assert_eq!(s.check_token(&bearer).unwrap().id, info.id);
        let mut wrong = bearer.clone();
        wrong.pop();
        wrong.push('x');
        assert!(s.check_token(&wrong).is_none() || wrong == bearer);
        assert!(s.check_token("kct_nope_nope").is_none());
        assert!(s.touch_token(&info.id));
        assert!(!s.touch_token(&info.id), "kept to the minute");
        s.data.tokens[0].last_used = Some("é".repeat(20));
        assert!(s.touch_token(&info.id), "a hand-edited value is replaced, not a panic");
        s.save().unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(std::fs::metadata(&path).unwrap().permissions().mode() & 0o777, 0o600);
        }
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(!text.contains(&pw) && !text.contains(&bearer), "no password or token in the file");
        let s2 = AuthStore::open(&path).unwrap();
        assert_eq!(s2.file(), s.file());
        assert_eq!(s2.users().len(), 2);
        assert_eq!(s2.tokens()[0].name, "backup script");
        let mut s2 = s2;
        s2.remove_token(&info.id).unwrap();
        assert!(s2.check_token(&bearer).is_none());
        assert_eq!(s2.remove_user(OWNER).unwrap_err().code, ErrorCode::Refused, "the last owner stays");
        s2.remove_user("watcher").unwrap();
        // bounded: 256 logins and 256 tokens at most
        for i in s2.data.tokens.len()..MAX_TOKENS {
            s2.add_token(&format!("t{i}"), Role::Viewer).unwrap();
        }
        assert_eq!(s2.add_token("one more", Role::Viewer).unwrap_err().code, ErrorCode::Refused);
        for i in s2.data.users.len()..MAX_USERS {
            s2.data.users.push(UserRecord { name: format!("u{i}"), ..s.user("watcher").unwrap().clone() });
        }
        assert_eq!(s2.add_user("one-more", Role::Viewer, v.clone()).unwrap_err().code, ErrorCode::Refused);
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn env_password_keeps_an_unchanged_verifier() {
        let d = tmp("env");
        let mut s = AuthStore::open(&d.join(AUTH_FILE)).unwrap();
        assert!(s.apply_env_password("short").is_err());
        assert!(s.apply_env_password("host chosen password").unwrap());
        let first = s.user(OWNER).unwrap().verifier.clone();
        assert_eq!(s.user(OWNER).unwrap().origin, Origin::Env);
        assert!(!s.apply_env_password("host chosen password").unwrap(), "unchanged: same salt");
        assert_eq!(s.user(OWNER).unwrap().verifier, first);
        assert!(s.apply_env_password("another chosen password").unwrap());
        assert_ne!(s.user(OWNER).unwrap().verifier.salt, first.salt);
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn fake_salts_are_stable_and_distinct() {
        let k = [5u8; 32];
        assert_eq!(fake_salt(&k, "nobody"), fake_salt(&k, "nobody"));
        assert_ne!(fake_salt(&k, "nobody"), fake_salt(&k, "somebody"));
        assert_ne!(fake_salt(&k, "nobody"), fake_salt(&[6u8; 32], "nobody"));
    }

    #[test]
    fn refuses_foreign_files() {
        let d = tmp("foreign");
        let p = d.join(AUTH_FILE);
        std::fs::write(&p, b"{\"format\": 9, \"secret\": \"00\"}").unwrap();
        assert_eq!(AuthStore::open(&p).err().unwrap().code, ErrorCode::Schema);
        std::fs::write(&p, b"not json").unwrap();
        assert_eq!(AuthStore::open(&p).err().unwrap().code, ErrorCode::Parse);
        let _ = std::fs::remove_dir_all(&d);
    }
}
